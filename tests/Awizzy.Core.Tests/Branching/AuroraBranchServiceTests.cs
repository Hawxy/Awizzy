using Amazon.RDS;
using Amazon.RDS.Model;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static Awizzy.Core.Tests.Branching.BranchTestData;

namespace Awizzy.Core.Tests.Branching;

public class AuroraBranchServiceTests
{
    private readonly Workspace _workspace;
    private readonly AwsSession _session;
    private readonly ISessionManager _sessionManager = Substitute.For<ISessionManager>();
    private readonly IAmazonRDS _rds = Substitute.For<IAmazonRDS>();
    private readonly IBranchConnectivity _connectivity = Substitute.For<IBranchConnectivity>();
    private readonly IWorkspaceRepository _repository;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly AuroraBranchService _service;

    public AuroraBranchServiceTests()
    {
        (_workspace, var state, _session) = CreateWorkspace(out _repository);
        _sessionManager.GetCachedCredentials(_session.Id).Returns(Credentials);
        var clients = Substitute.For<IAwsClientFactory>();
        clients.CreateRdsClient(Credentials, Region).Returns(_rds);
        _rds.CreateBranchAsync(Arg.Any<CreateBranchRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new CreateBranchResponse
            {
                Branch = Branch(call.Arg<CreateBranchRequest>().BranchName, status: "creating", owner: Owner),
            });
        ReturnsBranch(_rds);
        _service = new AuroraBranchService(
            state, _sessionManager, clients, _connectivity, _time, NullLogger<AuroraBranchService>.Instance);
    }

    private Guid Owner => _workspace.Settings.InstallationId;

    [Test]
    public async Task CreateBranchAsync_DefaultsTtlTo24HoursAndTagsBranchWithOwner()
    {
        var result = await _service.CreateBranchAsync(_session.Id, new BranchCreateOptions(Region, Cluster, "feature-x"));

        await _rds.Received(1).CreateBranchAsync(
            Arg.Is<CreateBranchRequest>(r =>
                r.BranchName == "feature-x"
                && r.SourceDBClusterIdentifier == Cluster
                && r.TtlSeconds == 86400
                && r.SourceBranchName == null
                && r.Tags.Count == 2
                && r.Tags.Any(t => t.Key == "created-by" && t.Value == "awizzy")
                && r.Tags.Any(t => t.Key == "awizzy-owner" && t.Value == Owner.ToString())),
            Arg.Any<CancellationToken>());
        await Assert.That(result.Created).IsTrue();
        await Assert.That(result.Branch.Status).IsEqualTo("creating");
        await Assert.That(result.Branch.ClusterIdentifier).IsEqualTo(Cluster);
        await Assert.That(result.Branch.IsOwnedBy(Owner)).IsTrue();
    }

    [Test]
    public async Task CreateBranchAsync_SavesInstallationIdBeforeCreating()
    {
        await _service.CreateBranchAsync(_session.Id, new BranchCreateOptions(Region, Cluster, "feature-x"));

        Received.InOrder(() =>
        {
            _repository.SaveAsync(_workspace, Arg.Any<CancellationToken>());
            _rds.CreateBranchAsync(Arg.Any<CreateBranchRequest>(), Arg.Any<CancellationToken>());
        });
    }

