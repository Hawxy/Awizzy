namespace Awizzy.Core.Models;

/// <summary>How Awizzy reaches a branch endpoint inside its VPC.</summary>
public enum BranchConnectivityMode
{
    /// <summary>Connect directly when the endpoint is reachable (Twingate, VPN),
    /// otherwise forward a local port through SSM on the VPC's bastion host.</summary>
    Auto,

    /// <summary>Always connect to the endpoint directly; requires Twingate or a VPN into the VPC.</summary>
    Direct,

    /// <summary>Always forward a local port through SSM on the VPC's bastion host.</summary>
    Tunnel,
}

/// <summary>An SSM-managed instance that forwards connections to branches in its VPC.
/// <paramref name="Description"/> is display-only (e.g. the account and region it was set from).</summary>
public record BranchBastion(string VpcId, string InstanceId, string? Description = null);

/// <summary>An instance that could serve as a VPC's bastion host.</summary>
public record BastionCandidate(string InstanceId, string? Name)
{
    public string DisplayName => Name is null ? InstanceId : $"{InstanceId} ({Name})";
}

/// <summary>A branch of an Aurora PostgreSQL cluster, as reported by RDS.</summary>
public record AuroraBranch(
    string Name,
    string Arn,
    string ClusterIdentifier,
    string? SourceArn,
    string Status,
    string? Endpoint,
    int Port,
    string? SubnetGroup,
    bool IamAuthEnabled,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    bool CreatedByAwizzy,
    string? Owner = null)
{
    public bool IsAvailable => string.Equals(Status, "available", StringComparison.OrdinalIgnoreCase);

    /// <summary>Branches on their way out, which neither count as existing nor can be reused.</summary>
    public bool IsGone =>
        string.Equals(Status, "deleting", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "failed", StringComparison.OrdinalIgnoreCase);

    public bool IsOwnedBy(Guid installationId) =>
        string.Equals(Owner, installationId.ToString(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>The branch a create call resolved to; <paramref name="Created"/> is false when an
/// existing branch of the same name, owned by this install, was returned instead.</summary>
public record BranchCreateResult(AuroraBranch Branch, bool Created);

/// <summary>Thrown when creating a branch would add to branches this install already has on the
/// cluster, and the caller did not ask for an additional one.</summary>
public class ExistingBranchesException(string cluster, IReadOnlyList<AuroraBranch> branches)
    : InvalidOperationException(
        $"This install already has {branches.Count} branch(es) of '{cluster}': "
        + string.Join(", ", branches.Select(b => $"{b.Name} ({b.Status}, expires {b.ExpiresAt:yyyy-MM-dd HH:mm}Z)"))
        + ". Reuse one, or explicitly allow an additional branch.")
{
    public string Cluster { get; } = cluster;
    public IReadOnlyList<AuroraBranch> Branches { get; } = branches;
}

public record BranchCreateOptions(
    string Region,
    string Cluster,
    string Name,
    TimeSpan? Ttl = null,
    string? SourceBranch = null,
    double? MaxCapacity = null,
    bool AllowAdditional = false);

public enum BranchRouteKind
{
    Direct,
    Tunnel,
}

/// <summary>Where a client should connect to reach a branch.</summary>
public record BranchRoute(string Host, int Port, BranchRouteKind Kind)
{
    /// <summary>A tunnel terminates on localhost, so the server certificate cannot match the host.</summary>
    public string SslMode => Kind == BranchRouteKind.Direct ? "verify-full" : "require";
}

/// <summary>Everything a Postgres client needs to connect to a branch. The auth token is
/// signed for the branch endpoint, so it stays valid when connecting through a tunnel.</summary>
public record BranchConnection(
    AuroraBranch Branch,
    BranchRoute Route,
    string User,
    string? AuthToken,
    DateTimeOffset? AuthTokenExpiresAt)
{
    public string ConnectionString =>
        $"host={Route.Host} port={Route.Port} user={User} sslmode={Route.SslMode}";
}
