using Awizzy.Core.Models;

namespace Awizzy.Core.Abstractions;

public record BranchTunnelInfo(
    Guid SessionId,
    string BranchArn,
    string BranchName,
    string BastionInstanceId,
    int LocalPort,
    DateTimeOffset? ExpiresAt);

/// <summary>Resolves how this machine reaches a branch endpoint: directly (Twingate, VPN),
/// or through an SSM port-forwarding session on the bastion host chosen for the cluster's VPC.</summary>
public interface IBranchConnectivity
{
    /// <summary>Returns a route to the branch, reusing an open tunnel when there is one.
    /// <paramref name="bastionInstanceId"/> forces port forwarding through that instance and is
    /// remembered as the bastion for the branch's VPC.</summary>
    Task<BranchRoute> OpenAsync(
        Guid sessionId, string region, AuroraBranch branch, string? bastionInstanceId = null, CancellationToken ct = default);

    /// <summary>Closes the tunnel to the branch, if one is open.</summary>
    Task CloseAsync(string branchArn);

    IReadOnlyList<BranchTunnelInfo> Tunnels { get; }

    event EventHandler? TunnelsChanged;
}

public interface ITcpProbe
{
    Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default);
}

public record PortForwardOptions(
    Guid SessionId,
    string Region,
    string BastionInstanceId,
    string RemoteHost,
    int RemotePort);

public interface IBranchTunnel : IAsyncDisposable
{
    int LocalPort { get; }

    /// <summary>True once the forwarding process has ended, e.g. after the SSM idle timeout.</summary>
    bool HasExited { get; }
}

public interface IPortForwardTunnelFactory
{
    /// <summary>Starts an SSM port-forwarding session to the remote host and returns once
    /// the local port accepts connections.</summary>
    Task<IBranchTunnel> StartAsync(PortForwardOptions options, CancellationToken ct = default);
}
