using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;

namespace Awizzy.App;

/// <summary>In-memory Aurora branches for --demo, following the real service's reuse rules.</summary>
public class DemoBranchService(WorkspaceState state, TimeProvider time) : IAuroraBranchService
{
    private const string Cluster = "orders-db";
    private List<AuroraBranch>? _branches;

    private List<AuroraBranch> Branches => _branches ??=
    [
        Branch("fix-orders-migration", "available", Owner, TimeSpan.FromHours(20)),
        Branch("load-test", "creating", Owner, TimeSpan.FromHours(24)),
        Branch("jt-experiment", "available", Guid.NewGuid().ToString(), TimeSpan.FromHours(5)),
        Branch("analytics-sandbox", "available", null, TimeSpan.FromDays(6), createdByAwizzy: false),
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
            if (Branches[i].Status == "creating" && Branches[i].CreatedAt < time.GetUtcNow().AddSeconds(-20))
                Branches[i] = Branches[i] with { Status = "available" };
        }

        return Branches.Where(b => cluster is null || b.ClusterIdentifier == cluster).ToList();
    }

    public async Task<BranchCreateResult> CreateBranchAsync(
        Guid sessionId, BranchCreateOptions options, CancellationToken ct = default)
    {
        await Task.Delay(500, ct);
        var installationId = state.Workspace.Settings.InstallationId;
        var existing = Branches.Where(b => b.ClusterIdentifier == options.Cluster).ToList();
        var sameName = existing.FirstOrDefault(b => string.Equals(b.Name, options.Name, StringComparison.OrdinalIgnoreCase));
        if (sameName is not null)
        {
            return sameName.IsOwnedBy(installationId)
                ? new BranchCreateResult(sameName, Created: false)
                : throw new InvalidOperationException($"A branch named '{sameName.Name}' belongs to someone else; choose another name.");
        }

        var mine = existing.Where(b => b.IsOwnedBy(installationId) && !b.IsGone).ToList();
        if (!options.AllowAdditional && mine.Count > 0)
            throw new ExistingBranchesException(options.Cluster, mine);

        var branch = Branch(options.Name, "creating", Owner, options.Ttl ?? TimeSpan.FromHours(24), options.Cluster);
        Branches.Add(branch);
        return new BranchCreateResult(branch, Created: true);
    }

    public async Task<AuroraBranch> DeleteBranchAsync(
        Guid sessionId, string region, string cluster, string branch, CancellationToken ct = default)
    {
        await Task.Delay(300, ct);
        var existing = Branches.First(b => b.Name == branch && b.ClusterIdentifier == cluster);
        Branches.Remove(existing);
        return existing with { Status = "deleting" };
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
        string name, string status, string? owner, TimeSpan ttl, string cluster = Cluster, bool createdByAwizzy = true)
    {
        var now = time.GetUtcNow();
        return new AuroraBranch(
            name, $"arn:aws:rds:us-east-2:111111111111:branch:{cluster}/{name}", cluster,
            $"arn:aws:rds:us-east-2:111111111111:cluster:{cluster}", status,
            $"{name}.branch-demo.us-east-2.rds.amazonaws.com", 5432, "db-private", IamAuthEnabled: true,
            CreatedAt: now, ExpiresAt: now + ttl, CreatedByAwizzy: createdByAwizzy || owner is not null, Owner: owner);
    }
}
