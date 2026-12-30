using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Weaver.Services;

/// <summary>
/// Owns the two terminal execution surfaces:
///   • <see cref="Interactive"/> — the user's persistent shell (profile enabled),
///   • <see cref="Agent"/> — hermetic per-command processes for automation.
///
/// They deliberately share no process, stdin, buffer, cwd, or environment. The only shared
/// state is the UI transcript (so the terminal panel can show agent activity) and the
/// command-approval policy.
/// </summary>
public class TerminalService : IDisposable
{
    private readonly ConfigFileService _configFile;
    private readonly ConcurrentDictionary<string, PendingTerminalApproval> _pendingApprovals = new();
    private readonly TerminalSession _interactive = new();
    private readonly AgentTerminalSession _agent;
    private readonly object _transcriptLock = new();
    private readonly StringBuilder _transcript = new();
    private readonly object _agentTranscriptLock = new();
    private readonly StringBuilder _agentTranscript = new();

    public TerminalService(ConfigFileService configFile)
    {
        _configFile = configFile;
        _agent = new AgentTerminalSession(RequireApprovalAsync);
        _interactive.OutputReceived += AppendTranscript;
        _agent.OutputReceived += AppendTranscript;
        _agent.OutputReceived += AppendAgentTranscript;
    }

    /// <summary>The user's persistent shell. Agent code must not use this.</summary>
    public TerminalSession Interactive => _interactive;

    /// <summary>Hermetic per-command execution for agent automation.</summary>
    public AgentTerminalSession Agent => _agent;

    /// <summary>Environment overrides applied to agent child processes (null removes).</summary>
    public IDictionary<string, string?> AgentEnvironment => _agent.EnvironmentOverrides;

    public string AgentShellName => _agent.ShellName;
    public string AgentLastOutput => _agent.LastOutput;

    /// <summary>All agent command output from this session (bounded), for repair/diagnostics.</summary>
    public string AgentTranscript
    {
        get { lock (_agentTranscriptLock) return _agentTranscript.ToString(); }
    }

    // ── Interactive-terminal compatibility surface (TerminalController + tests) ──

    public bool IsRunning => _interactive.IsRunning;

    /// <summary>The active interactive shell's base name ("powershell", "pwsh", "bash", …).</summary>
    public string ShellName => _interactive.ShellName;

    public void Start(string? shell = null, string args = "/K", bool loadProfile = false) =>
        _interactive.Start(shell, args, loadProfile);

    /// <summary>Start the interactive shell for automation-style use (no profile).</summary>
    public void StartForAutomation() => _interactive.Start(loadProfile: false);

    /// <summary>Start the interactive terminal WITH the user's profile.</summary>
    public void StartInteractive() => _interactive.Start(loadProfile: true);

    public async Task SendCommandAsync(string command, string? workingDirectory = null)
    {
        if (!_interactive.IsRunning) _interactive.Start(loadProfile: false);
        await RequireApprovalAsync(command, workingDirectory);
        await _interactive.WriteCommandLineAsync(command, workingDirectory);
    }

    /// <summary>Write text directly to the interactive shell's stdin (no approval).</summary>
    public Task WriteStdinAsync(string text) => _interactive.WriteStdinAsync(text);

    public string ReadAll() => _interactive.ReadAll();
    public string ReadLastLines(int lines = 200) => _interactive.ReadLastLines(lines);

    // ── Agent command surface ──

    /// <summary>Run one agent command in a hermetic child process. The command line is
    /// teed to the UI transcript; output streams to the transcript as it arrives.</summary>
    public async Task<AgentCommandResult> RunAgentCommandAsync(
        string command,
        string? workingDirectory,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        AppendTranscript($"> {command}");
        return await _agent.RunAsync(command, workingDirectory, ct, timeout);
    }

    public Task WriteToAgentBackgroundAsync(string text) => _agent.WriteToLastBackgroundAsync(text);

    // ── UI transcript (interactive + agent output, chronological) ──

    public string ReadTranscriptLastLines(int lines = 200)
    {
        lock (_transcriptLock)
        {
            var text = _transcript.ToString();
            var split = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var take = Math.Min(lines, split.Length);
            return string.Join(Environment.NewLine, split.Skip(Math.Max(0, split.Length - take)));
        }
    }

    private void AppendTranscript(string data)
    {
        if (string.IsNullOrEmpty(data)) return;
        lock (_transcriptLock)
        {
            _transcript.AppendLine(data);
            if (_transcript.Length > 200000) _transcript.Remove(0, _transcript.Length - 100000);
        }
    }

