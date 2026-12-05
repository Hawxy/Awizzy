using System.Collections.ObjectModel;
using Awizzy.App.Services;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;
using Awizzy.Core.Services.Branching;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SukiUI.Dialogs;

namespace Awizzy.App.ViewModels;

/// <summary>Lists, creates, deletes, and connects to the Aurora branches visible to one session.</summary>
public sealed partial class BranchesWindowViewModel : ObservableObject, IDisposable
{
    /// <summary>How often the list refreshes while a branch is being created or deleted.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    private readonly AwsSession _session;
    private readonly WorkspaceState _state;
    private readonly IAuroraBranchService _branches;
    private readonly IBranchConnectivity _connectivity;
    private readonly IClipboardService _clipboard;
    private readonly IMainThreadDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private List<AuroraBranch> _all = [];
    private BranchItemViewModel? _bastionTarget;
    private ITimer? _pollTimer;
    private bool _disposed;

    public BranchesWindowViewModel(
        AwsSession session,
        WorkspaceState state,
        IAuroraBranchService branches,
        IBranchConnectivity connectivity,
        IClipboardService clipboard,
        IMainThreadDispatcher dispatcher,
        TimeProvider time)
    {
        _session = session;
        _state = state;
        _branches = branches;
        _connectivity = connectivity;
        _clipboard = clipboard;
        _dispatcher = dispatcher;
        _time = time;

        var settings = state.Workspace.Settings;
        Regions = AwsRegions.AuroraBranching.Contains(session.Region)
            ? AwsRegions.AuroraBranching
            : [.. AwsRegions.AuroraBranching, session.Region];
        _region = AwsRegions.AuroraBranching.Contains(session.Region) ? session.Region : AwsRegions.AuroraBranching[0];
        _dbUser = settings.BranchDbUser ?? string.Empty;
        MaxTtlHours = Math.Max(1, (decimal)settings.MaxBranchTtl.TotalHours);
        _newBranchTtlHours = Math.Min(24, MaxTtlHours);

        ConfirmAsync = (title, message) => DialogManager.CreateDialog()
            .WithTitle(title)
            .WithContent(message)
            .WithYesNoResult("Delete", "Cancel")
            .TryShowAsync();

        _connectivity.TunnelsChanged += OnTunnelsChanged;
    }

    public string Title => $"Aurora branches · {_session.DisplayName}";

    public ISukiDialogManager DialogManager { get; } = new SukiDialogManager();

    /// <summary>Asks the user to confirm a destructive action; replaceable for tests.</summary>
    public Func<string, string, Task<bool>> ConfirmAsync { get; set; }

    /// <summary>The branching regions, plus the session's own region so a newly supported one can be tried.</summary>
    public IReadOnlyList<string> Regions { get; }

    public ObservableCollection<string> Clusters { get; } = [];

    /// <summary>Branches of the selected cluster.</summary>
    public ObservableCollection<BranchItemViewModel> Branches { get; } = [];

    /// <summary>This install's live branches of the cluster, shown when a create would add to them.</summary>
    public ObservableCollection<BranchItemViewModel> ConflictBranches { get; } = [];

    public ObservableCollection<BastionCandidate> BastionCandidates { get; } = [];

    public decimal MaxTtlHours { get; }

