using System.Collections.Concurrent;
using System.Diagnostics;

namespace Awizzy.Core.Services.Branching;

/// <summary>A running session-manager-plugin process.</summary>
public interface IPluginProcess : IDisposable
{
    bool HasExited { get; }

    /// <summary>Completes when an output line contains <paramref name="marker"/>; throws with the
    /// process output if it exits first.</summary>
    Task WaitForOutputAsync(string marker, CancellationToken ct);

    void Kill();
}

/// <summary>Finds and runs the AWS Session Manager plugin, which the AWS CLI also uses to carry
/// SSM sessions. Awizzy starts the session through the SDK and hands it to the plugin.</summary>
public interface ISessionManagerPlugin
{
    string? FindExecutable();

    Task<Version?> GetVersionAsync(string executable, CancellationToken ct);

    IPluginProcess Start(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment);
}

public class SessionManagerPlugin : ISessionManagerPlugin
{
    public const string InstallUrl =
        "https://docs.aws.amazon.com/systems-manager/latest/userguide/session-manager-working-with-install-plugin.html";

    private static readonly string ExecutableName =
        OperatingSystem.IsWindows() ? "session-manager-plugin.exe" : "session-manager-plugin";

    /// <summary>Versions by executable path, so each tunnel start skips the extra process.</summary>
    private readonly ConcurrentDictionary<string, Version> _versions = new(StringComparer.Ordinal);

    public string? FindExecutable()
    {
        var pathDirectories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // The installers' default locations, for apps launched without the user's shell PATH.
        string[] installDirectories = OperatingSystem.IsWindows()
            ?
            [
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Amazon", "SessionManagerPlugin", "bin"),
            ]
            : ["/usr/local/sessionmanagerplugin/bin", "/usr/local/bin", "/opt/homebrew/bin"];

        return pathDirectories.Concat(installDirectories)
            .Select(dir => Path.Combine(dir, ExecutableName))
            .FirstOrDefault(File.Exists);
    }

    public async Task<Version?> GetVersionAsync(string executable, CancellationToken ct)
    {
        if (_versions.TryGetValue(executable, out var cached))
            return cached;

        var startInfo = CreateStartInfo(executable);
        startInfo.ArgumentList.Add("--version");
        var output = await Process.RunAndCaptureTextAsync(startInfo, ct);
        if (output.ExitStatus.ExitCode != 0 || !Version.TryParse(output.StandardOutput.Trim(), out var version))
            return null;
        _versions[executable] = version;
        return version;
    }

    public IPluginProcess Start(
        string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment)
    {
        var startInfo = CreateStartInfo(executable);

        // Held open and never written: the plugin treats end of input as the user leaving the session.
        startInfo.RedirectStandardInput = true;
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        foreach (var (key, value) in environment)
            startInfo.Environment[key] = value;

        // A tunnel must not outlive the app that owns its session. macOS has no equivalent,
        // so there the plugin is only stopped through Dispose.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            startInfo.KillOnParentExit = true;

        return new PluginProcess(Process.Start(startInfo)
                                 ?? throw new InvalidOperationException("session-manager-plugin did not start."));
    }

    private static ProcessStartInfo CreateStartInfo(string executable) => new(executable)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,

        // Keeps the app's own handles (such as the MCP server's listening socket) out of the plugin.
        InheritedHandles = [],
    };

    private sealed class PluginProcess : IPluginProcess
    {
        private const int OutputLinesKept = 20;

        private readonly Process _process;
        private readonly CancellationTokenSource _cts = new();
        private readonly Queue<string> _output = new();
        private readonly Lock _lock = new();
        private readonly List<(string Marker, TaskCompletionSource Seen)> _waiters = [];
        private Exception? _exited;

        public PluginProcess(Process process)
        {
            _process = process;
            _ = ReadOutputAsync();
        }

        public bool HasExited => _process.HasExited;

        public Task WaitForOutputAsync(string marker, CancellationToken ct)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if (_output.Any(line => line.Contains(marker, StringComparison.OrdinalIgnoreCase)))
                    return Task.CompletedTask;
                if (_exited is not null)
                    return Task.FromException(_exited);
                _waiters.Add((marker, seen));
            }

            return seen.Task.WaitAsync(ct);
        }

        /// <summary>Records stdout and stderr lines until both close, then fails any remaining waiters.</summary>
        private async Task ReadOutputAsync()
        {
            string exitDescription;
            try
            {
                await foreach (var line in _process.ReadAllLinesAsync(_cts.Token))
                    OnLine(line.Content);
                var status = await _process.WaitForExitStatusAsync(_cts.Token);
                exitDescription = $"exited with code {status.ExitCode}";
            }
            catch (OperationCanceledException)
            {
                exitDescription = "was stopped";
            }
            catch (Exception ex)
            {
                exitDescription = $"failed ({ex.Message})";
            }

            lock (_lock)
            {
                var output = string.Join(" ", _output).Trim();
                _exited = new InvalidOperationException(
                    output.Length > 0
                        ? $"session-manager-plugin {exitDescription}: {output}"
                        : $"session-manager-plugin {exitDescription}.");
                foreach (var waiter in _waiters)
                    waiter.Seen.TrySetException(_exited);
                _waiters.Clear();
            }
        }

        private void OnLine(string line)
        {
            lock (_lock)
            {
                _output.Enqueue(line);
                if (_output.Count > OutputLinesKept)
                    _output.Dequeue();
                foreach (var waiter in _waiters.Where(w => line.Contains(w.Marker, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    waiter.Seen.TrySetResult();
                    _waiters.Remove(waiter);
                }
            }
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        public void Dispose()
        {
            Kill();
            _cts.Cancel();
            _process.Dispose();
            _cts.Dispose();
        }
    }
}
