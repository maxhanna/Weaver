using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Weaver.Services;

/// <summary>Result of one hermetic agent command.</summary>
public sealed record AgentCommandResult(
    string Command,
    string Output,
    int? ExitCode,
    bool TimedOut,
    bool IsBackground,
    int? ProcessId);

/// <summary>
/// Hermetic command execution for agent automation. Each command runs in its own process
/// with the user's shell profile disabled, an explicit working directory, and captured
/// stdout/stderr — no shared stdin, buffer, cwd, or environment with the interactive
/// terminal. Long-running server commands are backgrounded (and tracked) once their output
/// settles, so they don't block the run.
/// </summary>
public sealed class AgentTerminalSession : IDisposable
{
    private static readonly Regex ServerCommandRegex = new(
        @"\b(npm\s+(start|run\s+dev|run\s+serve)|dotnet\s+run|node\s+[^\n]*server|python\s+-m\s+http\.server|flask\s+run|uvicorn|streamlit\s+run|manage\.py\s+runserver|rails\s+s|rackup|php\s+-S|go\s+run|cargo\s+run|java\s+-jar|ng\s+serve|vite|webpack\s+serve|http-server|json-server)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ServerOutputRegex = new(
        @"listening|server\s+(is\s+)?(running|started)|started\s+server|ready\s+on|http://localhost|http://127\.0\.0\.1",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Func<string, string?, Task> _approve;
    private readonly ConcurrentDictionary<int, Process> _background = new();
    private readonly object _outputLock = new();
    private Process? _lastBackground;

    public AgentTerminalSession(Func<string, string?, Task> approve)
    {
        _approve = approve;
        ShellFile = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/bash";
        ShellName = Path.GetFileNameWithoutExtension(ShellFile).ToLowerInvariant();
    }

    public event Action<string>? OutputReceived;

    public string ShellFile { get; }
    public string ShellName { get; }
    public string LastOutput { get; private set; } = "";
    public string? LastCommand { get; private set; }

    /// <summary>Environment overrides for child commands. A null value removes the variable
    /// (used by tests to keep a host PORT from changing server-under-test behavior).</summary>
    public IDictionary<string, string?> EnvironmentOverrides { get; } = new ConcurrentDictionary<string, string?>();

    public async Task<AgentCommandResult> RunAsync(
        string command,
        string? workingDirectory,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new AgentCommandResult(command, "", null, false, false, null);

        await _approve(command, workingDirectory);

        var psi = BuildStartInfo(command, workingDirectory);
        var output = new StringBuilder();
        var outputSync = new object();
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        void OnData(string? data)
        {
            if (string.IsNullOrEmpty(data)) return;
            lock (outputSync) output.AppendLine(data);
            try { OutputReceived?.Invoke(data); } catch { /* UI tee must not break execution */ }
        }

        process.OutputDataReceived += (_, e) => OnData(e.Data);
        process.ErrorDataReceived += (_, e) => OnData(e.Data);

        LastCommand = command;
        var started = DateTime.UtcNow;
        var lastChange = started;
        var lastLength = 0;
        var serverLike = ServerCommandRegex.IsMatch(command);
        var stableFor = serverLike ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);
        var hardTimeout = timeout ?? TimeSpan.FromMinutes(10);

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    Kill(process);
                    LastOutput = Snapshot(output, outputSync);
                    throw new OperationCanceledException(ct);
                }

                if (process.HasExited)
                    break;

                await Task.Delay(200, ct);

                int length;
                string snapshot;
                lock (outputSync) { length = output.Length; snapshot = output.ToString(); }

                if (length != lastLength)
                {
                    lastLength = length;
                    lastChange = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastChange >= stableFor &&
                         DateTime.UtcNow - started >= TimeSpan.FromSeconds(1))
                {
                    // A long-running process whose output has settled (typically a dev
                    // server) must not block the run. Keep it alive and tracked.
                    if (serverLike || ServerOutputRegex.IsMatch(snapshot))
                    {
                        _background[process.Id] = process;
                        _lastBackground = process;
                        LastOutput = snapshot;
                        return new AgentCommandResult(command, snapshot, null, false, true, process.Id);
                    }
                }

                if (DateTime.UtcNow - started >= hardTimeout)
                {
                    Kill(process);
                    var timedOut = Snapshot(output, outputSync);
                    LastOutput = timedOut;
                    return new AgentCommandResult(command, timedOut, null, true, false, null);
                }
            }

            process.WaitForExit(); // flush async output handlers
            var finalOutput = Snapshot(output, outputSync);
            LastOutput = finalOutput;
            return new AgentCommandResult(command, finalOutput, process.ExitCode, false, false, null);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            LastOutput = Snapshot(output, outputSync);
            throw;
        }
        catch (Exception ex)
        {
            Kill(process);
            var failed = Snapshot(output, outputSync);
            if (failed.Length == 0) failed = ex.Message;
            LastOutput = failed;
            return new AgentCommandResult(command, failed, null, false, false, null);
        }
    }

    public async Task WriteToLastBackgroundAsync(string text)
    {
        var p = _lastBackground;
        if (p == null || p.HasExited || p.StartInfo.RedirectStandardInput != true) return;
        try
        {
            await p.StandardInput.WriteLineAsync(text);
            await p.StandardInput.FlushAsync();
        }
        catch { }
    }

    private ProcessStartInfo BuildStartInfo(string command, string? workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ShellFile,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = Path.GetFullPath(workingDirectory);

        if (ShellName is "powershell" or "pwsh")
        {
            // -EncodedCommand avoids all quoting/escaping ambiguity between the host and
            // PowerShell 5.1/7. The command itself is UTF-16LE base64.
            var script = command;
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                script = $"Set-Location -LiteralPath '{workingDirectory.Replace("'", "''")}'; {command}";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encoded);
        }
        else
        {
            var script = command;
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                script = $"cd '{workingDirectory.Replace("'", "'\\''")}' && {command}";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(script);
        }

        foreach (var kv in EnvironmentOverrides)
        {
            if (kv.Value == null) psi.Environment.Remove(kv.Key);
            else psi.Environment[kv.Key] = kv.Value;
        }
        return psi;
    }

    private static string Snapshot(StringBuilder output, object sync)
    {
        lock (sync) return output.ToString();
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        foreach (var p in _background.Values)
            Kill(p);
        _background.Clear();
    }
}