using System.Text.Json;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Awizzy.Core.Abstractions;
using Awizzy.Core.AwsFiles;
using Awizzy.Core.Models;
using Awizzy.Core.Services.Branching;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Awizzy.Core.Tests.Branching.BranchTestData;

namespace Awizzy.Core.Tests.Branching;

public class SsmPortForwardTunnelFactoryTests
{
    private const string Executable = "C:/plugin/session-manager-plugin.exe";
    private const string RelayId = "i-0123456789abcdef0";

    // Shadows Amazon.SimpleSystemsManagement.Model.Credentials.
    private static readonly RoleCredentialSet Credentials = BranchTestData.Credentials;

    private readonly Workspace _workspace;
    private readonly AwsSession _session;
    private readonly ISessionManager _sessionManager = Substitute.For<ISessionManager>();
    private readonly IAmazonSimpleSystemsManagement _ssm = Substitute.For<IAmazonSimpleSystemsManagement>();
    private readonly ISessionManagerPlugin _plugin = Substitute.For<ISessionManagerPlugin>();
    private readonly IPluginProcess _process = Substitute.For<IPluginProcess>();
    private readonly SsmPortForwardTunnelFactory _factory;
    private readonly PortForwardOptions _options;

    private IReadOnlyList<string> _arguments = [];
    private IReadOnlyDictionary<string, string> _environment = new Dictionary<string, string>();

    public SsmPortForwardTunnelFactoryTests()
    {
        (_workspace, var state, _session) = CreateWorkspace();
        _workspace.Settings.CredentialsFilePath = "C:/creds/credentials";
        _sessionManager.GetCachedCredentials(_session.Id).Returns(Credentials);
        var clients = Substitute.For<IAwsClientFactory>();
        clients.CreateSsmClient(Credentials, Region).Returns(_ssm);

        _ssm.StartSessionAsync(Arg.Any<StartSessionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartSessionResponse { SessionId = "sess-1", TokenValue = "tok", StreamUrl = "wss://stream" });
        _plugin.FindExecutable().Returns(Executable);
        _plugin.GetVersionAsync(Executable, Arg.Any<CancellationToken>()).Returns(new Version(1, 2, 764, 0));
        _plugin.Start(Executable, Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(call =>
            {
                _arguments = call.ArgAt<IReadOnlyList<string>>(1);
                _environment = call.ArgAt<IReadOnlyDictionary<string, string>>(2);
                return _process;
            });
        _process.WaitForOutputAsync("Waiting for connections", Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        _factory = new SsmPortForwardTunnelFactory(
            state, _sessionManager, clients, _plugin, new CredentialsFilePathResolver(state),
            NullLogger<SsmPortForwardTunnelFactory>.Instance);
        _options = new PortForwardOptions(_session.Id, Region, RelayId, "feature-x.branch.example", 5432);
    }

    [Test]
    public async Task StartAsync_StartsRemoteHostSessionAndHandsItToPlugin()
    {
        await using var tunnel = await _factory.StartAsync(_options);

        await _ssm.Received(1).StartSessionAsync(
            Arg.Is<StartSessionRequest>(r =>
                r.Target == RelayId
                && r.DocumentName == "AWS-StartPortForwardingSessionToRemoteHost"
                && r.Parameters["host"].Single() == "feature-x.branch.example"
                && r.Parameters["portNumber"].Single() == "5432"
                && r.Parameters["localPortNumber"].Single() == tunnel.LocalPort.ToString()),
            Arg.Any<CancellationToken>());

        // Same argument order as the AWS CLI: response, region, operation, profile, request, endpoint.
        await Assert.That(_arguments).Count().IsEqualTo(6);
        await Assert.That(_arguments[0]).IsEqualTo("AWS_SSM_START_SESSION_RESPONSE");
        await Assert.That(_arguments[1]).IsEqualTo(Region);
        await Assert.That(_arguments[2]).IsEqualTo("StartSession");
        await Assert.That(_arguments[3]).IsEqualTo(_session.ProfileName);
        await Assert.That(_arguments[5]).IsEqualTo("https://ssm.us-east-2.amazonaws.com");

        using var request = JsonDocument.Parse(_arguments[4]);
        await Assert.That(request.RootElement.GetProperty("Target").GetString()).IsEqualTo(RelayId);
        await Assert.That(request.RootElement.GetProperty("Parameters").GetProperty("portNumber")[0].GetString())
            .IsEqualTo("5432");

        using var response = JsonDocument.Parse(_environment["AWS_SSM_START_SESSION_RESPONSE"]);
        await Assert.That(response.RootElement.GetProperty("SessionId").GetString()).IsEqualTo("sess-1");
        await Assert.That(response.RootElement.GetProperty("TokenValue").GetString()).IsEqualTo("tok");
        await Assert.That(response.RootElement.GetProperty("StreamUrl").GetString()).IsEqualTo("wss://stream");
        await Assert.That(_environment["AWS_SHARED_CREDENTIALS_FILE"]).IsEqualTo("C:/creds/credentials");
    }

    [Test]
    public async Task StartAsync_OldPlugin_PassesResponseAsArgument()
    {
        _plugin.GetVersionAsync(Executable, Arg.Any<CancellationToken>()).Returns(new Version(1, 2, 497, 0));

        await using var tunnel = await _factory.StartAsync(_options);

        await Assert.That(_arguments[0]).Contains("\"SessionId\":\"sess-1\"");
        await Assert.That(_environment.ContainsKey("AWS_SSM_START_SESSION_RESPONSE")).IsFalse();
    }

    [Test]
    public async Task StartAsync_PluginMissing_ExplainsInstall()
    {
        _plugin.FindExecutable().Returns((string?)null);

        await Assert.That(async () => await _factory.StartAsync(_options))
            .Throws<InvalidOperationException>().WithMessageContaining("Session Manager plugin is not installed");
        await _ssm.DidNotReceive().StartSessionAsync(Arg.Any<StartSessionRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartAsync_PluginExitsEarly_TerminatesSessionAndReportsOutput()
    {
        _process.WaitForOutputAsync("Waiting for connections", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("session-manager-plugin exited: TargetNotConnected"));

        await Assert.That(async () => await _factory.StartAsync(_options))
            .Throws<InvalidOperationException>().WithMessageContaining("TargetNotConnected");
        _process.Received(1).Dispose();
        await _ssm.Received(1).TerminateSessionAsync(
            Arg.Is<TerminateSessionRequest>(r => r.SessionId == "sess-1"), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DisposeAsync_StopsPluginAndTerminatesSession()
    {
        var tunnel = await _factory.StartAsync(_options);

        await tunnel.DisposeAsync();
        await tunnel.DisposeAsync();

        _process.Received(1).Dispose();
        await _ssm.Received(1).TerminateSessionAsync(
            Arg.Is<TerminateSessionRequest>(r => r.SessionId == "sess-1"), Arg.Any<CancellationToken>());
    }
}
