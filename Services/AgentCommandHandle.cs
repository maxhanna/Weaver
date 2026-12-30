using System.Diagnostics;
using System.Text;

namespace Weaver.Services;

/// <summary>
/// A running (or finished) agent command process. Unlike a one-shot result, a handle keeps
/// stdin open and exposes live output, so interactive commands (build prompts, REPLs) can
/// be driven after they start. Handles are owned by the run/card that created them.
/// </summary>
public sealed class AgentCommandHandle : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _output = new();
    private readonly object _sync = new();
    private readonly Action<string>? _onOutput;
    private readonly Action<AgentCommandHandle>? _onExited;
    private readonly TaskCompletionSource<AgentCommandResult> _completion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _exitHandled;
    private bool _timedOut;
    private bool _killed;

    internal AgentCommandHandle(
        Process process,
        string command,
        string runKey,
        string? cardId,
        Action<string>? onOutput,
        Action<AgentCommandHandle>? onExited)
    {
        _process = process;
        Command = command;
        RunKey = runKey;
        CardId = cardId;
        StartedUtc = DateTime.UtcNow;
        _onOutput = onOutput;
        _onExited = onExited;
        _process.OutputDataReceived += OnData;
        _process.ErrorDataReceived += OnData;
        _process.Exited += OnExited;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Command { get; }
    public string RunKey { get; }
    public string? CardId { get; }
    public DateTime StartedUtc { get; }
    public bool IsBackground { get; internal set; }
    public bool TimedOut => _timedOut;

    public int Pid
    {
        get { try { return _process.Id; } catch { return -1; } }
    }

    public bool IsRunning
    {
        get { try { return !_process.HasExited; } catch { return false; } }
    }

    public string Output
    {
        get { lock (_sync) return _output.ToString(); }
    }

    public Task<AgentCommandResult> Completion => _completion.Task;

    internal void Start()
    {
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public async Task WriteAsync(string text)
    {
        if (!IsRunning || _killed) return;
        try
        {
            await _process.StandardInput.WriteLineAsync(text);
            await _process.StandardInput.FlushAsync();
        }
        catch { /* process exited between the check and the write */ }
    }

    /// <summary>
    /// Wait until the process exits or its output has been stable for <paramref name="stableFor"/>.
    /// Used by interactive flows (build checks) that need a settled snapshot before deciding
    /// the next action while keeping the process alive for stdin.
    /// </summary>
    public async Task<string> WaitForOutputAsync(
        TimeSpan stableFor, CancellationToken ct, TimeSpan? timeout = null)
    {
        var lastLen = -1;
        var stableMs = 0;
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(10));
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var output = Output;
            if (!IsRunning) return output;
            if (output.Length == lastLen)
            {
                stableMs += 250;
                if (stableMs >= stableFor.TotalMilliseconds) return output;
            }
            else
            {
                stableMs = 0;
                lastLen = output.Length;
            }
            await Task.Delay(250, ct);
        }
        return Output;
    }

    internal void MarkTimedOut() => _timedOut = true;

    public void Kill()
    {
        if (_killed) return;
        _killed = true;
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }
        Complete();
    }

    private void OnData(object? sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Data)) return;
        lock (_sync) _output.AppendLine(e.Data);
        try { _onOutput?.Invoke(e.Data); } catch { /* UI tee must not break execution */ }
    }

    private void OnExited(object? sender, EventArgs e)
    {
        try { _process.WaitForExit(); } catch { } // flush async output handlers
        Complete();
    }

    private void Complete()
    {
        if (_exitHandled) return;
        _exitHandled = true;
        int? exitCode = null;
        try { exitCode = _process.ExitCode; } catch { }
        _completion.TrySetResult(new AgentCommandResult(
            Command, Output, exitCode, _timedOut, IsBackground, Pid));
        try { _onExited?.Invoke(this); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Kill();
        try { await _completion.Task; } catch { }
        try { _process.Dispose(); } catch { }
    }
}