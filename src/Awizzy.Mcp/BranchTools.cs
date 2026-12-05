using System.ComponentModel;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Awizzy.Mcp;

public record BranchInfo(
    string Name,
    string Cluster,
    string Status,
    string? Endpoint,
    int Port,
    bool IamAuthEnabled,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    bool CreatedByAwizzy,
    bool Mine,
    string Arn);

public record CreateBranchInfo(BranchInfo Branch, bool AlreadyExisted);

public record BranchConnectionInfo(
    string Host,
    int Port,
    string User,
    string SslMode,
    string Route,
    string ConnectionString,
    string? Password,
    DateTimeOffset? PasswordExpiresAt,
    string BranchEndpoint,
    DateTimeOffset? BranchExpiresAt);

/// <summary>Aurora PostgreSQL branch tools. Listing needs only MCP control of the session;
/// creating, deleting, and connecting also need branching enabled for the role in settings.</summary>
[McpServerToolType]
public class BranchTools(
    WorkspaceState state,
    IAuroraBranchService branches,
    IMainThreadDispatcher dispatcher)
{
    [McpServerTool(Name = "list_branches")]
    [Description("Lists Aurora PostgreSQL database branches visible to an active session in a region. "
                 + "Branching is in preview in us-east-2, eu-central-1 and ap-south-1.")]
    public Task<IReadOnlyList<BranchInfo>> ListBranches(
        [Description("Account id or account name.")] string account,
        [Description("Role name.")] string role,
        [Description("AWS region of the cluster, e.g. us-east-2.")] string region,
        [Description("Optional root DB cluster identifier to filter by.")] string? cluster = null,
        CancellationToken ct = default) =>
        dispatcher.InvokeAsync(async () =>
        {
            var session = McpSessionLookup.Resolve(state.Workspace, account, role);
            McpSessionLookup.EnsureControllable(state.Workspace, session);
            var result = await Run(session, "list branches", () => branches.ListBranchesAsync(session.Id, region, cluster, ct));
            return (IReadOnlyList<BranchInfo>)result.Select(b => ToInfo(b)).ToList();
        });

    [McpServerTool(Name = "create_branch")]
    [Description("Creates a copy-on-write branch of an Aurora PostgreSQL cluster for testing changes against "
                 + "real data. The branch is deleted automatically when its TTL ends. It contains a copy of the "
                 + "cluster's data; parent masking policies still apply. Returns while the branch is 'creating'; "
                 + "poll list_branches until it is 'available'. Calling it again with the name of a branch you "
                 + "already have returns that branch with alreadyExisted=true instead of creating another. If you "
                 + "already have other branches of the cluster, it fails and lists them: reuse one, or ask the user "
                 + "whether they want an additional branch.")]
    public Task<CreateBranchInfo> CreateBranch(
        [Description("Account id or account name.")] string account,
        [Description("Role name.")] string role,
        [Description("AWS region of the cluster, e.g. us-east-2.")] string region,
        [Description("Root DB cluster identifier to branch from.")] string cluster,
        [Description("Branch name: 1-63 letters, digits, or hyphens, starting with a letter.")] string name,
        [Description("Hours until the branch is deleted. Defaults to 24 (or the Awizzy maximum, if lower). "
                     + "Omit when sourceBranch is set.")] double? ttlHours = null,
        [Description("Optional existing branch to branch from instead of the cluster. The new branch expires "
                     + "with it.")] string? sourceBranch = null,
        [Description("Optional maximum capacity in ACUs (1-64, default 16).")] double? maxCapacity = null,
        [Description("Create this branch even though you already have others of the cluster. Only set it when "
                     + "the user explicitly asked for an additional branch.")] bool allowAdditional = false,
        CancellationToken ct = default) =>
        dispatcher.InvokeAsync(async () =>
        {
            var session = ResolveForBranching(account, role);
            var options = new BranchCreateOptions(
                region, cluster, name,
                ttlHours is { } hours ? TimeSpan.FromHours(hours) : null,
                sourceBranch, maxCapacity, allowAdditional);
            try
            {
                var result = await branches.CreateBranchAsync(session.Id, options, ct);
                return new CreateBranchInfo(ToInfo(result.Branch), AlreadyExisted: !result.Created);
            }
            catch (ExistingBranchesException ex)
            {
                throw new McpException(
                    $"You already have {ex.Branches.Count} branch(es) of '{ex.Cluster}': "
                    + string.Join(", ", ex.Branches.Select(b => $"{b.Name} ({b.Status}, expires {b.ExpiresAt:u})"))
                    + ". Reuse one with get_branch_connection. Only if the user explicitly wants another branch, "
                    + "call create_branch again with allowAdditional=true.");
            }
            catch (Exception ex) when (ex is not McpException)
            {
                throw new McpException($"Could not create the branch as {session.DisplayName}: {ex.Message}");
            }
        });

    [McpServerTool(Name = "delete_branch")]
    [Description("Permanently deletes a branch and its data. Only branches created by this Awizzy install (mine=true) "
                 + "can be deleted.")]
    public Task<BranchInfo> DeleteBranch(
        [Description("Account id or account name.")] string account,
        [Description("Role name.")] string role,
        [Description("AWS region of the cluster.")] string region,
        [Description("Root DB cluster identifier of the branch.")] string cluster,
        [Description("Branch name or ARN.")] string branch,
        CancellationToken ct) =>
        dispatcher.InvokeAsync(async () =>
        {
            var session = ResolveForBranching(account, role);
            return ToInfo(await Run(session, "delete the branch", () => branches.DeleteBranchAsync(session.Id, region, cluster, branch, ct)));
        });

    [McpServerTool(Name = "get_branch_connection")]
    [Description("Returns Postgres connection details for an available branch. Awizzy connects directly when this "
                 + "machine can reach the VPC (Twingate or VPN); otherwise it forwards a local port through an SSM "
                 + "session on the bastion host set for the VPC and returns 127.0.0.1 and that port. If no bastion is "
                 + "set, the error lists the VPC's SSM-online instances: ask the user which one to use and call again "
                 + "with bastionInstanceId; Awizzy remembers it for the VPC. The SSM session closes after its idle "
                 + "timeout; call again to reopen it. The password is an IAM auth token valid for 15 minutes for new "
                 + "connections; treat it as a credential and do not log or share it.")]
    public Task<BranchConnectionInfo> GetBranchConnection(
        [Description("Account id or account name.")] string account,
        [Description("Role name.")] string role,
        [Description("AWS region of the cluster.")] string region,
        [Description("Root DB cluster identifier of the branch.")] string cluster,
        [Description("Branch name or ARN.")] string branch,
        [Description("Database user that has the rds_iam role.")] string dbUser,
        [Description("Optional SSM-managed instance id (i-...) in the cluster's VPC to use as the bastion host for "
                     + "port forwarding. Only pass one the user chose; it is remembered for the VPC.")]
        string? bastionInstanceId = null,
        CancellationToken ct = default) =>
        dispatcher.InvokeAsync(async () =>
        {
            var session = ResolveForBranching(account, role);
            var connection = await Run(session, "connect to the branch",
                () => branches.ConnectAsync(session.Id, region, cluster, branch, dbUser, bastionInstanceId, ct));
            return new BranchConnectionInfo(
                connection.Route.Host,
                connection.Route.Port,
                connection.User,
                connection.Route.SslMode,
                connection.Route.Kind == BranchRouteKind.Direct ? "direct" : "ssm-port-forward",
                connection.ConnectionString,
                connection.AuthToken,
                connection.AuthTokenExpiresAt,
                connection.Branch.Endpoint ?? string.Empty,
                connection.Branch.ExpiresAt);
        });

    private AwsSession ResolveForBranching(string account, string role)
    {
        var session = McpSessionLookup.Resolve(state.Workspace, account, role);
        McpSessionLookup.EnsureControllable(state.Workspace, session);
        if (!state.Workspace.Settings.BranchingEnabledRoles.Contains(session.RoleKey, StringComparer.OrdinalIgnoreCase))
            throw new McpException(
                $"Branch management is not enabled for {session.DisplayName}; enable it in the Awizzy settings.");
        return session;
    }

    private static async Task<T> Run<T>(AwsSession session, string action, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new McpException($"Could not {action} as {session.DisplayName}: {ex.Message}");
        }
    }

    private BranchInfo ToInfo(AuroraBranch b) => new(
        b.Name, b.ClusterIdentifier, b.Status, b.Endpoint, b.Port, b.IamAuthEnabled,
        b.CreatedAt, b.ExpiresAt, b.CreatedByAwizzy, b.IsOwnedBy(state.Workspace.Settings.InstallationId), b.Arn);
}
