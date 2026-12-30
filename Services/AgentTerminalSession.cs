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
///
/// Handles are tagged with the run/card that created them so the owner can clean them up:
/// cancel/failure kills the run's processes, a new run for the same card supersedes the
/// previous run's background processes, and successful server starts stay alive until
/// explicitly stopped.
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
    private readonly ConcurrentDictionary<string, AgentCommandHandle> _handles = new();
    private readonly ConcurrentDictionary<string, AgentCommandHandle> _background = new();
    private AgentCommandHandle? _lastBackground;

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

    /// <summary>How long a server-like command's output must settle before backgrounding.</summary>
    public TimeSpan ServerBackgroundStableFor { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a non-server command's output must settle before backgrounding.</summary>
    public TimeSpan BackgroundStableFor { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Environment overrides for child commands. A null value removes the variable
    /// (used by tests to keep a host PORT from changing server-under-test behavior).</summary>
    public IDictionary<string, string?> EnvironmentOverrides { get; } = new ConcurrentDictionary<string, string?>();

    /// <summary>Currently running background processes (typically dev servers).</summary>
    public IReadOnlyList<AgentCommandHandle> BackgroundHandles =>
        _background.Values.Where(h => h.IsRunning).ToList();

    /// <summary>
    /// Start a command and return its live handle immediately. The caller decides whether to
    /// wait for completion, background it, or drive its stdin.
    /// </summary>
    public async Task<AgentCommandHandle> StartAsync(
        string command,
        string? workingDirectory,
        CancellationToken ct,
        string? runKey = null,
        string? cardId = null)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("command required", nameof(command));

        await _approve(command, workingDirectory);

        var psi = BuildStartInfo(command, workingDirectory);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var handle = new AgentCommandHandle(
            process, command, runKey ?? "", cardId,
            data => { try { OutputReceived?.Invoke(data); } catch { /* UI tee must not break execution */ } },
            OnHandleExited);

        _handles[handle.Id] = handle;
        LastCommand = command;
        try
        {
            handle.Start();
            return handle;
        }
        catch
        {
            _handles.TryRemove(handle.Id, out _);
            handle.Kill();
            throw;
        }
    }

    /// <summary>Run a command to completion (or background a settled server).</summary>
    public async Task<AgentCommandResult> RunAsync(
        string command,
        string? workingDirectory,
        CancellationToken ct,
        TimeSpan? timeout = null,
        string? runKey = null,
        string? cardId = null)
    {
        AgentCommandHandle handle;
        try
        {
            handle = await StartAsync(command, workingDirectory, ct, runKey, cardId);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AgentCommandResult(command, ex.Message, null, false, false, null);
        }

        var started = DateTime.UtcNow;
        var lastChange = started;
        var lastLength = 0;
        var serverLike = ServerCommandRegex.IsMatch(command);
        var stableFor = serverLike ? ServerBackgroundStableFor : BackgroundStableFor;
        var hardTimeout = timeout ?? TimeSpan.FromMinutes(10);

        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    handle.Kill();
                    LastOutput = handle.Output;
                    throw new OperationCanceledException(ct);
                }

                if (!handle.IsRunning)
                {
                    var done = await handle.Completion;
                    LastOutput = done.Output;
                    return done;
                }

                await Task.Delay(200, ct);

                var snapshot = handle.Output;
                if (snapshot.Length != lastLength)
                {
                    lastLength = snapshot.Length;
                    lastChange = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastChange >= stableFor &&
                         DateTime.UtcNow - started >= TimeSpan.FromSeconds(1))
                {
                    // A long-running process whose output has settled (typically a dev
                    // server) must not block the run. Keep it alive and tracked.
                    if (serverLike || ServerOutputRegex.IsMatch(snapshot))
                    {
                        handle.IsBackground = true;
                        _background[handle.Id] = handle;
                        _lastBackground = handle;
                        LastOutput = snapshot;
                        return new AgentCommandResult(command, snapshot, null, false, true, handle.Pid);
                    }
                }

                if (DateTime.UtcNow - started >= hardTimeout)
                {
                    handle.MarkTimedOut();
                    handle.Kill();
                    var done = await handle.Completion;
                    LastOutput = done.Output;
                    return done;
                }
            }
        }
        catch (OperationCanceledException)
        {
            handle.Kill();
            LastOutput = handle.Output;
            throw;
        }
        catch
        {
            handle.Kill();
            LastOutput = handle.Output;
            return new AgentCommandResult(command, LastOutput, null, false, false, null);
        }
    }

    public async Task WriteToLastBackgroundAsync(string text)
    {
        var handle = _lastBackground;
        if (handle != null) await handle.WriteAsync(text);
    }

    /// <summary>Kill background processes owned by a run (cancel/failure cleanup).</summary>
    public void KillBackgroundForRun(string runKey)
    {
        foreach (var h in _background.Values.Where(h => h.RunKey == runKey).ToList())
            h.Kill();
    }

    /// <summary>Kill background processes owned by a card (supersede/stop cleanup).</summary>
    public void KillBackgroundForCard(string cardId)
    {
        foreach (var h in _background.Values.Where(h => h.CardId == cardId).ToList())
            h.Kill();
    }

    public void KillAllBackground()
    {
        foreach (var h in _background.Values.ToList())
            h.Kill();
    }

    private void OnHandleExited(AgentCommandHandle handle)
    {
        _handles.TryRemove(handle.Id, out _);
        _background.TryRemove(handle.Id, out _);
        if (ReferenceEquals(_lastBackground, handle)) _lastBackground = null;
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

    public void Dispose()
    {
        foreach (var h in _handles.Values.ToList())
            h.Kill();
        _handles.Clear();
        _background.Clear();
    }
}