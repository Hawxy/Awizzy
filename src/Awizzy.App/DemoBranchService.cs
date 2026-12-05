using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;
using Amazon.RDS;

namespace Awizzy.App;

/// <summary>In-memory Aurora branches for --demo, following the real service's reuse rules.</summary>
public class DemoBranchService(WorkspaceState state, TimeProvider time) : IAuroraBranchService
{
    private const string Cluster = "orders-db";
    private List<AuroraBranch>? _branches;

    private List<AuroraBranch> Branches => _branches ??=
    [
        Branch("fix-orders-migration", BranchStatus.Available.Value, Owner, TimeSpan.FromHours(20)),
        Branch("load-test", BranchStatus.Creating.Value, Owner, BranchTtl.Default),
        Branch("jt-experiment", BranchStatus.Available.Value, Guid.NewGuid().ToString(), TimeSpan.FromHours(5)),
        Branch("analytics-sandbox", BranchStatus.Available.Value, null, TimeSpan.FromDays(6)),
    ];

    private string Owner => state.Workspace.Settings.InstallationId.ToString();

    public Task<IReadOnlyList<string>> ListClustersAsync(Guid sessionId, string region, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>(["billing-db", Cluster]);

    public async Task<IReadOnlyList<AuroraBranch>> ListBranchesAsync(
        Guid sessionId, string region, string? cluster, CancellationToken ct = default)
    {
        await Task.Delay(300, ct);
        for (var i = 0; i < Branches.Count; i++)
        {
            if (Branches[i].Status == BranchStatus.Creating.Value && Branches[i].CreatedAt < time.GetUtcNow().AddSeconds(-20))
                Branches[i] = Branches[i] with { Status = BranchStatus.Available.Value };
        }

        return Branches.Where(b => cluster is null || b.ClusterIdentifier == cluster).ToList();
    }

    public async Task<BranchCreateResult> CreateBranchAsync(
        Guid sessionId, BranchCreateOptions options, CancellationToken ct = default)
    {
        await Task.Delay(500, ct);
        var existing = Branches.Where(b => b.ClusterIdentifier == options.Cluster).ToList();
        if (BranchReuse.Resolve(existing, options.Cluster, options.Name, state.Workspace.Settings.InstallationId,
                options.AllowAdditional) is { } reused)
        {
            return new BranchCreateResult(reused, Created: false);
        }

        var branch = Branch(options.Name, BranchStatus.Creating.Value, Owner, options.Ttl ?? BranchTtl.Default, options.Cluster);
        Branches.Add(branch);
        return new BranchCreateResult(branch, Created: true);
    }

    public async Task<AuroraBranch> DeleteBranchAsync(
        Guid sessionId, string region, string cluster, string branch, CancellationToken ct = default)
    {
        await Task.Delay(300, ct);
        var existing = Branches.First(b => b.Name == branch && b.ClusterIdentifier == cluster);
        Branches.Remove(existing);
        return existing with { Status = BranchStatus.Deleting.Value };
    }

    public async Task<BranchConnection> ConnectAsync(
        Guid sessionId, string region, string cluster, string branch, string dbUser,
        string? bastionInstanceId = null, CancellationToken ct = default)
    {
        await Task.Delay(600, ct);
        var existing = Branches.First(b => b.Name == branch && b.ClusterIdentifier == cluster);
        return new BranchConnection(
            existing, new BranchRoute("127.0.0.1", 50123, BranchRouteKind.Tunnel), dbUser,
            "demo-token", time.GetUtcNow().AddMinutes(15));
    }

    private AuroraBranch Branch(
        string name, string status, string? owner, TimeSpan ttl, string cluster = Cluster)
    {
        var now = time.GetUtcNow();
        return new AuroraBranch(
            name, $"arn:aws:rds:us-east-2:111111111111:branch:{cluster}/{name}", cluster, status,
            $"{name}.branch-demo.us-east-2.rds.amazonaws.com", 5432, "db-private", IamAuthEnabled: true,
            CreatedAt: now, ExpiresAt: now + ttl, CreatedByAwizzy: owner is not null, Owner: owner);
    }
}
