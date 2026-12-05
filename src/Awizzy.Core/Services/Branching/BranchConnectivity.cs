using System.Collections.Concurrent;
using System.Net;
using Amazon.EC2.Model;
using Amazon.RDS.Model;
using Amazon.SimpleSystemsManagement.Model;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Microsoft.Extensions.Logging;
using Ec2Filter = Amazon.EC2.Model.Filter;

namespace Awizzy.Core.Services.Branching;

/// <summary>Routes to branches directly when this machine can reach the VPC (Twingate, VPN), and
/// otherwise through an SSM port-forwarding session on the VPC's bastion host. The bastion is
/// whichever instance the user or agent named for that VPC; Awizzy never picks one itself.
/// Tunnels close when their session stops.</summary>
public sealed class BranchConnectivity : IBranchConnectivity, IAsyncDisposable
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How many candidate instances an error message lists.</summary>
    private const int CandidatesListed = 10;

    private readonly WorkspaceState _state;
    private readonly ISessionManager _sessionManager;
    private readonly IAwsClientFactory _clients;
    private readonly ITcpProbe _probe;
    private readonly IPortForwardTunnelFactory _tunnelFactory;
    private readonly ILogger<BranchConnectivity> _logger;
    private readonly Dictionary<string, OpenTunnel> _tunnels = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>VPC ids by (account, region, DB subnet group); a subnet group never changes VPC.</summary>
    private readonly ConcurrentDictionary<(string Account, string Region, string SubnetGroup), string> _vpcIds = new();

    private sealed record OpenTunnel(BranchTunnelInfo Info, IBranchTunnel Tunnel);

    public BranchConnectivity(
        WorkspaceState state,
        ISessionManager sessionManager,
        IAwsClientFactory clients,
        ITcpProbe probe,
        IPortForwardTunnelFactory tunnelFactory,
        ILogger<BranchConnectivity> logger)
    {
        _state = state;
        _sessionManager = sessionManager;
        _clients = clients;
        _probe = probe;
        _tunnelFactory = tunnelFactory;
        _logger = logger;
        _sessionManager.SessionChanged += OnSessionChanged;
    }

    public event EventHandler? TunnelsChanged;

    public IReadOnlyList<BranchTunnelInfo> Tunnels
    {
        get
        {
            lock (_lock)
                return _tunnels.Values.Select(t => t.Info).ToList();
        }
    }

    public async Task<BranchRoute> OpenAsync(
        Guid sessionId, string region, AuroraBranch branch, string? bastionInstanceId = null, CancellationToken ct = default)
    {
        var endpoint = branch.Endpoint
                       ?? throw new InvalidOperationException($"Branch '{branch.Name}' has no endpoint yet.");

        var reusable = await GetOpenTunnelAsync(sessionId, branch.Arn, bastionInstanceId);
        if (reusable is not null)
            return new BranchRoute(IPAddress.Loopback.ToString(), reusable.LocalPort, BranchRouteKind.Tunnel);

        // Naming a bastion is an explicit request for port forwarding, so skip the direct probe.
        var mode = _state.Workspace.Settings.BranchConnectivity;
        if (mode != BranchConnectivityMode.Tunnel && bastionInstanceId is null)
        {
            if (await _probe.CanConnectAsync(endpoint, branch.Port, ProbeTimeout, ct))
                return new BranchRoute(endpoint, branch.Port, BranchRouteKind.Direct);

            if (mode == BranchConnectivityMode.Direct)
                throw new InvalidOperationException(
                    $"{endpoint}:{branch.Port} is not reachable from this machine. Connect Twingate (or your VPN) "
                    + "to the cluster's VPC, or set branch connectivity to Auto or Tunnel in Awizzy settings.");
        }

        return await OpenTunnelAsync(sessionId, region, branch, endpoint, bastionInstanceId, ct);
    }

    /// <summary>Returns the session's tunnel to the branch, dropping it if its process has ended
    /// or a different bastion was requested.</summary>
    private async Task<BranchTunnelInfo?> GetOpenTunnelAsync(Guid sessionId, string branchArn, string? bastionInstanceId)
    {
        OpenTunnel? stale;
        lock (_lock)
        {
            if (!_tunnels.TryGetValue(branchArn, out var open) || open.Info.SessionId != sessionId)
                return null;
            if (!open.Tunnel.HasExited
                && (bastionInstanceId is null || string.Equals(open.Info.BastionInstanceId, bastionInstanceId, StringComparison.Ordinal)))
                return open.Info;
            _tunnels.Remove(branchArn);
            stale = open;
        }

        await stale.Tunnel.DisposeAsync();
        TunnelsChanged?.Invoke(this, EventArgs.Empty);
        return null;
    }

    private async Task<BranchRoute> OpenTunnelAsync(
        Guid sessionId, string region, AuroraBranch branch, string endpoint, string? requestedBastion, CancellationToken ct)
    {
        var (session, credentials) = _state.RequireActive(_sessionManager, sessionId);
        var bastion = await ResolveBastionAsync(session, credentials, region, branch, requestedBastion, ct);

        // The bastion resolves the endpoint inside the VPC, so no local DNS lookup is needed.
        var tunnel = await _tunnelFactory.StartAsync(
            new PortForwardOptions(sessionId, region, bastion, endpoint, branch.Port), ct);
        var info = new BranchTunnelInfo(sessionId, branch.Arn, bastion, tunnel.LocalPort);

        OpenTunnel? replaced;
        lock (_lock)
        {
            _tunnels.Remove(branch.Arn, out replaced);
            _tunnels[branch.Arn] = new OpenTunnel(info, tunnel);
        }

        if (replaced is not null)
            await replaced.Tunnel.DisposeAsync();
        TunnelsChanged?.Invoke(this, EventArgs.Empty);
        return new BranchRoute(IPAddress.Loopback.ToString(), tunnel.LocalPort, BranchRouteKind.Tunnel);
    }

    /// <summary>Uses the requested bastion (after checking it is in the branch's VPC and online,
    /// then remembering it for the VPC), or the one saved for the VPC. With neither, fails with
    /// the VPC's SSM-online instances so the caller can ask the user which one to use.</summary>
    private async Task<string> ResolveBastionAsync(
        AwsSession session, RoleCredentialSet credentials, string region, AuroraBranch branch,
        string? requestedBastion, CancellationToken ct)
    {
        var vpcId = await GetVpcIdAsync(session, credentials, region, branch, ct);
        var settings = _state.Workspace.Settings;

        if (requestedBastion is { Length: > 0 })
        {
            await EnsureUsableBastionAsync(credentials, region, vpcId, requestedBastion, ct);
            await RememberBastionAsync(session, region, vpcId, requestedBastion);
            return requestedBastion;
        }

        var saved = settings.BranchBastions.FirstOrDefault(b => string.Equals(b.VpcId, vpcId, StringComparison.Ordinal));
        if (saved is not null)
            return saved.InstanceId;

        var candidates = await ListOnlineInstancesAsync(credentials, region, vpcId, ct);
        var listed = candidates.Count == 0
            ? "No instances in it are online in Systems Manager."
            : "Instances online in Systems Manager: "
              + string.Join(", ", candidates.Take(CandidatesListed).Select(c => c.DisplayName))
              + (candidates.Count > CandidatesListed ? $", and {candidates.Count - CandidatesListed} more." : ".");
        throw new BastionRequiredException(vpcId, candidates,
            $"{branch.Endpoint} is not reachable directly and no bastion host is set for VPC {vpcId}. Connect Twingate "
            + "(or your VPN), or choose a bastion: pass its instance id, or add it in Awizzy settings. " + listed);
    }

    private async Task<string> GetVpcIdAsync(
        AwsSession session, RoleCredentialSet credentials, string region, AuroraBranch branch, CancellationToken ct)
    {
        if (branch.SubnetGroup is not { Length: > 0 } subnetGroup)
            throw new InvalidOperationException($"Branch '{branch.Name}' reports no DB subnet group, so its VPC is unknown.");

        var key = (session.AccountId, region, subnetGroup);
        if (_vpcIds.TryGetValue(key, out var cached))
            return cached;

        using var rds = _clients.CreateRdsClient(credentials, region);
        var groups = await rds.DescribeDBSubnetGroupsAsync(
            new DescribeDBSubnetGroupsRequest { DBSubnetGroupName = subnetGroup }, ct);
        var vpcId = groups.DBSubnetGroups?.FirstOrDefault()?.VpcId;
        if (string.IsNullOrEmpty(vpcId))
            throw new InvalidOperationException($"Could not determine the VPC of DB subnet group '{subnetGroup}'.");
        _vpcIds[key] = vpcId;
        return vpcId;
    }

    private async Task EnsureUsableBastionAsync(
        RoleCredentialSet credentials, string region, string vpcId, string instanceId, CancellationToken ct)
    {
        using (var ec2 = _clients.CreateEc2Client(credentials, region))
        {
            var response = await ec2.DescribeInstancesAsync(
                new DescribeInstancesRequest { InstanceIds = [instanceId] }, ct);
            var instance = response.Reservations?.SelectMany(r => r.Instances ?? []).FirstOrDefault()
                           ?? throw new InvalidOperationException($"Instance {instanceId} was not found in {region}.");
            if (!string.Equals(instance.VpcId, vpcId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Instance {instanceId} is in VPC {instance.VpcId}, but the branch is in VPC {vpcId}.");
        }

        if (!(await GetOnlineIdsAsync(credentials, region, [instanceId], ct)).Contains(instanceId))
            throw new InvalidOperationException(
                $"Instance {instanceId} is not online in Systems Manager; check its SSM agent and instance profile.");
    }

    private async Task RememberBastionAsync(AwsSession session, string region, string vpcId, string instanceId)
    {
        var settings = _state.Workspace.Settings;
        var existing = settings.BranchBastions.FirstOrDefault(b => string.Equals(b.VpcId, vpcId, StringComparison.Ordinal));
        if (existing?.InstanceId == instanceId)
            return;

        var description = $"{session.AccountName} ({session.AccountId}), {region}";
        settings.BranchBastions.RemoveAll(b => string.Equals(b.VpcId, vpcId, StringComparison.Ordinal));
        settings.BranchBastions.Add(new BranchBastion(vpcId, instanceId, description));
        try
        {
            await _state.SaveAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Saving bastion {Instance} for {Vpc} failed; it applies until restart.", instanceId, vpcId);
        }
    }

    private async Task<List<BastionCandidate>> ListOnlineInstancesAsync(
        RoleCredentialSet credentials, string region, string vpcId, CancellationToken ct)
    {
        List<(string Id, string? Name)> running;
        using (var ec2 = _clients.CreateEc2Client(credentials, region))
        {
            var response = await ec2.DescribeInstancesAsync(new DescribeInstancesRequest
            {
                Filters =
                [
                    new Ec2Filter { Name = "vpc-id", Values = [vpcId] },
                    new Ec2Filter { Name = "instance-state-name", Values = ["running"] },
                ],
            }, ct);
            running = (response.Reservations ?? [])
                .SelectMany(r => r.Instances ?? [])
                .Select(i => (i.InstanceId, i.Tags?.FirstOrDefault(t => t.Key == "Name")?.Value))
                .ToList();
        }

        if (running.Count == 0)
            return [];

        var onlineIds = await GetOnlineIdsAsync(credentials, region, running.Select(r => r.Id).ToList(), ct);
        return running
            .Where(r => onlineIds.Contains(r.Id))
            .Select(r => new BastionCandidate(r.Id, r.Name))
            .ToList();
    }

    /// <summary>Which of the instances are online in Systems Manager.</summary>
    private async Task<HashSet<string>> GetOnlineIdsAsync(
        RoleCredentialSet credentials, string region, List<string> instanceIds, CancellationToken ct)
    {
        using var ssm = _clients.CreateSsmClient(credentials, region);
        var online = await ssm.DescribeInstanceInformationAsync(new DescribeInstanceInformationRequest
        {
            Filters =
            [
                new InstanceInformationStringFilter { Key = "InstanceIds", Values = instanceIds },
                new InstanceInformationStringFilter { Key = "PingStatus", Values = ["Online"] },
            ],
        }, ct);
        return (online.InstanceInformationList ?? []).Select(i => i.InstanceId).ToHashSet(StringComparer.Ordinal);
    }

    public async Task CloseAsync(string branchArn)
    {
        OpenTunnel? removed;
        lock (_lock)
            _tunnels.Remove(branchArn, out removed);

        if (removed is null)
            return;
        await removed.Tunnel.DisposeAsync();
        TunnelsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task CloseSessionTunnelsAsync(Guid sessionId)
    {
        List<string> arns;
        lock (_lock)
            arns = _tunnels.Values.Where(t => t.Info.SessionId == sessionId).Select(t => t.Info.BranchArn).ToList();

        foreach (var arn in arns)
            await CloseAsync(arn);
    }

    private async void OnSessionChanged(object? sender, SessionChangedEventArgs e)
    {
        if (e.Session.State is not (SessionState.Inactive or SessionState.Error))
            return;

        try
        {
            await CloseSessionTunnelsAsync(e.Session.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Closing tunnels for {Session} failed.", e.Session.DisplayName);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _sessionManager.SessionChanged -= OnSessionChanged;
        List<OpenTunnel> all;
        lock (_lock)
        {
            all = [.. _tunnels.Values];
            _tunnels.Clear();
        }

        foreach (var tunnel in all)
            await tunnel.Tunnel.DisposeAsync();
    }
}

/// <summary>Thrown when a branch needs port forwarding but its VPC has no bastion host set.
/// <see cref="Candidates"/> are the VPC's running, SSM-online instances to choose from.</summary>
public class BastionRequiredException(string vpcId, IReadOnlyList<BastionCandidate> candidates, string message)
    : InvalidOperationException(message)
{
    public string VpcId { get; } = vpcId;
    public IReadOnlyList<BastionCandidate> Candidates { get; } = candidates;
}
