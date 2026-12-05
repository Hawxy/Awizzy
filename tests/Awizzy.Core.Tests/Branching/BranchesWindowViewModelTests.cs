using Awizzy.App.Services;
using Awizzy.App.ViewModels;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;
using Awizzy.Core.Services.Branching;
using Awizzy.Core.Tests.TestDoubles;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Awizzy.Core.Tests.Branching.BranchTestData;

namespace Awizzy.Core.Tests.Branching;

public class BranchesWindowViewModelTests
{
    private const string Bastion = "i-0123456789abcdef0";

    private readonly Workspace _workspace;
    private readonly AwsSession _session;
    private readonly IWorkspaceRepository _repository;
    private readonly IAuroraBranchService _branches = Substitute.For<IAuroraBranchService>();
    private readonly IBranchConnectivity _connectivity = Substitute.For<IBranchConnectivity>();
    private readonly IClipboardService _clipboard = Substitute.For<IClipboardService>();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly BranchesWindowViewModel _viewModel;
    private readonly List<AuroraBranch> _listed = [];

    public BranchesWindowViewModelTests()
    {
        (_workspace, var state, _session) = CreateWorkspace(out _repository);
        _branches.ListClustersAsync(_session.Id, Region, Arg.Any<CancellationToken>()).Returns([Cluster]);
        _branches.ListBranchesAsync(_session.Id, Region, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => _listed.ToList());
        _connectivity.Tunnels.Returns([]);
        _viewModel = new BranchesWindowViewModel(
            _session, state, _branches, _connectivity, _clipboard, new ImmediateMainThreadDispatcher(), _time)
        {
            ConfirmAsync = (_, _) => Task.FromResult(true),
        };
    }

    private Guid Owner => _workspace.Settings.InstallationId;

    private AuroraBranch Mine(string name, string status = "available") =>
        AuroraBranchService.ToModel(Branch(name, status: status, owner: Owner));

    private static AuroraBranch Theirs(string name) =>
        AuroraBranchService.ToModel(Branch(name, owner: Guid.NewGuid()));

    private async Task LoadAsync(params AuroraBranch[] branches)
    {
        SetListed(branches);
        await _viewModel.LoadCommand.ExecuteAsync(null);
    }

    private void SetListed(params AuroraBranch[] branches)
    {
        _listed.Clear();
        _listed.AddRange(branches);
    }

    [After(Test)]
    public void Cleanup() => _viewModel.Dispose();

