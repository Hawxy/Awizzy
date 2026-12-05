using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.SimpleSystemsManagement.Model;
using Awizzy.Core.Abstractions;
using Awizzy.Core.AwsFiles;
using Awizzy.Core.Models;
using Microsoft.Extensions.Logging;

namespace Awizzy.Core.Services.Branching;

/// <summary>The StartSession response fields session-manager-plugin expects.</summary>
public record PluginSessionResponse(string SessionId, string TokenValue, string StreamUrl);

/// <summary>The StartSession request as session-manager-plugin expects it echoed back.</summary>
public record PluginStartSessionRequest(string Target, string DocumentName, Dictionary<string, List<string>> Parameters);

/// <summary>Compact JSON, since the plugin receives it as command-line arguments.</summary>
[JsonSerializable(typeof(PluginSessionResponse))]
[JsonSerializable(typeof(PluginStartSessionRequest))]
internal partial class PluginJsonContext : JsonSerializerContext;

/// <summary>Opens SSM port-forwarding sessions to a remote host through a bastion host, the same
/// way <c>aws ssm start-session --document-name AWS-StartPortForwardingSessionToRemoteHost</c> does.
/// The plugin reads the session's profile from the credentials file Awizzy keeps refreshed.</summary>
public class SsmPortForwardTunnelFactory(
    WorkspaceState state,
    ISessionManager sessionManager,
    IAwsClientFactory clients,
    ISessionManagerPlugin plugin,
    CredentialsFilePathResolver credentialsPath,
    ILogger<SsmPortForwardTunnelFactory> logger) : IPortForwardTunnelFactory
{
    public const string DocumentName = "AWS-StartPortForwardingSessionToRemoteHost";

    /// <summary>Plugins after this version read the StartSession response from an environment
    /// variable, which keeps the session token off the process command line.</summary>
    private static readonly Version LastVersionWithoutEnvResponse = new(1, 2, 497, 0);

    private const string ResponseEnvironmentVariable = "AWS_SSM_START_SESSION_RESPONSE";
    private const string ReadyMarker = "Waiting for connections";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    public async Task<IBranchTunnel> StartAsync(PortForwardOptions options, CancellationToken ct = default)
    {
        var executable = plugin.FindExecutable()
            ?? throw new InvalidOperationException(
                $"The AWS Session Manager plugin is not installed; install it ({SessionManagerPlugin.InstallUrl}) "
                + "or connect Twingate.");
        var session = state.Workspace.Sessions.FirstOrDefault(s => s.Id == options.SessionId)
                      ?? throw new InvalidOperationException("Session not found.");
        var credentials = sessionManager.GetCachedCredentials(options.SessionId)
                          ?? throw new InvalidOperationException($"Session {session.DisplayName} is not active; start it first.");

        var localPort = FindFreeLoopbackPort();
        var parameters = new Dictionary<string, List<string>>
        {
            ["host"] = [options.RemoteHost],
            ["portNumber"] = [options.RemotePort.ToString()],
            ["localPortNumber"] = [localPort.ToString()],
        };

        StartSessionResponse response;
        using (var ssm = clients.CreateSsmClient(credentials, options.Region))
        {
            response = await ssm.StartSessionAsync(new StartSessionRequest
            {
                Target = options.BastionInstanceId,
                DocumentName = DocumentName,
                Parameters = parameters,
            }, ct);
        }

        var tunnel = new SsmPortForwardTunnel(
            localPort, response.SessionId, credentials, options.Region, clients, logger);
        try
        {
            var responseJson = JsonSerializer.Serialize(
                new PluginSessionResponse(response.SessionId, response.TokenValue, response.StreamUrl),
                PluginJsonContext.Default.PluginSessionResponse);
            var requestJson = JsonSerializer.Serialize(
                new PluginStartSessionRequest(options.BastionInstanceId, DocumentName, parameters),
                PluginJsonContext.Default.PluginStartSessionRequest);

            var environment = new Dictionary<string, string>
            {
                ["AWS_SHARED_CREDENTIALS_FILE"] = credentialsPath.GetPath(),
            };
            var responseArgument = responseJson;
            if (await plugin.GetVersionAsync(executable, ct) is { } version && version > LastVersionWithoutEnvResponse)
            {
                environment[ResponseEnvironmentVariable] = responseJson;
                responseArgument = ResponseEnvironmentVariable;
            }

            tunnel.Process = plugin.Start(executable,
            [
                responseArgument,
                options.Region,
                "StartSession",
                session.ProfileName,
                requestJson,
                $"https://ssm.{options.Region}.amazonaws.com",
            ], environment);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(StartTimeout);
            await tunnel.Process.WaitForOutputAsync(ReadyMarker, timeout.Token);
        }
        catch (Exception ex)
        {
            await tunnel.DisposeAsync();
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            throw new InvalidOperationException(
                $"SSM port forwarding through {options.BastionInstanceId} did not start: "
                + (ex is OperationCanceledException ? "timed out waiting for the plugin." : ex.Message), ex);
        }

        logger.LogInformation("SSM session {SessionId} forwards 127.0.0.1:{LocalPort} to {Host}:{Port} via {Relay}.",
            response.SessionId, localPort, options.RemoteHost, options.RemotePort, options.BastionInstanceId);
        return tunnel;
    }

    private static int FindFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}

public sealed class SsmPortForwardTunnel(
    int localPort,
    string sessionId,
    RoleCredentialSet credentials,
    string region,
    IAwsClientFactory clients,
    ILogger logger) : IBranchTunnel
{
    private int _disposed;

    internal IPluginProcess? Process { get; set; }

    public int LocalPort { get; } = localPort;

    public bool HasExited => Process?.HasExited ?? true;

    /// <summary>Stops the plugin and ends the SSM session. Uses the credentials the session was
    /// started with, since the Awizzy session may already have stopped.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        Process?.Dispose();
        try
        {
            using var ssm = clients.CreateSsmClient(credentials, region);
            await ssm.TerminateSessionAsync(new TerminateSessionRequest { SessionId = sessionId });
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Terminating SSM session {SessionId} failed; it ends on its idle timeout.", sessionId);
        }
    }
}
