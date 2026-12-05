using Amazon.EC2;
using Amazon.EC2.Model;
using Amazon.RDS;
using Amazon.RDS.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services.Branching;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Awizzy.Core.Tests.Branching.BranchTestData;
using Ec2Tag = Amazon.EC2.Model.Tag;

namespace Awizzy.Core.Tests.Branching;

public class BranchConnectivityTests
{
    // Shadow same-named SDK types brought in by the EC2 and SSM model namespaces.
    private const string Region = BranchTestData.Region;
    private static readonly RoleCredentialSet Credentials = BranchTestData.Credentials;
    private const string BastionId = "i-0123456789abcdef0";
    private const string OfflineId = "i-0123456789abcdef1";
    private const string OtherBastionId = "i-0123456789abcdef2";
    private const string VpcId = "vpc-0123456789abcdef0";

    private readonly Workspace _workspace;
    private readonly AwsSession _session;
    private readonly ISessionManager _sessionManager = Substitute.For<ISessionManager>();
    private readonly IAmazonRDS _rds = Substitute.For<IAmazonRDS>();
    private readonly IAmazonEC2 _ec2 = Substitute.For<IAmazonEC2>();
    private readonly IAmazonSimpleSystemsManagement _ssm = Substitute.For<IAmazonSimpleSystemsManagement>();
    private readonly ITcpProbe _probe = Substitute.For<ITcpProbe>();
    private readonly IPortForwardTunnelFactory _tunnelFactory = Substitute.For<IPortForwardTunnelFactory>();
    private readonly IBranchTunnel _tunnel = Substitute.For<IBranchTunnel>();
    private readonly BranchConnectivity _connectivity;

    public BranchConnectivityTests()
    {
        (_workspace, var state, _session) = CreateWorkspace();
        _sessionManager.GetCachedCredentials(_session.Id).Returns(Credentials);
        var clients = Substitute.For<IAwsClientFactory>();
        clients.CreateRdsClient(Credentials, Region).Returns(_rds);
        clients.CreateEc2Client(Credentials, Region).Returns(_ec2);
        clients.CreateSsmClient(Credentials, Region).Returns(_ssm);

        _rds.DescribeDBSubnetGroupsAsync(Arg.Any<DescribeDBSubnetGroupsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeDBSubnetGroupsResponse { DBSubnetGroups = [new DBSubnetGroup { VpcId = VpcId }] });

        // Running instances in the VPC; only BastionId is online in SSM.
        _ec2.DescribeInstancesAsync(Arg.Is<DescribeInstancesRequest>(r => r.Filters != null), Arg.Any<CancellationToken>())
            .Returns(Instances(
                new Instance { InstanceId = OfflineId, VpcId = VpcId },
                new Instance { InstanceId = BastionId, VpcId = VpcId, Tags = [new Ec2Tag { Key = "Name", Value = "jump-box" }] }));
        _ec2.DescribeInstancesAsync(Arg.Is<DescribeInstancesRequest>(r => r.InstanceIds != null), Arg.Any<CancellationToken>())
            .Returns(call => Instances(new Instance
            {
                InstanceId = call.Arg<DescribeInstancesRequest>().InstanceIds[0],
                VpcId = call.Arg<DescribeInstancesRequest>().InstanceIds[0] == OtherBastionId ? "vpc-0fedcba9876543210" : VpcId,
            }));
        _ssm.DescribeInstanceInformationAsync(Arg.Any<DescribeInstanceInformationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ids = call.Arg<DescribeInstanceInformationRequest>().Filters.Single(f => f.Key == "InstanceIds").Values;
                return new DescribeInstanceInformationResponse
                {
                    InstanceInformationList = ids.Where(id => id != OfflineId)
                        .Select(id => new InstanceInformation { InstanceId = id }).ToList(),
                };
            });

        _tunnel.LocalPort.Returns(50123);
        _tunnelFactory.StartAsync(Arg.Any<PortForwardOptions>(), Arg.Any<CancellationToken>()).Returns(_tunnel);

