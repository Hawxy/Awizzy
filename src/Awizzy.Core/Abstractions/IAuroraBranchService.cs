using Awizzy.Core.Models;

namespace Awizzy.Core.Abstractions;

/// <summary>Manages Aurora PostgreSQL branches with an active session's credentials.
/// Every call requires the session to be running.</summary>
public interface IAuroraBranchService
{
    /// <summary>Lists the identifiers of the region's Aurora PostgreSQL clusters, which can be branched.</summary>
    Task<IReadOnlyList<string>> ListClustersAsync(Guid sessionId, string region, CancellationToken ct = default);

    /// <summary>Lists branches in the region, optionally only those of one root cluster.</summary>
    Task<IReadOnlyList<AuroraBranch>> ListBranchesAsync(
        Guid sessionId, string region, string? cluster, CancellationToken ct = default);

    /// <summary>Creates a branch owned by this install. The TTL defaults to the smaller of 24 hours
    /// and <see cref="AppSettings.MaxBranchTtl"/>, and may not exceed the latter.
    /// If this install already has a branch of that name, it is returned instead (Created = false).
    /// If it has other live branches of the cluster, <see cref="ExistingBranchesException"/> is thrown
    /// unless <see cref="BranchCreateOptions.AllowAdditional"/> is set.</summary>
    Task<BranchCreateResult> CreateBranchAsync(Guid sessionId, BranchCreateOptions options, CancellationToken ct = default);

    /// <summary>Deletes a branch this install created and closes any tunnel to it. Other branches
    /// are refused, since deletion cannot be undone.</summary>
    Task<AuroraBranch> DeleteBranchAsync(
        Guid sessionId, string region, string cluster, string branch, CancellationToken ct = default);

    /// <summary>Finds a route to the branch (direct, or through the VPC's bastion host) and issues an
    /// IAM auth token. <paramref name="bastionInstanceId"/> chooses the bastion and is remembered for the VPC.</summary>
    Task<BranchConnection> ConnectAsync(
        Guid sessionId, string region, string cluster, string branch, string dbUser,
        string? bastionInstanceId = null, CancellationToken ct = default);
}