    private void AppendAgentTranscript(string data)
    {
        if (string.IsNullOrEmpty(data)) return;
        lock (_agentTranscriptLock)
        {
            _agentTranscript.AppendLine(data);
            if (_agentTranscript.Length > 200000) _agentTranscript.Remove(0, _agentTranscript.Length - 100000);
        }
    }

    // ── Approval policy (shared by interactive and agent commands) ──

    public IReadOnlyList<PendingTerminalApprovalDto> GetPendingApprovals()
    {
        return _pendingApprovals.Values
            .OrderBy(p => p.CreatedUtc)
            .Select(p => new PendingTerminalApprovalDto
            {
                Id = p.Id,
                Command = p.Command,
                RootCommand = p.RootCommand,
                WorkingDirectory = p.WorkingDirectory,
                CreatedUtc = p.CreatedUtc
            })
            .ToList();
    }

    public async Task<bool> ApproveCommandAsync(string id, string scope = "once")
    {
        if (!_pendingApprovals.TryRemove(id, out var pending)) return false;

        if (scope.Equals("root", StringComparison.OrdinalIgnoreCase))
        {
            var cfg = await _configFile.LoadConfigAsync();
            cfg.terminalApprovalMode = "approveRoot";
            cfg.approvedTerminalRoots ??= new List<string>();
            if (!cfg.approvedTerminalRoots.Contains(pending.RootCommand, StringComparer.OrdinalIgnoreCase))
            {
                cfg.approvedTerminalRoots.Add(pending.RootCommand);
                cfg.approvedTerminalRoots.Sort(StringComparer.OrdinalIgnoreCase);
            }
            await _configFile.WriteConfigAsync(cfg);
        }
        else if (scope.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var cfg = await _configFile.LoadConfigAsync();
            cfg.terminalApprovalMode = "approveAll";
            await _configFile.WriteConfigAsync(cfg);
        }

        pending.Decision.TrySetResult(true);
        return true;
    }

    public bool RejectCommand(string id)
    {
        if (!_pendingApprovals.TryRemove(id, out var pending)) return false;
        pending.Decision.TrySetResult(false);
        return true;
    }

    private async Task RequireApprovalAsync(string command, string? workingDirectory)
    {
        var cfg = await _configFile.LoadConfigAsync();
        var mode = string.IsNullOrWhiteSpace(cfg.terminalApprovalMode)
            ? "approveAll"
            : cfg.terminalApprovalMode;
        var root = ExtractCommandRoot(command);

        if (cfg.disallowedTerminalRoots.Contains(root, StringComparer.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"Execution of terminal commands with root '{root}' is disallowed by configuration.");
        }
        await _configFile.WriteConfigAsync(cfg);

        if (mode.Equals("approveAll", StringComparison.OrdinalIgnoreCase))
            return;

        if (mode.Equals("approveRoot", StringComparison.OrdinalIgnoreCase))
        {
            cfg.approvedTerminalRoots ??= new List<string>();
            if (cfg.approvedTerminalRoots.Contains(root, StringComparer.OrdinalIgnoreCase))
                return;
        }

        var pending = new PendingTerminalApproval
        {
            Id = Guid.NewGuid().ToString("N"),
            Command = command,
            RootCommand = root,
            WorkingDirectory = workingDirectory,
            CreatedUtc = DateTime.UtcNow
        };
        _pendingApprovals[pending.Id] = pending;
        _interactive.AppendLine($"[Weaver approval required] {command}");

        var approved = await pending.Decision.Task;
        if (!approved)
            throw new UnauthorizedAccessException($"Terminal command rejected: {command}");
    }

    public static string ExtractCommandRoot(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        var trimmed = command.Trim();
        trimmed = Regex.Replace(trimmed, @"^(?:cmd(?:\.exe)?\s+/c|powershell(?:\.exe)?\s+-command)\s+", "",
            RegexOptions.IgnoreCase).Trim();
        var match = Regex.Match(trimmed, @"^[""']?([A-Za-z0-9_.:\-\\/]+)");
        if (!match.Success) return trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var root = match.Groups[1].Value.Trim('"', '\'');
        return Path.GetFileNameWithoutExtension(root).ToLowerInvariant();
    }

    public void Dispose()
    {
        _interactive.Dispose();
        _agent.Dispose();
    }

    private class PendingTerminalApproval
    {
        public string Id { get; init; } = "";
        public string Command { get; init; } = "";
        public string RootCommand { get; init; } = "";
        public string? WorkingDirectory { get; init; }
        public DateTime CreatedUtc { get; init; }
        public TaskCompletionSource<bool> Decision { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public class PendingTerminalApprovalDto
{
    public string Id { get; set; } = "";
    public string Command { get; set; } = "";
    public string RootCommand { get; set; } = "";
    public string? WorkingDirectory { get; set; }
    public DateTime CreatedUtc { get; set; }
}