        _connectivity = new BranchConnectivity(
            state, _sessionManager, clients, _probe, _tunnelFactory, NullLogger<BranchConnectivity>.Instance);
    }

    [After(Test)]
    public async Task Cleanup() => await _connectivity.DisposeAsync();

    private static DescribeInstancesResponse Instances(params Instance[] instances) =>
        new() { Reservations = [new Reservation { Instances = instances.ToList() }] };

    private void Reachable(bool reachable) =>
        _probe.CanConnectAsync(Arg.Any<string>(), 5432, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(reachable);

    private void SaveBastion(string instanceId) =>
        _workspace.Settings.BranchBastions.Add(new BranchBastion(VpcId, instanceId));

    [Test]
    public async Task OpenAsync_AutoAndReachable_ConnectsDirectly()
    {
        Reachable(true);
        var branch = Model("feature-x");

        var route = await _connectivity.OpenAsync(_session.Id, Region, branch);

        await Assert.That(route).IsEqualTo(new BranchRoute(branch.Endpoint!, 5432, BranchRouteKind.Direct));
        await Assert.That(route.SslMode).IsEqualTo("verify-full");
        await _tunnelFactory.DidNotReceive().StartAsync(Arg.Any<PortForwardOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OpenAsync_DirectAndUnreachable_ExplainsTwingate()
    {
        Reachable(false);
        _workspace.Settings.BranchConnectivity = BranchConnectivityMode.Direct;

        await Assert.That(async () => await _connectivity.OpenAsync(_session.Id, Region, Model("feature-x")))
            .Throws<InvalidOperationException>().WithMessageContaining("Twingate");
        await _tunnelFactory.DidNotReceive().StartAsync(Arg.Any<PortForwardOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OpenAsync_AutoAndUnreachable_ForwardsThroughSavedBastion()
    {
        Reachable(false);
        SaveBastion(BastionId);
        var branch = Model("feature-x");

        var route = await _connectivity.OpenAsync(_session.Id, Region, branch);

        await Assert.That(route).IsEqualTo(new BranchRoute("127.0.0.1", 50123, BranchRouteKind.Tunnel));
        await Assert.That(route.SslMode).IsEqualTo("require");
        await _tunnelFactory.Received(1).StartAsync(
            new PortForwardOptions(_session.Id, Region, BastionId, branch.Endpoint!, 5432), Arg.Any<CancellationToken>());
        await _rds.Received(1).DescribeDBSubnetGroupsAsync(
            Arg.Is<DescribeDBSubnetGroupsRequest>(r => r.DBSubnetGroupName == "db-private"), Arg.Any<CancellationToken>());
        await _ec2.DidNotReceive().DescribeInstancesAsync(Arg.Any<DescribeInstancesRequest>(), Arg.Any<CancellationToken>());
        await Assert.That(_connectivity.Tunnels.Single().BastionInstanceId).IsEqualTo(BastionId);
    }

    [Test]
    public async Task OpenAsync_NoBastionSet_ListsOnlineInstancesWithoutPickingOne()
    {
        Reachable(false);

        var ex = await Assert.That(async () => await _connectivity.OpenAsync(_session.Id, Region, Model("feature-x")))
            .Throws<BastionRequiredException>();

        await Assert.That(ex!.VpcId).IsEqualTo(VpcId);
        await Assert.That(ex.Message).Contains($"{BastionId} (jump-box)");
        await Assert.That(ex.Message).DoesNotContain(OfflineId);
        await Assert.That(ex.Message).Contains("Twingate");
        await Assert.That(ex.Candidates).IsEquivalentTo([new BastionCandidate(BastionId, "jump-box")]);
        await _tunnelFactory.DidNotReceive().StartAsync(Arg.Any<PortForwardOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OpenAsync_RequestedBastion_SkipsProbeValidatesAndRemembersIt()
    {
        var branch = Model("feature-x");

        var route = await _connectivity.OpenAsync(_session.Id, Region, branch, BastionId);

        await Assert.That(route.Kind).IsEqualTo(BranchRouteKind.Tunnel);
        await _probe.DidNotReceive().CanConnectAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await _ec2.Received(1).DescribeInstancesAsync(
            Arg.Is<DescribeInstancesRequest>(r => r.InstanceIds != null && r.InstanceIds.Single() == BastionId),
            Arg.Any<CancellationToken>());
        var saved = _workspace.Settings.BranchBastions.Single();
        await Assert.That(saved.VpcId).IsEqualTo(VpcId);
        await Assert.That(saved.InstanceId).IsEqualTo(BastionId);
        await Assert.That(saved.Description).IsEqualTo("prod (111111111111), us-east-2");
    }

    [Test]
    public async Task OpenAsync_RequestedBastionReplacesSavedOneForVpc()
    {
        SaveBastion(OfflineId);

        await _connectivity.OpenAsync(_session.Id, Region, Model("feature-x"), BastionId);

        await Assert.That(_workspace.Settings.BranchBastions.Single().InstanceId).IsEqualTo(BastionId);
    }

    [Test]
    public async Task OpenAsync_RequestedBastionInAnotherVpc_Refuses()
    {
        await Assert.That(async () => await _connectivity.OpenAsync(_session.Id, Region, Model("feature-x"), OtherBastionId))
            .Throws<InvalidOperationException>().WithMessageContaining("but the branch is in VPC");
        await Assert.That(_workspace.Settings.BranchBastions).IsEmpty();
        await _tunnelFactory.DidNotReceive().StartAsync(Arg.Any<PortForwardOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OpenAsync_RequestedBastionOffline_Refuses()
    {
        await Assert.That(async () => await _connectivity.OpenAsync(_session.Id, Region, Model("feature-x"), OfflineId))
            .Throws<InvalidOperationException>().WithMessageContaining("not online in Systems Manager");
        await Assert.That(_workspace.Settings.BranchBastions).IsEmpty();
    }

    [Test]
    public async Task OpenAsync_TunnelMode_SkipsProbeAndReusesLiveTunnel()
    {
        _workspace.Settings.BranchConnectivity = BranchConnectivityMode.Tunnel;
        SaveBastion(BastionId);
        var branch = Model("feature-x");

        await _connectivity.OpenAsync(_session.Id, Region, branch);
        var second = await _connectivity.OpenAsync(_session.Id, Region, branch);

        await Assert.That(second.Port).IsEqualTo(50123);
        await _tunnelFactory.Received(1).StartAsync(Arg.Any<PortForwardOptions>(), Arg.Any<CancellationToken>());
        await _probe.DidNotReceive().CanConnectAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OpenAsync_ExitedTunnel_IsReplaced()
    {
        _workspace.Settings.BranchConnectivity = BranchConnectivityMode.Tunnel;
        SaveBastion(BastionId);
        var branch = Model("feature-x");
        await _connectivity.OpenAsync(_session.Id, Region, branch);
        _tunnel.HasExited.Returns(true);

        await _connectivity.OpenAsync(_session.Id, Region, branch);

        await _tunnel.Received(1).DisposeAsync();
        await _tunnelFactory.Received(2).StartAsync(Arg.Any<PortForwardOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OpenAsync_DifferentRequestedBastion_ReplacesOpenTunnel()
    {
        SaveBastion(OfflineId);
        _workspace.Settings.BranchConnectivity = BranchConnectivityMode.Tunnel;
        var branch = Model("feature-x");
        await _connectivity.OpenAsync(_session.Id, Region, branch);

        await _connectivity.OpenAsync(_session.Id, Region, branch, BastionId);

        await _tunnel.Received(1).DisposeAsync();
        await _tunnelFactory.Received(1).StartAsync(
            new PortForwardOptions(_session.Id, Region, BastionId, branch.Endpoint!, 5432), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SessionStopping_ClosesItsTunnels()
    {
        _workspace.Settings.BranchConnectivity = BranchConnectivityMode.Tunnel;
        SaveBastion(BastionId);
        await _connectivity.OpenAsync(_session.Id, Region, Model("feature-x"));

        _session.State = Core.Models.SessionState.Inactive;
        _sessionManager.SessionChanged += Raise.EventWith(new SessionChangedEventArgs(_session));

        await _tunnel.Received(1).DisposeAsync();
        await Assert.That(_connectivity.Tunnels).IsEmpty();
    }

    [Test]
    public async Task CloseAsync_DisposesTunnel()
    {
        _workspace.Settings.BranchConnectivity = BranchConnectivityMode.Tunnel;
        SaveBastion(BastionId);
        var branch = Model("feature-x");
        await _connectivity.OpenAsync(_session.Id, Region, branch);

        await _connectivity.CloseAsync(branch.Arn);

        await _tunnel.Received(1).DisposeAsync();
        await Assert.That(_connectivity.Tunnels).IsEmpty();
    }
}
