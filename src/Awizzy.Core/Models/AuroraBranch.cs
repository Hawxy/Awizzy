using Amazon.RDS;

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

/// <summary>Who created a branch, relative to this Awizzy install.</summary>
public enum BranchOwnership
{
    Mine,
    OtherAwizzy,
    External,
}

/// <summary>A branch of an Aurora PostgreSQL cluster, as reported by RDS.</summary>
public record AuroraBranch(
    string Name,
    string Arn,
    string ClusterIdentifier,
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
    public bool IsAvailable => Is(BranchStatus.Available);

    public bool IsTransitional => Is(BranchStatus.Creating) || Is(BranchStatus.Deleting);

    public bool IsFailed =>
        Is(BranchStatus.Failed) || Is(BranchStatus.IncompatibleNetwork) || Is(BranchStatus.InsufficientCapacity);

    /// <summary>Branches on their way out, which neither count as existing nor can be reused.</summary>
    public bool IsGone => Is(BranchStatus.Deleting) || Is(BranchStatus.Failed);

    public bool IsOwnedBy(Guid installationId) =>
        string.Equals(Owner, installationId.ToString(), StringComparison.OrdinalIgnoreCase);

    public BranchOwnership OwnershipFor(Guid installationId) =>
        IsOwnedBy(installationId) ? BranchOwnership.Mine
        : CreatedByAwizzy ? BranchOwnership.OtherAwizzy
        : BranchOwnership.External;

    private bool Is(BranchStatus status) => string.Equals(Status, status.Value, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The branch a create call resolved to; <paramref name="Created"/> is false when an
/// existing branch of the same name, owned by this install, was returned instead.</summary>
public record BranchCreateResult(AuroraBranch Branch, bool Created);

/// <summary>Thrown when creating a branch would add to branches this install already has on the
/// cluster, and the caller did not ask for an additional one.</summary>
public class ExistingBranchesException(string cluster, IReadOnlyList<AuroraBranch> branches)
    : InvalidOperationException($"This install already has {Describe(cluster, branches)}. Reuse one, or explicitly allow an additional branch.")
{
    public string Cluster { get; } = cluster;
    public IReadOnlyList<AuroraBranch> Branches { get; } = branches;

    /// <summary>The branches, e.g. "2 branch(es) of 'orders-db': a (available, expires ...), ...".</summary>
    public string Summary => Describe(Cluster, Branches);

    private static string Describe(string cluster, IReadOnlyList<AuroraBranch> branches) =>
        $"{branches.Count} branch(es) of '{cluster}': "
        + string.Join(", ", branches.Select(b => $"{b.Name} ({b.Status}, expires {b.ExpiresAt:yyyy-MM-dd HH:mm}Z)"));
}

/// <summary>The rule for creating a branch on a cluster that already has some: a same-name branch of
/// this install is reused, other same-name branches are refused, and other live branches of this
/// install need explicit permission for another.</summary>
public static class BranchReuse
{
    /// <summary>The cluster branch the name refers to; RDS compares names case-insensitively.</summary>
    public static AuroraBranch? FindSameName(IEnumerable<AuroraBranch> clusterBranches, string name) =>
        clusterBranches.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why a same-name branch cannot be reused, or null when it can.</summary>
    public static string? NameConflict(AuroraBranch sameName, Guid installationId) =>
        !sameName.IsOwnedBy(installationId)
            ? $"A branch named '{sameName.Name}' already exists and belongs to someone else; choose another name."
            : sameName.IsGone
                ? $"Branch '{sameName.Name}' is {sameName.Status}; choose another name."
                : null;

    /// <summary>Returns the branch to reuse, or null when a new one may be created. Throws when the
    /// name cannot be used, or with <see cref="ExistingBranchesException"/> when this install has
    /// other live branches of the cluster and <paramref name="allowAdditional"/> is false.</summary>
    public static AuroraBranch? Resolve(
        IReadOnlyList<AuroraBranch> clusterBranches, string cluster, string name, Guid installationId, bool allowAdditional)
    {
        if (FindSameName(clusterBranches, name) is { } sameName)
        {
            return NameConflict(sameName, installationId) is { } conflict
                ? throw new InvalidOperationException(conflict)
                : sameName;
        }

        var mine = clusterBranches.Where(b => b.IsOwnedBy(installationId) && !b.IsGone).ToList();
        if (!allowAdditional && mine.Count > 0)
            throw new ExistingBranchesException(cluster, mine);
        return null;
    }
}

/// <summary>TTL limits for new branches.</summary>
public static class BranchTtl
{
    public static readonly TimeSpan Min = TimeSpan.FromHours(1);
    public static readonly TimeSpan Default = TimeSpan.FromHours(24);

    /// <summary>The longest TTL RDS accepts.</summary>
    public static readonly TimeSpan Max = TimeSpan.FromDays(90);

    /// <summary>The default TTL, capped by the configured maximum.</summary>
    public static TimeSpan DefaultFor(TimeSpan configuredMax) => Default < configuredMax ? Default : configuredMax;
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

    /// <summary>A postgresql:// URI with the auth token as its password.</summary>
    public string Uri
    {
        get
        {
            var password = AuthToken is { } token ? ":" + System.Uri.EscapeDataString(token) : string.Empty;
            return $"postgresql://{System.Uri.EscapeDataString(User)}{password}@{Route.Host}:{Route.Port}?sslmode={Route.SslMode}";
        }
    }
}
