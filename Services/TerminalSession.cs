using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Weaver.Services;

/// <summary>
/// One persistent shell process and its output buffer. This is the interactive terminal's
/// execution primitive; agent automation uses <see cref="AgentTerminalSession"/> instead so
/// it never shares a process, stdin, or buffer with the user's shell.
/// </summary>
public sealed class TerminalSession : IDisposable
{
    private readonly object _lock = new();
    private readonly StringBuilder _buffer = new();
    private Process? _process;
    private string _shellName = "";

    public event Action<string>? OutputReceived;

    public bool IsRunning => _process != null && !_process.HasExited;
    public string ShellName => _shellName;

    public void Start(string? shell = null, string args = "/K", bool loadProfile = false)
    {
        if (IsRunning) return;
        shell ??= OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/bash";
        if (OperatingSystem.IsWindows() && args == "/K") args = "-NoExit";
        // "/K" is a cmd.exe flag ("keep the window open"). Non-Windows shells need
        // nothing: bash/pwsh on Unix read stdin interactively with no arguments, and
        // passing "/K" to /bin/bash makes it exit immediately with
        // "/bin/bash: /K: No such file or directory" — killing every later command.
        if (!OperatingSystem.IsWindows() && args == "/K") args = "";
        _shellName = Path.GetFileNameWithoutExtension(shell).ToLowerInvariant();
        // Automation shells must be hermetic: a user's PowerShell profile can print
        // errors (or change aliases/encoding) that the failure detector then attributes
        // to the command. The interactive terminal opts into the profile.
        if (!loadProfile && _shellName is "powershell" or "pwsh")
            args = string.IsNullOrWhiteSpace(args) ? "-NoProfile" : $"{args} -NoProfile";

        var psi = new ProcessStartInfo
        {
            FileName = shell,
            Arguments = args,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Append(e.Data);
        _process.ErrorDataReceived += (_, e) => Append(e.Data);
        _process.Exited += (_, _) => Append($"[Terminal exited with code {_process.ExitCode}]");
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public async Task WriteCommandLineAsync(string command, string? workingDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var dir = Path.GetFullPath(workingDirectory);
            command = _shellName switch
            {
                "cmd" or "cmd.exe" => $"cd /d \"{dir}\" & {command}",
                "powershell" or "pwsh" => $"Set-Location -LiteralPath \"{dir}\"; {command}",
                _ => $"cd \"{dir}\" && {command}"
            };
        }
        if (_process?.StandardInput == null) return;
        var translated = command;
        // cmd.exe uses & as command separator, not ; — translate for CMD only.
        if (_shellName is "cmd" or "cmd.exe")
            translated = Regex.Replace(translated, @";\s*", " & ");
        await _process.StandardInput.WriteLineAsync(translated);
        await _process.StandardInput.FlushAsync();
    }

    public async Task WriteStdinAsync(string text)
    {
        if (!IsRunning || _process?.StandardInput == null) return;
        await _process.StandardInput.WriteLineAsync(text);
        await _process.StandardInput.FlushAsync();
    }

    public void AppendLine(string data) => Append(data);

    private void Append(string? data)
    {
        if (string.IsNullOrEmpty(data)) return;
        lock (_lock)
        {
            _buffer.AppendLine(data);
            if (_buffer.Length > 200000) _buffer.Remove(0, _buffer.Length - 100000);
        }
        try { OutputReceived?.Invoke(data); } catch { /* UI tee must never break the shell */ }
    }

    public string ReadAll()
    {
        lock (_lock) return _buffer.ToString();
    }

    public string ReadLastLines(int lines = 200)
    {
        lock (_lock)
        {
            var text = _buffer.ToString();
            var split = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var take = Math.Min(lines, split.Length);
            return string.Join(Environment.NewLine, split.Skip(Math.Max(0, split.Length - take)));
        }
    }

    public void Dispose()
    {
        try
        {
            if (_process != null && !_process.HasExited)
                _process.Kill();
            _process?.Dispose();
        }
        catch { }
    }
}