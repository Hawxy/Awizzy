using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;

namespace Awizzy.Core.Services;

public static class ActiveSessions
{
    /// <summary>Returns a running session and its cached credentials, or throws naming the session.</summary>
    public static (AwsSession Session, RoleCredentialSet Credentials) RequireActive(
        this WorkspaceState state, ISessionManager sessionManager, Guid sessionId)
    {
        var session = state.Workspace.Sessions.FirstOrDefault(s => s.Id == sessionId)
                      ?? throw new InvalidOperationException("Session not found.");
        var credentials = sessionManager.GetCachedCredentials(sessionId)
                          ?? throw new InvalidOperationException($"Session {session.DisplayName} is not active; start it first.");
        return (session, credentials);
    }
}