    [ObservableProperty]
    private string _region;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCluster), nameof(CanCreate), nameof(CreateButtonText), nameof(NameHint))]
    private string? _selectedCluster;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreate))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoaded))]
    private bool _isLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string? _statusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreate), nameof(CreateButtonText), nameof(NameHint))]
    private string _newBranchName = string.Empty;

    [ObservableProperty]
    private decimal? _newBranchTtlHours;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflict))]
    private string? _conflictMessage;

    [ObservableProperty]
    private string _dbUser;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsBastion), nameof(HasBastionCandidates))]
    private string? _bastionPrompt;

    [ObservableProperty]
    private BastionCandidate? _selectedBastion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasConnection), nameof(ConnectionTitle), nameof(ConnectionString), nameof(PasswordExpiresText))]
    private BranchConnection? _connection;

    public bool HasLoaded => IsLoaded;
    public bool HasCluster => SelectedCluster is not null;
    public bool HasError => ErrorMessage is not null;
    public bool HasStatus => StatusMessage is not null;
    public bool HasConflict => ConflictMessage is not null;
    public bool NeedsBastion => BastionPrompt is not null;
    public bool HasBastionCandidates => NeedsBastion && BastionCandidates.Count > 0;
    public bool HasConnection => Connection is not null;
    public bool HasNoBranches => IsLoaded && HasCluster && Branches.Count == 0;
    public bool HasNoClusters => IsLoaded && Clusters.Count == 0;

    public bool CanCreate => !IsBusy && HasCluster && NewBranchName.Trim().Length > 0;

    /// <summary>The branch of the selected cluster that the typed name refers to, if any;
    /// RDS compares names case-insensitively.</summary>
    private AuroraBranch? NameMatch =>
        SelectedCluster is null || NewBranchName.Trim() is not { Length: > 0 } name
            ? null
            : _all.FirstOrDefault(b =>
                string.Equals(b.ClusterIdentifier, SelectedCluster, StringComparison.Ordinal)
                && string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));

    public string CreateButtonText =>
        NameMatch is { } match && match.IsOwnedBy(InstallationId) && !match.IsGone ? "Use existing" : "Create";

    public string? NameHint => NameMatch switch
    {
        null => null,
        { } m when !m.IsOwnedBy(InstallationId) => $"'{m.Name}' is taken by a branch you don't own; choose another name.",
        { IsGone: true } m => $"'{m.Name}' is {m.Status}; choose another name.",
        { } m => $"You already have '{m.Name}'; it will be reused.",
    };

    public string ConnectionTitle => Connection is not { } c
        ? string.Empty
        : c.Route.Kind == BranchRouteKind.Direct
            ? $"Connected to {c.Branch.Name} directly"
            : $"Connected to {c.Branch.Name} through an SSM tunnel on 127.0.0.1:{c.Route.Port}";

    public string ConnectionString => Connection?.ConnectionString ?? string.Empty;

    public string PasswordExpiresText => Connection?.AuthTokenExpiresAt is { } expiry
        ? $"The password is an IAM token valid for new connections until {expiry.ToLocalTime():t}. Connect again for a fresh one."
        : string.Empty;

    private Guid InstallationId => _state.Workspace.Settings.InstallationId;

    [RelayCommand]
    private Task LoadAsync() => RunAsync(async () =>
    {
        var clusters = await _branches.ListClustersAsync(_session.Id, Region);
        var branches = await _branches.ListBranchesAsync(_session.Id, Region, null);

        // Branches can outlive access to their cluster's description; keep them reachable.
        var all = clusters
            .Concat(branches.Select(b => b.ClusterIdentifier))
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var previous = SelectedCluster;
        Clusters.Clear();
        foreach (var cluster in all)
            Clusters.Add(cluster);

        _all = branches.ToList();
        IsLoaded = true;
        SelectedCluster = previous is not null && all.Contains(previous)
            ? previous
            : _all.Where(b => !b.IsGone)
                  .OrderByDescending(b => b.IsOwnedBy(InstallationId))
                  .Select(b => b.ClusterIdentifier)
                  .FirstOrDefault(c => c.Length > 0)
              ?? all.FirstOrDefault();
        ShowBranches();
        OnPropertyChanged(nameof(HasNoClusters));
    });

    partial void OnRegionChanged(string value)
    {
        Connection = null;
        ClearBastionPrompt();
        ClearConflict();
        _all = [];
        Clusters.Clear();
        SelectedCluster = null;
        LoadCommand.Execute(null);
    }

    partial void OnSelectedClusterChanged(string? value)
    {
        ClearConflict();
        ShowBranches();
    }

    [RelayCommand]
    private Task CreateAsync() => CreateCoreAsync(allowAdditional: false);

    [RelayCommand]
    private Task CreateAnotherAsync() => CreateCoreAsync(allowAdditional: true);

    [RelayCommand]
    private void UseExisting(BranchItemViewModel item)
    {
        ClearConflict();
        NewBranchName = string.Empty;
        StatusMessage = $"Using your existing branch '{item.Name}'.";
    }

    [RelayCommand]
    private void CancelCreate() => ClearConflict();

    private Task CreateCoreAsync(bool allowAdditional)
    {
        if (SelectedCluster is not { } cluster || NewBranchName.Trim() is not { Length: > 0 } name)
            return Task.CompletedTask;

        ClearConflict();
        return RunAsync(async () =>
        {
            try
            {
                var options = new BranchCreateOptions(
                    Region, cluster, name,
                    NewBranchTtlHours is { } hours ? TimeSpan.FromHours((double)hours) : null,
                    AllowAdditional: allowAdditional);
                var result = await _branches.CreateBranchAsync(_session.Id, options);
                await ReloadBranchesAsync();
                NewBranchName = string.Empty;
                StatusMessage = result.Created
                    ? $"Creating '{result.Branch.Name}'. It usually takes a few minutes; the list refreshes until it is available."
                    : $"Using your existing branch '{result.Branch.Name}'.";
            }
            catch (ExistingBranchesException ex)
            {
                foreach (var branch in ex.Branches)
                    ConflictBranches.Add(CreateItem(branch));
                ConflictMessage = ex.Branches.Count == 1
                    ? $"You already have a branch of {ex.Cluster}. Use it, or create '{name}' as well?"
                    : $"You already have {ex.Branches.Count} branches of {ex.Cluster}. Use one, or create '{name}' as well?";
            }
        });
    }

    [RelayCommand]
    private async Task DeleteAsync(BranchItemViewModel item)
    {
        if (!item.CanDelete)
            return;
        if (!await ConfirmAsync("Delete branch",
                $"Delete '{item.Name}' of {item.Cluster}? Its data is deleted permanently."))
            return;

        await RunAsync(async () =>
        {
            await _branches.DeleteBranchAsync(_session.Id, Region, item.Cluster, item.Name);
            if (Connection?.Branch.Arn == item.Arn)
                Connection = null;
            if (_bastionTarget?.Arn == item.Arn)
                ClearBastionPrompt();
            await ReloadBranchesAsync();
            StatusMessage = $"Deleting '{item.Name}'.";
        });
    }

    [RelayCommand]
    private Task ConnectAsync(BranchItemViewModel item) => ConnectCoreAsync(item, bastionInstanceId: null);

    [RelayCommand]
    private Task UseBastionAsync() =>
        _bastionTarget is { } target && SelectedBastion is { } bastion
            ? ConnectCoreAsync(target, bastion.InstanceId)
            : Task.CompletedTask;

    private Task ConnectCoreAsync(BranchItemViewModel item, string? bastionInstanceId)
    {
        if (DbUser.Trim() is not { Length: > 0 } user)
        {
            ErrorMessage = "Enter the database user to connect as. It needs the rds_iam role.";
            return Task.CompletedTask;
        }

        Connection = null;
        ClearBastionPrompt();
        return RunAsync(async () =>
        {
            try
            {
                Connection = await _branches.ConnectAsync(
                    _session.Id, Region, item.Cluster, item.Name, user, bastionInstanceId);
                var settings = _state.Workspace.Settings;
                if (!string.Equals(settings.BranchDbUser, user, StringComparison.Ordinal))
                {
                    settings.BranchDbUser = user;
                    await _state.SaveAsync();
                }
            }
            catch (BastionRequiredException ex)
            {
                _bastionTarget = item;
                foreach (var candidate in ex.Candidates)
                    BastionCandidates.Add(candidate);
                SelectedBastion = BastionCandidates.FirstOrDefault();
                BastionPrompt = ex.Candidates.Count == 0
                    ? $"{item.Name} is not reachable directly and no instance in {ex.VpcId} is online in Systems Manager. "
                      + "Connect Twingate (or your VPN) and try again."
                    : $"{item.Name} is not reachable directly. Connect Twingate (or your VPN) and try again, "
                      + $"or choose a bastion host in {ex.VpcId} to forward through. It is remembered for the VPC.";
            }
        });
    }

    [RelayCommand]
    private async Task CloseTunnelAsync(BranchItemViewModel item)
    {
        await RunAsync(() => _connectivity.CloseAsync(item.Arn));
        if (Connection is { Route.Kind: BranchRouteKind.Tunnel } c && c.Branch.Arn == item.Arn)
            Connection = null;
    }

    [RelayCommand]
    private Task CopyConnectionStringAsync() =>
        CopyAsync(Connection?.ConnectionString, "Connection string copied.");

    [RelayCommand]
    private Task CopyPasswordAsync() =>
        CopyAsync(Connection?.AuthToken, "Password copied. Treat it as a credential.");

    [RelayCommand]
    private Task CopyUriAsync()
    {
        if (Connection is not { } c)
            return Task.CompletedTask;
        var password = c.AuthToken is { } token ? ":" + Uri.EscapeDataString(token) : string.Empty;
        var uri = $"postgresql://{Uri.EscapeDataString(c.User)}{password}@{c.Route.Host}:{c.Route.Port}?sslmode={c.Route.SslMode}";
        return CopyAsync(uri, "Connection URI copied. It includes the password.");
    }

    [RelayCommand]
    private void DismissStatus() => StatusMessage = null;

    private async Task CopyAsync(string? text, string message)
    {
        if (text is null)
            return;
        await RunAsync(() => _clipboard.SetTextAsync(text));
        if (!HasError)
            StatusMessage = message;
    }

    private async Task ReloadBranchesAsync()
    {
        _all = (await _branches.ListBranchesAsync(_session.Id, Region, null)).ToList();
        ShowBranches();
    }

    private void ShowBranches()
    {
        Branches.Clear();
        if (SelectedCluster is { } cluster)
        {
            foreach (var branch in _all
                         .Where(b => string.Equals(b.ClusterIdentifier, cluster, StringComparison.Ordinal))
                         .OrderByDescending(b => b.IsOwnedBy(InstallationId))
                         .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase))
            {
                Branches.Add(CreateItem(branch));
            }
        }

        OnPropertyChanged(nameof(HasNoBranches));
        OnPropertyChanged(nameof(CreateButtonText));
        OnPropertyChanged(nameof(NameHint));
        SchedulePoll();
    }

    private BranchItemViewModel CreateItem(AuroraBranch branch) =>
        new(branch, InstallationId, _time)
        {
            Tunnel = _connectivity.Tunnels.FirstOrDefault(t => t.BranchArn == branch.Arn),
        };

    private void SchedulePoll()
    {
        _pollTimer?.Dispose();
        _pollTimer = null;
        if (_disposed || !Branches.Any(b => b.IsTransitional))
            return;

        _pollTimer = _time.CreateTimer(
            _ => _ = _dispatcher.InvokeAsync(PollAsync), null, PollInterval, Timeout.InfiniteTimeSpan);
    }

    private async Task PollAsync()
    {
        if (_disposed)
            return;
        if (IsBusy)
        {
            SchedulePoll();
            return;
        }

        try
        {
            await ReloadBranchesAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private void OnTunnelsChanged(object? sender, EventArgs e) =>
        _ = _dispatcher.InvokeAsync(() =>
        {
            var tunnels = _connectivity.Tunnels;
            foreach (var item in Branches)
                item.Tunnel = tunnels.FirstOrDefault(t => t.BranchArn == item.Arn);
            return Task.CompletedTask;
        });

    private void ClearConflict()
    {
        ConflictBranches.Clear();
        ConflictMessage = null;
    }

    private void ClearBastionPrompt()
    {
        _bastionTarget = null;
        BastionCandidates.Clear();
        SelectedBastion = null;
        BastionPrompt = null;
    }

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _pollTimer?.Dispose();
        _connectivity.TunnelsChanged -= OnTunnelsChanged;
    }
}