    [Test]
    public async Task Load_SelectsClusterAndListsOwnBranchesFirst()
    {
        await LoadAsync(Theirs("alpha"), Mine("zeta"), AuroraBranchService.ToModel(Branch("manual", createdByAwizzy: false)));

        await Assert.That(_viewModel.SelectedCluster).IsEqualTo(Cluster);
        await Assert.That(_viewModel.Branches.Select(b => b.Name)).IsEquivalentTo(
            ["zeta", "alpha", "manual"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_viewModel.Branches.Select(b => b.OwnerText)).IsEquivalentTo(
            ["Yours", "Another Awizzy", "Not Awizzy"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_viewModel.Branches.Select(b => b.CanDelete)).IsEquivalentTo(
            [true, false, false], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Load_PrefersClusterWithOwnBranches()
    {
        _branches.ListClustersAsync(_session.Id, Region, Arg.Any<CancellationToken>()).Returns(["billing-db", Cluster]);

        await LoadAsync(Mine("feature-x"));

        await Assert.That(_viewModel.SelectedCluster).IsEqualTo(Cluster);
    }

    [Test]
    public async Task Regions_SessionRegionWithoutBranching_DefaultsToABranchingRegion()
    {
        _session.Region = "eu-west-1";
        using var viewModel = new BranchesWindowViewModel(
            _session, new WorkspaceState(_repository), _branches, _connectivity, _clipboard,
            new ImmediateMainThreadDispatcher(), _time);

        await Assert.That(viewModel.Region).IsEqualTo(AwsRegions.AuroraBranching[0]);
        await Assert.That(viewModel.Regions).Contains("eu-west-1");
    }

    [Test]
    public async Task ChangingRegion_ReloadsForThatRegion()
    {
        await LoadAsync(Mine("feature-x"));
        _branches.ListClustersAsync(_session.Id, "eu-central-1", Arg.Any<CancellationToken>()).Returns(["eu-db"]);
        _branches.ListBranchesAsync(_session.Id, "eu-central-1", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns([]);

        _viewModel.Region = "eu-central-1";

        await Assert.That(_viewModel.Clusters).IsEquivalentTo(["eu-db"]);
        await Assert.That(_viewModel.SelectedCluster).IsEqualTo("eu-db");
        await Assert.That(_viewModel.Branches).IsEmpty();
    }

    [Test]
    public async Task Load_KeepsClustersOnlyKnownFromTheirBranches()
    {
        _branches.ListClustersAsync(_session.Id, Region, Arg.Any<CancellationToken>()).Returns([]);

        await LoadAsync(Mine("feature-x"));

        await Assert.That(_viewModel.Clusters).IsEquivalentTo([Cluster]);
        await Assert.That(_viewModel.Branches).HasSingleItem();
    }

    [Test]
    public async Task Load_Failure_ShowsError()
    {
        _branches.ListClustersAsync(_session.Id, Region, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Session prod / Developer is not active; start it first."));

        await _viewModel.LoadCommand.ExecuteAsync(null);

        await Assert.That(_viewModel.ErrorMessage).Contains("not active");
        await Assert.That(_viewModel.IsBusy).IsFalse();
    }

    [Test]
    public async Task Create_NewName_CreatesWithTtlAndReloads()
    {
        await LoadAsync();
        _branches.CreateBranchAsync(_session.Id, Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                SetListed(Mine("feature-x", "creating"));
                return new BranchCreateResult(_listed[0], Created: true);
            });
        _viewModel.NewBranchName = " feature-x ";
        _viewModel.NewBranchTtlHours = 6;

        await _viewModel.CreateCommand.ExecuteAsync(null);

        await _branches.Received(1).CreateBranchAsync(
            _session.Id,
            new BranchCreateOptions(Region, Cluster, "feature-x", TimeSpan.FromHours(6)),
            Arg.Any<CancellationToken>());
        await Assert.That(_viewModel.Branches.Single().Status).IsEqualTo("creating");
        await Assert.That(_viewModel.NewBranchName).IsEmpty();
        await Assert.That(_viewModel.StatusMessage).StartsWith("Creating 'feature-x'");
    }

    [Test]
    public async Task Create_OwnBranchesExist_AsksBeforeCreatingAnother()
    {
        await LoadAsync(Mine("feature-a"));
        _branches.CreateBranchAsync(
                _session.Id, Arg.Is<BranchCreateOptions>(o => !o.AllowAdditional), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ExistingBranchesException(Cluster, [Mine("feature-a")]));
        _branches.CreateBranchAsync(
                _session.Id, Arg.Is<BranchCreateOptions>(o => o.AllowAdditional), Arg.Any<CancellationToken>())
            .Returns(new BranchCreateResult(Mine("feature-b", "creating"), Created: true));
        _viewModel.NewBranchName = "feature-b";

        await _viewModel.CreateCommand.ExecuteAsync(null);

        await Assert.That(_viewModel.HasConflict).IsTrue();
        await Assert.That(_viewModel.HasError).IsFalse();
        await Assert.That(_viewModel.ConflictBranches.Select(b => b.Name)).IsEquivalentTo(["feature-a"]);

        await _viewModel.CreateAnotherCommand.ExecuteAsync(null);

        await Assert.That(_viewModel.HasConflict).IsFalse();
        await _branches.Received(1).CreateBranchAsync(
            _session.Id,
            Arg.Is<BranchCreateOptions>(o => o.AllowAdditional && o.Name == "feature-b"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_OwnBranchesExist_UseExistingCreatesNothing()
    {
        await LoadAsync(Mine("feature-a"));
        _branches.CreateBranchAsync(_session.Id, Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ExistingBranchesException(Cluster, [Mine("feature-a")]));
        _viewModel.NewBranchName = "feature-b";
        await _viewModel.CreateCommand.ExecuteAsync(null);

        _viewModel.UseExistingCommand.Execute(_viewModel.ConflictBranches[0]);

        await Assert.That(_viewModel.HasConflict).IsFalse();
        await Assert.That(_viewModel.NewBranchName).IsEmpty();
        await Assert.That(_viewModel.StatusMessage).Contains("feature-a");
        await _branches.Received(1).CreateBranchAsync(
            _session.Id, Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task NewBranchName_MatchingOwnBranch_OffersReuse()
    {
        await LoadAsync(Mine("feature-x"), Theirs("shared"));

        _viewModel.NewBranchName = "FEATURE-X";
        await Assert.That(_viewModel.CreateButtonText).IsEqualTo("Use existing");
        await Assert.That(_viewModel.NameHint).Contains("reused");

        _viewModel.NewBranchName = "shared";
        await Assert.That(_viewModel.CreateButtonText).IsEqualTo("Create");
        await Assert.That(_viewModel.NameHint).Contains("don't own");

        _viewModel.NewBranchName = "fresh";
        await Assert.That(_viewModel.NameHint).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Delete_RequiresConfirmation(bool confirmed)
    {
        await LoadAsync(Mine("feature-x"));
        _viewModel.ConfirmAsync = (_, _) => Task.FromResult(confirmed);

        await _viewModel.DeleteCommand.ExecuteAsync(_viewModel.Branches[0]);

        await _branches.Received(confirmed ? 1 : 0).DeleteBranchAsync(
            _session.Id, Region, Cluster, "feature-x", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Delete_OthersBranch_DoesNothing()
    {
        await LoadAsync(Theirs("shared"));

        await _viewModel.DeleteCommand.ExecuteAsync(_viewModel.Branches[0]);

        await _branches.DidNotReceiveWithAnyArgs().DeleteBranchAsync(default, null!, null!, null!);
    }

    [Test]
    public async Task Connect_WithoutDbUser_AsksForIt()
    {
        await LoadAsync(Mine("feature-x"));
        _viewModel.DbUser = " ";

        await _viewModel.ConnectCommand.ExecuteAsync(_viewModel.Branches[0]);

        await Assert.That(_viewModel.ErrorMessage).Contains("database user");
        await _branches.DidNotReceiveWithAnyArgs().ConnectAsync(default, null!, null!, null!, null!);
    }

    [Test]
    public async Task Connect_BastionRequired_OffersCandidatesThenConnectsThroughChoice()
    {
        await LoadAsync(Mine("feature-x"));
        var branch = _viewModel.Branches[0];
        _branches.ConnectAsync(_session.Id, Region, Cluster, "feature-x", "app", null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new BastionRequiredException(
                "vpc-0123456789abcdef0", [new BastionCandidate(Bastion, "jump-box")], "no bastion"));
        _branches.ConnectAsync(_session.Id, Region, Cluster, "feature-x", "app", Bastion, Arg.Any<CancellationToken>())
            .Returns(new BranchConnection(
                branch.Branch, new BranchRoute("127.0.0.1", 50123, BranchRouteKind.Tunnel), "app", "token",
                _time.GetUtcNow().AddMinutes(15)));
        _viewModel.DbUser = "app";

        await _viewModel.ConnectCommand.ExecuteAsync(branch);

        await Assert.That(_viewModel.NeedsBastion).IsTrue();
        await Assert.That(_viewModel.HasError).IsFalse();
        await Assert.That(_viewModel.SelectedBastion?.InstanceId).IsEqualTo(Bastion);

        await _viewModel.UseBastionCommand.ExecuteAsync(null);

        await Assert.That(_viewModel.NeedsBastion).IsFalse();
        await Assert.That(_viewModel.Connection?.Route.Port).IsEqualTo(50123);
        await Assert.That(_viewModel.ConnectionString).IsEqualTo("host=127.0.0.1 port=50123 user=app sslmode=require");
        await Assert.That(_workspace.Settings.BranchDbUser).IsEqualTo("app");
        await _repository.Received(1).SaveAsync(_workspace, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CopyUri_EscapesUserAndPassword()
    {
        await LoadAsync(Mine("feature-x"));
        _branches.ConnectAsync(_session.Id, Region, Cluster, "feature-x", "app", null, Arg.Any<CancellationToken>())
            .Returns(new BranchConnection(
                _viewModel.Branches[0].Branch, new BranchRoute("127.0.0.1", 50123, BranchRouteKind.Tunnel),
                "app", "a/b+c=&X-Amz", null));
        _viewModel.DbUser = "app";
        await _viewModel.ConnectCommand.ExecuteAsync(_viewModel.Branches[0]);

        await _viewModel.CopyUriCommand.ExecuteAsync(null);

        await _clipboard.Received(1).SetTextAsync("postgresql://app:a%2Fb%2Bc%3D%26X-Amz@127.0.0.1:50123?sslmode=require");
    }

    [Test]
    public async Task Polling_RefreshesUntilNoBranchIsInProgress()
    {
        await LoadAsync(Mine("feature-x", "creating"));
        _branches.ClearReceivedCalls();

        SetListed(Mine("feature-x"));
        _time.Advance(BranchesWindowViewModel.PollInterval);

        await Assert.That(_viewModel.Branches.Single().Status).IsEqualTo("available");
        _time.Advance(BranchesWindowViewModel.PollInterval * 3);
        await _branches.Received(1).ListBranchesAsync(
            _session.Id, Region, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Polling_StopsWhenDisposed()
    {
        await LoadAsync(Mine("feature-x", "creating"));
        _branches.ClearReceivedCalls();

        _viewModel.Dispose();
        _time.Advance(BranchesWindowViewModel.PollInterval * 2);

        await _branches.DidNotReceiveWithAnyArgs().ListBranchesAsync(default, null!, null);
    }

    [Test]
    public async Task TunnelsChanged_UpdatesRows()
    {
        await LoadAsync(Mine("feature-x"));
        var branch = _viewModel.Branches[0];
        _connectivity.Tunnels.Returns(
            [new BranchTunnelInfo(_session.Id, branch.Arn, branch.Name, Bastion, 50123, null)]);

        _connectivity.TunnelsChanged += Raise.Event();

        await Assert.That(branch.HasTunnel).IsTrue();
        await Assert.That(branch.TunnelText).Contains("127.0.0.1:50123");
    }
}
