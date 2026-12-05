using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Awizzy.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Awizzy.App.ViewModels;

public record SettingsResult(
    TimeSpan RefreshMargin,
    string? CredentialsFilePath,
    ThemeMode Theme,
    bool McpServerEnabled,
    int McpServerPort,
    IReadOnlyList<string> McpExcludedRoles,
    IReadOnlyList<string> BranchingEnabledRoles,
    BranchConnectivityMode BranchConnectivity,
    TimeSpan MaxBranchTtl,
    IReadOnlyList<BranchBastion> BranchBastions);

/// <summary>One session in the settings dialog's per-role MCP list.</summary>
public partial class McpRoleExclusionViewModel(string displayName, string roleKey, bool isExcluded, bool allowBranching)
    : ObservableObject
{
    public string DisplayName { get; } = displayName;
    public string RoleKey { get; } = roleKey;

    [ObservableProperty]
    private bool _isExcluded = isExcluded;

    [ObservableProperty]
    private bool _allowBranching = allowBranching;
}

/// <summary>One saved bastion host in the settings dialog.</summary>
public partial class BranchBastionViewModel(BranchBastion bastion, Action<BranchBastionViewModel> remove) : ObservableObject
{
    public BranchBastion Bastion { get; } = bastion;

    public string Summary => Bastion.Description is { Length: > 0 } description
        ? $"{Bastion.VpcId} → {Bastion.InstanceId} ({description})"
        : $"{Bastion.VpcId} → {Bastion.InstanceId}";

    [RelayCommand]
    private void Remove() => remove(this);
}

public partial class SettingsDialogViewModel : ObservableObject
{
    [ObservableProperty]
    private decimal? _refreshMarginMinutes = 10;

    [ObservableProperty]
    private string _credentialsFilePath = string.Empty;

    [ObservableProperty]
    private ThemeMode _theme = ThemeMode.System;

    [ObservableProperty]
    private bool _mcpServerEnabled;

    [ObservableProperty]
    private decimal? _mcpServerPort = 52100;

    public required string DefaultCredentialsPath { get; init; }

    public required IReadOnlyList<McpRoleExclusionViewModel> McpRoles { get; init; }

    /// <summary>Exclusion keys with no matching session right now (integration logged out);
    /// kept so they apply again after the roles come back.</summary>
    public required IReadOnlyList<string> UnlistedMcpExclusions { get; init; }

    /// <summary>Branching keys with no matching session right now; kept like <see cref="UnlistedMcpExclusions"/>.</summary>
    public required IReadOnlyList<string> UnlistedBranchingRoles { get; init; }

    [ObservableProperty]
    private BranchConnectivityMode _branchConnectivity = BranchConnectivityMode.Auto;

    [ObservableProperty]
    private decimal? _maxBranchTtlHours = 24;

    public ObservableCollection<BranchBastionViewModel> BranchBastions { get; } = [];

    [ObservableProperty]
    private string _newBastionVpcId = string.Empty;

    [ObservableProperty]
    private string _newBastionInstanceId = string.Empty;

    [ObservableProperty]
    private string? _bastionError;

    public static decimal MinBranchTtlHours => (decimal)BranchTtl.Min.TotalHours;
    public static decimal MaxAllowedBranchTtlHours => (decimal)BranchTtl.Max.TotalHours;

    public void LoadBastions(IEnumerable<BranchBastion> bastions)
    {
        foreach (var bastion in bastions)
            AddBastionRow(bastion);
    }

    private void AddBastionRow(BranchBastion bastion) =>
        BranchBastions.Add(new BranchBastionViewModel(bastion, b => BranchBastions.Remove(b)));

    /// <summary>Adds a bastion for a VPC, replacing any existing one for the same VPC.</summary>
    [RelayCommand]
    private void AddBastion()
    {
        var vpcId = NewBastionVpcId.Trim();
        var instanceId = NewBastionInstanceId.Trim();
        if (!VpcIdPattern().IsMatch(vpcId) || !InstanceIdPattern().IsMatch(instanceId))
        {
            BastionError = "Enter a VPC id (vpc-...) and an instance id (i-...).";
            return;
        }

        foreach (var existing in BranchBastions.Where(b => b.Bastion.VpcId == vpcId).ToList())
            BranchBastions.Remove(existing);
        AddBastionRow(new BranchBastion(vpcId, instanceId));
        NewBastionVpcId = string.Empty;
        NewBastionInstanceId = string.Empty;
        BastionError = null;
    }

    [GeneratedRegex("^vpc-[0-9a-f]{8,17}$")]
    private static partial Regex VpcIdPattern();

    [GeneratedRegex("^i-[0-9a-f]{8,17}$")]
    private static partial Regex InstanceIdPattern();

    public BranchConnectivityMode[] BranchConnectivityModes { get; } =
        [BranchConnectivityMode.Auto, BranchConnectivityMode.Direct, BranchConnectivityMode.Tunnel];

    public bool HasMcpRoles => McpRoles.Count > 0;

    public ThemeMode[] Themes { get; } = [ThemeMode.System, ThemeMode.Light, ThemeMode.Dark];

    public SettingsResult ToResult()
    {
        // SSO role credentials last at most an hour, so a margin close to that would refresh constantly.
        if (RefreshMarginMinutes is not { } minutes || minutes is < 1 or > 55)
            throw new ArgumentException("Refresh margin must be between 1 and 55 minutes.");

        if (McpServerPort is not { } port || port is < 1024 or > 65535)
            throw new ArgumentException("MCP server port must be between 1024 and 65535.");

        if (MaxBranchTtlHours is not { } ttlHours || ttlHours < MinBranchTtlHours || ttlHours > MaxAllowedBranchTtlHours)
            throw new ArgumentException(
                $"Maximum branch TTL must be between {MinBranchTtlHours} and {MaxAllowedBranchTtlHours} hours.");

        var path = CredentialsFilePath.Trim();
        return new SettingsResult(
            TimeSpan.FromMinutes((int)minutes),
            path.Length == 0 ? null : path,
            Theme,
            McpServerEnabled,
            (int)port,
            UnlistedMcpExclusions
                .Concat(McpRoles.Where(r => r.IsExcluded).Select(r => r.RoleKey))
                .ToList(),
            UnlistedBranchingRoles
                .Concat(McpRoles.Where(r => r.AllowBranching).Select(r => r.RoleKey))
                .ToList(),
            BranchConnectivity,
            TimeSpan.FromHours((int)ttlHours),
            BranchBastions.Select(b => b.Bastion).ToList());
    }
}
