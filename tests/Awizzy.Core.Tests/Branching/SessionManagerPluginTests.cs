using Awizzy.Core.Services.Branching;

namespace Awizzy.Core.Tests.Branching;

/// <summary>Drives the real process wrapper with a shell standing in for the plugin.</summary>
public class SessionManagerPluginTests
{
    private readonly SessionManagerPlugin _plugin = new();

    private IPluginProcess StartShell(string windowsCommand, string unixCommand) =>
        OperatingSystem.IsWindows()
            ? _plugin.Start("cmd.exe", ["/c", windowsCommand], new Dictionary<string, string>())
            : _plugin.Start("/bin/sh", ["-c", unixCommand], new Dictionary<string, string>());

    [Test]
    public async Task WaitForOutputAsync_CompletesOnMarkerAndKillStopsProcess()
    {
        using var process = StartShell(
            "echo Port 5432 opened & echo Waiting for connections... & ping -n 30 127.0.0.1 >nul",
            "echo 'Port 5432 opened'; echo 'Waiting for connections...'; sleep 30");

        await process.WaitForOutputAsync("Waiting for connections", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.That(process.HasExited).IsFalse();

        process.Kill();
        await WaitUntilAsync(() => process.HasExited);
        await Assert.That(process.HasExited).IsTrue();
    }

    [Test]
    public async Task WaitForOutputAsync_ProcessExitsFirst_ThrowsWithOutput()
    {
        using var process = StartShell("echo TargetNotConnected 1>&2", "echo TargetNotConnected >&2");

        await Assert.That(async () => await process.WaitForOutputAsync("Waiting for connections", CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(15)))
            .Throws<InvalidOperationException>().WithMessageContaining("TargetNotConnected");
    }

    [Test]
    public async Task WaitForOutputAsync_PassesEnvironmentToProcess()
    {
        var environment = new Dictionary<string, string> { ["AWIZZY_TEST_VALUE"] = "from-env" };
        using var process = OperatingSystem.IsWindows()
            ? _plugin.Start("cmd.exe", ["/c", "echo %AWIZZY_TEST_VALUE%"], environment)
            : _plugin.Start("/bin/sh", ["-c", "echo \"$AWIZZY_TEST_VALUE\""], environment);

        await process.WaitForOutputAsync("from-env", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
    }
}
