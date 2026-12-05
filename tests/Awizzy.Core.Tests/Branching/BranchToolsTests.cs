using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Tests.TestDoubles;
using Awizzy.Mcp;
using ModelContextProtocol;
using NSubstitute;
using static Awizzy.Core.Tests.Branching.BranchTestData;

namespace Awizzy.Core.Tests.Branching;

public class BranchToolsTests
{
    private readonly Workspace _workspace;
    private readonly AwsSession _session;
    private readonly IAuroraBranchService _branches = Substitute.For<IAuroraBranchService>();
    private readonly BranchTools _tools;

    public BranchToolsTests()
    {
        (_workspace, var state, _session) = CreateWorkspace();
        _tools = new BranchTools(state, _branches, new ImmediateMainThreadDispatcher());
    }

    [Test]
    public async Task ListBranches_AllowedWithoutBranchingOptIn()
    {
        _branches.ListBranchesAsync(_session.Id, Region, Cluster, Arg.Any<CancellationToken>())
            .Returns([Model("feature-x")]);

        var result = await _tools.ListBranches("prod", "Developer", Region, Cluster);

        await Assert.That(result).HasSingleItem();
        await Assert.That(result[0].Cluster).IsEqualTo(Cluster);
    }

    [Test]
    public async Task CreateBranch_WithoutOptIn_Refuses()
    {
        await Assert.That(async () => await _tools.CreateBranch("prod", "Developer", Region, Cluster, "feature-x"))
            .Throws<McpException>().WithMessageContaining("not enabled");
        await _branches.DidNotReceive().CreateBranchAsync(
            Arg.Any<Guid>(), Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task GetBranchConnection_ExcludedRole_RefusesEvenIfOptedIn()
    {
        _workspace.Settings.BranchingEnabledRoles.Add(_session.RoleKey);
        _workspace.Settings.McpExcludedRoles.Add(_session.RoleKey);

        await Assert.That(async () => await _tools.GetBranchConnection(
                "prod", "Developer", Region, Cluster, "feature-x", "app", ct: CancellationToken.None))
            .Throws<McpException>().WithMessageContaining("excluded from MCP control");
    }

    [Test]
    public async Task CreateBranch_OptedIn_PassesTtlAndWrapsErrors()
    {
        _workspace.Settings.BranchingEnabledRoles.Add(_session.RoleKey);
        _branches.CreateBranchAsync(_session.Id, Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>())
            .Returns<BranchCreateResult>(_ => throw new ArgumentException("Branch TTL of 48h exceeds the 24h maximum set in Awizzy."));

        await Assert.That(async () => await _tools.CreateBranch(
                "prod", "Developer", Region, Cluster, "feature-x", ttlHours: 48))
            .Throws<McpException>().WithMessageContaining("exceeds the 24h maximum");
        await _branches.Received(1).CreateBranchAsync(
            _session.Id,
            new BranchCreateOptions(Region, Cluster, "feature-x", TimeSpan.FromHours(48)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateBranch_ExistingSameName_ReportsAlreadyExisted()
    {
        _workspace.Settings.BranchingEnabledRoles.Add(_session.RoleKey);
        var owner = _workspace.Settings.InstallationId;
        _branches.CreateBranchAsync(_session.Id, Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>())
            .Returns(new BranchCreateResult(Model("feature-x", owner: owner), Created: false));

        var result = await _tools.CreateBranch("prod", "Developer", Region, Cluster, "feature-x");

        await Assert.That(result.AlreadyExisted).IsTrue();
        await Assert.That(result.Branch.Mine).IsTrue();
    }

    [Test]
    public async Task CreateBranch_OtherOwnBranches_TellsAgentToReuseOrAsk()
    {
        _workspace.Settings.BranchingEnabledRoles.Add(_session.RoleKey);
        _branches.CreateBranchAsync(_session.Id, Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>())
            .Returns<BranchCreateResult>(_ => throw new ExistingBranchesException(Cluster, [Model("feature-a")]));

        await Assert.That(async () => await _tools.CreateBranch("prod", "Developer", Region, Cluster, "feature-b"))
            .Throws<McpException>().WithMessageContaining("feature-a").And.HasMessageContaining("allowAdditional=true");
    }

    [Test]
    public async Task CreateBranch_AllowAdditional_PassedThrough()
    {
        _workspace.Settings.BranchingEnabledRoles.Add(_session.RoleKey);
        _branches.CreateBranchAsync(_session.Id, Arg.Any<BranchCreateOptions>(), Arg.Any<CancellationToken>())
            .Returns(new BranchCreateResult(Model("feature-b"), Created: true));

        var result = await _tools.CreateBranch(
            "prod", "Developer", Region, Cluster, "feature-b", allowAdditional: true);

        await Assert.That(result.AlreadyExisted).IsFalse();
        await _branches.Received(1).CreateBranchAsync(
            _session.Id, Arg.Is<BranchCreateOptions>(o => o.AllowAdditional), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListBranches_MarksOnlyThisInstallsBranchesAsMine()
    {
        _branches.ListBranchesAsync(_session.Id, Region, Cluster, Arg.Any<CancellationToken>())
            .Returns([Model("mine", owner: _workspace.Settings.InstallationId), Model("theirs", owner: Guid.NewGuid())]);

        var result = await _tools.ListBranches("prod", "Developer", Region, Cluster);

        await Assert.That(result.Single(b => b.Name == "mine").Mine).IsTrue();
        await Assert.That(result.Single(b => b.Name == "theirs").Mine).IsFalse();
        await Assert.That(result.Single(b => b.Name == "theirs").CreatedByAwizzy).IsTrue();
    }

    [Test]
    public async Task GetBranchConnection_ReportsTunnelRoute()
    {
        _workspace.Settings.BranchingEnabledRoles.Add(_session.RoleKey);
        var branch = Model("feature-x");
        _branches.ConnectAsync(_session.Id, Region, Cluster, "feature-x", "app", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new BranchConnection(
                branch, new BranchRoute("127.0.0.1", 50123, BranchRouteKind.Tunnel), "app", "token", null));

        var result = await _tools.GetBranchConnection(
            "prod", "Developer", Region, Cluster, "feature-x", "app", ct: CancellationToken.None);

        await Assert.That(result.Route).IsEqualTo("ssm-port-forward");
        await Assert.That(result.Port).IsEqualTo(50123);
        await Assert.That(result.SslMode).IsEqualTo("require");
        await Assert.That(result.BranchEndpoint).IsEqualTo(branch.Endpoint!);
        await Assert.That(result.Password).IsEqualTo("token");
    }
}
