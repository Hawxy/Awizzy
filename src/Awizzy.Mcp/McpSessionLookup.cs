using Awizzy.Core.Models;
using ModelContextProtocol;

namespace Awizzy.Mcp;

/// <summary>Session resolution and MCP access checks shared by the tool types.</summary>
internal static class McpSessionLookup
{
    public static bool IsControlDisabled(Workspace workspace, AwsSession session) =>
        workspace.Settings.McpExcludedRoles.Contains(session.RoleKey, StringComparer.OrdinalIgnoreCase);

    public static void EnsureControllable(Workspace workspace, AwsSession session)
    {
        if (IsControlDisabled(workspace, session))
            throw new McpException(
                $"{session.DisplayName} is excluded from MCP control in the Awizzy settings.");
    }

    public static AwsSession Resolve(Workspace workspace, string account, string role)
    {
        var matches = workspace.Sessions
            .Where(s =>
                (string.Equals(s.AccountId, account, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(s.AccountName, account, StringComparison.OrdinalIgnoreCase))
                && string.Equals(s.RoleName, role, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new McpException(
                $"No session matches account '{account}' and role '{role}'. Use list_sessions to see what exists."),
            _ => throw new McpException(
                $"Multiple sessions match account '{account}' and role '{role}'; pass the 12-digit account id instead of the name."),
        };
    }
}