    [Test]
    [Arguments("feature-x")]
    [Arguments("FEATURE-X")]
    public async Task CreateBranchAsync_OwnSameNameBranch_ReturnsItWithoutCreating(string name)
    {
        ReturnsBranch(_rds, Branch("feature-x", status: "creating", owner: Owner));

        var result = await _service.CreateBranchAsync(_session.Id, new BranchCreateOptions(Region, Cluster, name));

        await Assert.That(result.Created).IsFalse();
        await Assert.That(result.Branch.Name).IsEqualTo("feature-x");
        await _rds.DidNotReceive().CreateBranchAsync(Arg.Any<CreateBranchRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateBranchAsync_SameNameOwnedBySomeoneElse_Refuses()
    {
        ReturnsBranch(_rds, Branch("feature-x", owner: Guid.NewGuid()));

        await Assert.That(async () => await _service.CreateBranchAsync(
                _session.Id, new BranchCreateOptions(Region, Cluster, "feature-x")))
            .Throws<InvalidOperationException>().WithMessageContaining("belongs to someone else");
        await _rds.DidNotReceive().CreateBranchAsync(Arg.Any<CreateBranchRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateBranchAsync_OwnSameNameBranchBeingDeleted_Refuses()
    {
        ReturnsBranch(_rds, Branch("feature-x", status: "deleting", owner: Owner));

        await Assert.That(async () => await _service.CreateBranchAsync(
                _session.Id, new BranchCreateOptions(Region, Cluster, "feature-x")))
            .Throws<InvalidOperationException>().WithMessageContaining("is deleting");
    }

    [Test]
    public async Task CreateBranchAsync_OtherOwnLiveBranches_ThrowsWithThem()
    {
        ReturnsBranch(_rds,
            Branch("feature-a", owner: Owner),
            Branch("old", status: "deleting", owner: Owner),
            Branch("theirs", owner: Guid.NewGuid()),
            Branch("manual", createdByAwizzy: false));

        var ex = await Assert.That(async () => await _service.CreateBranchAsync(
                _session.Id, new BranchCreateOptions(Region, Cluster, "feature-b")))
            .Throws<ExistingBranchesException>();

        await Assert.That(ex!.Branches.Select(b => b.Name)).IsEquivalentTo(["feature-a"]);
        await Assert.That(ex.Cluster).IsEqualTo(Cluster);
        await _rds.DidNotReceive().CreateBranchAsync(Arg.Any<CreateBranchRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateBranchAsync_OnlyOthersBranches_Creates()
    {
        ReturnsBranch(_rds, Branch("theirs", owner: Guid.NewGuid()), Branch("manual", createdByAwizzy: false));

        var result = await _service.CreateBranchAsync(_session.Id, new BranchCreateOptions(Region, Cluster, "feature-b"));

        await Assert.That(result.Created).IsTrue();
    }

    [Test]
    public async Task CreateBranchAsync_AllowAdditional_CreatesAlongsideOwnBranches()
    {
        ReturnsBranch(_rds, Branch("feature-a", owner: Owner));

        var result = await _service.CreateBranchAsync(
            _session.Id, new BranchCreateOptions(Region, Cluster, "feature-b", AllowAdditional: true));

        await Assert.That(result.Created).IsTrue();
        await _rds.Received(1).CreateBranchAsync(
            Arg.Is<CreateBranchRequest>(r => r.BranchName == "feature-b"), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateBranchAsync_DefaultTtlIsCappedByLowerMaximum()
    {
        _workspace.Settings.MaxBranchTtl = TimeSpan.FromHours(4);

        await _service.CreateBranchAsync(_session.Id, new BranchCreateOptions(Region, Cluster, "feature-x"));

        await _rds.Received(1).CreateBranchAsync(
            Arg.Is<CreateBranchRequest>(r => r.TtlSeconds == 4 * 3600), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateBranchAsync_TtlAboveMaximum_Refuses()
    {
        await Assert.That(async () => await _service.CreateBranchAsync(
                _session.Id, new BranchCreateOptions(Region, Cluster, "feature-x", TimeSpan.FromHours(48))))
            .Throws<ArgumentException>().WithMessageContaining("exceeds the 24h maximum");
        await _rds.DidNotReceive().CreateBranchAsync(Arg.Any<CreateBranchRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateBranchAsync_FromBranchWithTtl_Refuses()
    {
        await Assert.That(async () => await _service.CreateBranchAsync(
                _session.Id,
                new BranchCreateOptions(Region, Cluster, "child", TimeSpan.FromHours(2), SourceBranch: "parent")))
            .Throws<ArgumentException>().WithMessageContaining("expires with its source");
    }

    [Test]
    public async Task CreateBranchAsync_FromBranch_SendsNoTtl()
    {
        await _service.CreateBranchAsync(
            _session.Id, new BranchCreateOptions(Region, Cluster, "child", SourceBranch: "parent", MaxCapacity: 4));

        await _rds.Received(1).CreateBranchAsync(
            Arg.Is<CreateBranchRequest>(r =>
                r.SourceBranchName == "parent" && r.TtlSeconds == null && r.ScalingConfiguration.MaxCapacity == 4),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("1-starts-with-digit")]
    [Arguments("has_underscore")]
    [Arguments("")]
    public async Task CreateBranchAsync_InvalidName_Refuses(string name)
    {
        await Assert.That(async () => await _service.CreateBranchAsync(
                _session.Id, new BranchCreateOptions(Region, Cluster, name)))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task CreateBranchAsync_InactiveSession_Refuses()
    {
        _sessionManager.GetCachedCredentials(_session.Id).Returns((RoleCredentialSet?)null);

        await Assert.That(async () => await _service.CreateBranchAsync(
                _session.Id, new BranchCreateOptions(Region, Cluster, "feature-x")))
            .Throws<InvalidOperationException>().WithMessageContaining("not active");
    }

    [Test]
    public async Task ListClustersAsync_ListsAuroraPostgresClustersSorted()
    {
        _rds.DescribeDBClustersAsync(Arg.Any<DescribeDBClustersRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new DescribeDBClustersResponse { DBClusters = [new DBCluster { DBClusterIdentifier = "orders-db" }], Marker = "next" },
                new DescribeDBClustersResponse { DBClusters = [new DBCluster { DBClusterIdentifier = "billing-db" }] });

        var clusters = await _service.ListClustersAsync(_session.Id, Region);

        await Assert.That(clusters).IsEquivalentTo(["billing-db", "orders-db"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await _rds.Received(2).DescribeDBClustersAsync(
            Arg.Is<DescribeDBClustersRequest>(r =>
                r.Filters.Single().Name == "engine" && r.Filters.Single().Values.Single() == "aurora-postgresql"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListBranchesAsync_FollowsMarkers()
    {
        _rds.DescribeBranchesAsync(Arg.Any<DescribeBranchesRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new DescribeBranchesResponse { Branches = [Branch("a")], Marker = "next" },
                new DescribeBranchesResponse { Branches = [Branch("b", createdByAwizzy: false)] });

        var branches = await _service.ListBranchesAsync(_session.Id, Region, Cluster);

        await Assert.That(branches.Select(b => b.Name)).IsEquivalentTo(["a", "b"]);
        await Assert.That(branches[0].CreatedByAwizzy).IsTrue();
        await Assert.That(branches[1].CreatedByAwizzy).IsFalse();
        await _rds.Received(2).DescribeBranchesAsync(
            Arg.Is<DescribeBranchesRequest>(r => r.DBClusterIdentifier == Cluster), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeleteBranchAsync_BranchNotOwnedByThisInstall_Refuses(bool otherAwizzy)
    {
        ReturnsBranch(_rds, otherAwizzy ? Branch("other", owner: Guid.NewGuid()) : Branch("other", createdByAwizzy: false));

        await Assert.That(async () => await _service.DeleteBranchAsync(_session.Id, Region, Cluster, "other"))
            .Throws<InvalidOperationException>().WithMessageContaining("not created by this Awizzy install");
        await _rds.DidNotReceive().DeleteBranchAsync(Arg.Any<DeleteBranchRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteBranchAsync_ClosesTunnelAndDeletesByNameAndCluster()
    {
        var branch = Branch("feature-x", owner: Owner);
        ReturnsBranch(_rds, branch);
        _rds.DeleteBranchAsync(Arg.Any<DeleteBranchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DeleteBranchResponse { Branch = Branch("feature-x", status: "deleting") });

        var result = await _service.DeleteBranchAsync(_session.Id, Region, Cluster, branch.BranchArn);

        await _connectivity.Received(1).CloseAsync(branch.BranchArn);
        await _rds.Received(1).DeleteBranchAsync(
            Arg.Is<DeleteBranchRequest>(r => r.BranchName == "feature-x" && r.DBClusterIdentifier == Cluster),
            Arg.Any<CancellationToken>());
        await Assert.That(result.Status).IsEqualTo("deleting");
    }

    [Test]
    public async Task ConnectAsync_UnavailableBranch_Refuses()
    {
        ReturnsBranch(_rds, Branch("feature-x", status: "creating"));

        await Assert.That(async () => await _service.ConnectAsync(_session.Id, Region, Cluster, "feature-x", "app"))
            .Throws<InvalidOperationException>().WithMessageContaining("is creating");
    }

    [Test]
    public async Task ConnectAsync_ReturnsRouteAndTokenSignedForBranchEndpoint()
    {
        var branch = Branch("feature-x");
        ReturnsBranch(_rds, branch);
        _connectivity.OpenAsync(_session.Id, Region, Arg.Any<AuroraBranch>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new BranchRoute("127.0.0.1", 50123, BranchRouteKind.Tunnel));

        var connection = await _service.ConnectAsync(_session.Id, Region, Cluster, "feature-x", "app");

        await Assert.That(connection.Route.Port).IsEqualTo(50123);
        await Assert.That(connection.AuthToken).StartsWith($"{branch.Endpoint}:5432/?");
        await Assert.That(connection.AuthToken!).Contains("DBUser=app");
        await Assert.That(connection.AuthTokenExpiresAt).IsEqualTo(_time.GetUtcNow().AddMinutes(15));
        await Assert.That(connection.ConnectionString)
            .IsEqualTo("host=127.0.0.1 port=50123 user=app sslmode=require");
    }
}
