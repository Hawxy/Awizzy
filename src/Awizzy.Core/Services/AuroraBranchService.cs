using System.Text.RegularExpressions;
using Amazon;
using Amazon.RDS;
using Amazon.RDS.Model;
using Amazon.RDS.Util;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Microsoft.Extensions.Logging;

namespace Awizzy.Core.Services;

public partial class AuroraBranchService(
    WorkspaceState state,
    ISessionManager sessionManager,
    IAwsClientFactory clients,
    IBranchConnectivity connectivity,
    TimeProvider time,
    ILogger<AuroraBranchService> logger) : IAuroraBranchService
{
    public const string CreatedByTagKey = "created-by";
    public const string CreatedByTagValue = "awizzy";
    public const string OwnerTagKey = "awizzy-owner";

    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan MinTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan AuthTokenLifetime = TimeSpan.FromMinutes(15);

    public async Task<IReadOnlyList<string>> ListClustersAsync(
        Guid sessionId, string region, CancellationToken ct = default)
    {
        using var rds = CreateRdsClient(sessionId, region);
        var request = new DescribeDBClustersRequest
        {
            Filters = [new Filter { Name = "engine", Values = ["aurora-postgresql"] }],
            MaxRecords = 100,
        };
        var clusters = new List<string>();
        do
        {
            var response = await rds.DescribeDBClustersAsync(request, ct);
            clusters.AddRange((response.DBClusters ?? []).Select(c => c.DBClusterIdentifier));
            request.Marker = response.Marker;
        } while (!string.IsNullOrEmpty(request.Marker));

        return clusters.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<AuroraBranch>> ListBranchesAsync(
        Guid sessionId, string region, string? cluster, CancellationToken ct = default)
    {
        using var rds = CreateRdsClient(sessionId, region);
        return await DescribeClusterBranchesAsync(rds, cluster is { Length: > 0 } ? cluster : null, ct);
    }

    public async Task<BranchCreateResult> CreateBranchAsync(
        Guid sessionId, BranchCreateOptions options, CancellationToken ct = default)
    {
        if (!BranchNamePattern().IsMatch(options.Name))
            throw new ArgumentException(
                "Branch names must be 1-63 letters, digits, or hyphens and start with a letter.");

        var installationId = state.Workspace.Settings.InstallationId;
        var request = new CreateBranchRequest
        {
            BranchName = options.Name,
            SourceDBClusterIdentifier = options.Cluster,
            Tags =
            [
                new Tag { Key = CreatedByTagKey, Value = CreatedByTagValue },
                new Tag { Key = OwnerTagKey, Value = installationId.ToString() },
            ],
        };

        if (options.SourceBranch is { Length: > 0 })
        {
            // A child branch always expires with its source, so RDS rejects an explicit TTL.
            if (options.Ttl is not null)
                throw new ArgumentException("A branch created from another branch expires with its source; omit the TTL.");
            request.SourceBranchName = options.SourceBranch;
        }
        else
        {
            var maxTtl = state.Workspace.Settings.MaxBranchTtl;
            var ttl = options.Ttl ?? (DefaultTtl < maxTtl ? DefaultTtl : maxTtl);
            if (ttl < MinTtl)
                throw new ArgumentException("Branch TTL must be at least 1 hour.");
            if (ttl > maxTtl)
                throw new ArgumentException(
                    $"Branch TTL of {ttl.TotalHours:0.#}h exceeds the {maxTtl.TotalHours:0.#}h maximum set in Awizzy.");
            request.TtlSeconds = (long)ttl.TotalSeconds;
        }

        if (options.MaxCapacity is { } capacity)
            request.ScalingConfiguration = new BranchScalingConfiguration { MaxCapacity = capacity };

        using var rds = CreateRdsClient(sessionId, options.Region);
        var existing = await DescribeClusterBranchesAsync(rds, options.Cluster, ct);

        // RDS treats names case-insensitively within a cluster.
        var sameName = existing.FirstOrDefault(b => string.Equals(b.Name, options.Name, StringComparison.OrdinalIgnoreCase));
        if (sameName is not null)
        {
            if (!sameName.IsOwnedBy(installationId))
                throw new InvalidOperationException(
                    $"A branch named '{sameName.Name}' already exists on '{options.Cluster}' and belongs to someone else; choose another name.");
            if (sameName.IsGone)
                throw new InvalidOperationException(
                    $"Branch '{sameName.Name}' is {sameName.Status}; choose another name.");
            return new BranchCreateResult(sameName, Created: false);
        }

        if (!options.AllowAdditional)
        {
            var mine = existing.Where(b => b.IsOwnedBy(installationId) && !b.IsGone).ToList();
            if (mine.Count > 0)
                throw new ExistingBranchesException(options.Cluster, mine);
        }

        // The owner id only matters once a branch carries it, so make sure it is on disk.
        await state.SaveAsync(ct);

        var response = await rds.CreateBranchAsync(request, ct);
        var branch = ToModel(response.Branch);
        logger.LogInformation("Created branch {Branch} of {Cluster}, expiring {ExpiresAt}.",
            branch.Name, branch.ClusterIdentifier, branch.ExpiresAt);
        return new BranchCreateResult(branch, Created: true);
    }

    public async Task<AuroraBranch> DeleteBranchAsync(
        Guid sessionId, string region, string cluster, string branch, CancellationToken ct = default)
    {
        using var rds = CreateRdsClient(sessionId, region);
        var existing = await DescribeOneAsync(rds, cluster, branch, ct);
        if (!existing.IsOwnedBy(state.Workspace.Settings.InstallationId))
            throw new InvalidOperationException(
                $"Branch '{existing.Name}' was not created by this Awizzy install; delete it from the AWS console or CLI.");

        await connectivity.CloseAsync(existing.Arn);
        var response = await rds.DeleteBranchAsync(
            new DeleteBranchRequest { BranchName = existing.Name, DBClusterIdentifier = cluster }, ct);
        logger.LogInformation("Deleted branch {Branch} of {Cluster}.", existing.Name, cluster);
        return response.Branch is null ? existing with { Status = "deleting" } : ToModel(response.Branch);
    }

    public async Task<BranchConnection> ConnectAsync(
        Guid sessionId, string region, string cluster, string branch, string dbUser,
        string? bastionInstanceId = null, CancellationToken ct = default)
    {
        var credentials = GetCredentials(sessionId);
        AuroraBranch existing;
        using (var rds = clients.CreateRdsClient(credentials, region))
            existing = await DescribeOneAsync(rds, cluster, branch, ct);

        if (!existing.IsAvailable || existing.Endpoint is null)
            throw new InvalidOperationException(
                $"Branch '{existing.Name}' is {existing.Status}; it can be connected to once it is available.");

        var route = await connectivity.OpenAsync(sessionId, region, existing, bastionInstanceId, ct);
        if (!existing.IamAuthEnabled)
            return new BranchConnection(existing, route, dbUser, null, null);

        // The token is signed for the real endpoint, which is what the server checks,
        // so it works unchanged when the connection goes through a local tunnel.
        var token = RDSAuthTokenGenerator.GenerateAuthToken(
            AwsClientFactory.ToAwsCredentials(credentials),
            RegionEndpoint.GetBySystemName(region),
            existing.Endpoint,
            existing.Port,
            dbUser);
        return new BranchConnection(existing, route, dbUser, token, time.GetUtcNow() + AuthTokenLifetime);
    }

    public static AuroraBranch ToModel(Branch branch) => new(
        branch.BranchName,
        branch.BranchArn,
        ClusterIdentifierFromArn(branch.RootArn),
        branch.SourceArn,
        branch.Status?.Value ?? "unknown",
        branch.Endpoint,
        branch.Port ?? 5432,
        branch.DBSubnetGroup,
        branch.IAMDatabaseAuthenticationEnabled ?? false,
        ToOffset(branch.BranchCreateTime),
        ToOffset(branch.BranchExpiryTime),
        branch.TagList?.Any(t => t.Key == CreatedByTagKey && t.Value == CreatedByTagValue) ?? false,
        branch.TagList?.FirstOrDefault(t => t.Key == OwnerTagKey)?.Value);

    private static async Task<List<AuroraBranch>> DescribeClusterBranchesAsync(
        IAmazonRDS rds, string? cluster, CancellationToken ct)
    {
        var request = new DescribeBranchesRequest { DBClusterIdentifier = cluster, MaxRecords = 100 };
        var branches = new List<AuroraBranch>();
        do
        {
            var response = await rds.DescribeBranchesAsync(request, ct);
            branches.AddRange((response.Branches ?? []).Select(ToModel));
            request.Marker = response.Marker;
        } while (!string.IsNullOrEmpty(request.Marker));

        return branches;
    }

    private static async Task<AuroraBranch> DescribeOneAsync(
        IAmazonRDS rds, string cluster, string branch, CancellationToken ct)
    {
        var response = await rds.DescribeBranchesAsync(
            new DescribeBranchesRequest { DBClusterIdentifier = cluster, BranchName = branch }, ct);
        var match = response.Branches?.FirstOrDefault()
                    ?? throw new InvalidOperationException($"Branch '{branch}' of cluster '{cluster}' was not found.");
        return ToModel(match);
    }

    /// <summary>The root ARN ends in "cluster:&lt;identifier&gt;".</summary>
    private static string ClusterIdentifierFromArn(string? arn)
    {
        if (string.IsNullOrEmpty(arn))
            return string.Empty;
        var index = arn.LastIndexOf(':');
        return index < 0 ? arn : arn[(index + 1)..];
    }

    private static DateTimeOffset? ToOffset(DateTime? value) =>
        value switch
        {
            null => null,
            { Kind: DateTimeKind.Unspecified } v => new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)),
            { } v => new DateTimeOffset(v.ToUniversalTime()),
        };

    private IAmazonRDS CreateRdsClient(Guid sessionId, string region) =>
        clients.CreateRdsClient(GetCredentials(sessionId), region);

    private RoleCredentialSet GetCredentials(Guid sessionId)
    {
        var session = state.Workspace.Sessions.FirstOrDefault(s => s.Id == sessionId)
                      ?? throw new InvalidOperationException("Session not found.");
        return sessionManager.GetCachedCredentials(sessionId)
               ?? throw new InvalidOperationException($"Session {session.DisplayName} is not active; start it first.");
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]{0,62}$")]
    private static partial Regex BranchNamePattern();
}
