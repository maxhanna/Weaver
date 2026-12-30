using System.Diagnostics;
using Weaver.Services;
using Xunit;

namespace Weaver.UnitTests;

/// <summary>
/// Locks the terminal session split: agent commands execute in hermetic child processes,
/// the interactive shell keeps its own buffer, and the UI transcript tees both without
/// letting either side read the other's output.
/// </summary>
public class TerminalSessionIsolationTests : IDisposable
{
    private readonly string _base;

    public TerminalSessionIsolationTests()
    {
        _base = Path.Combine(Path.GetTempPath(), "weaver-termsess-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_base);
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, true); } catch { }
    }

    private static string Echo(string text) =>
        OperatingSystem.IsWindows() ? $"Write-Output '{text}'" : $"echo '{text}'";

    private static string NodeServerCommand =>
        "node -e \"console.log('listening on server'); setInterval(() => {}, 1000)\"";

    private static bool WaitForExit(int pid, int timeoutMs)
    {
        try { return Process.GetProcessById(pid).WaitForExit(timeoutMs); }
        catch { return true; }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }
        return condition();
    }

    private TerminalService NewTerminal()
    {
        var db = new DatabaseService(
            Path.Combine(_base, "weaver.db"),
            _base,
            Path.Combine(_base, "weaverconfig.json"));
        return new TerminalService(new ConfigFileService(db));
    }

    [Fact]
    public async Task AgentRunner_Echo_ReturnsOutputAndExitCode()
    {
        using var session = new AgentTerminalSession((_, _) => Task.CompletedTask);

        var result = await session.RunAsync(Echo("agent-hermetic"), null, CancellationToken.None);

        Assert.Contains("agent-hermetic", result.Output);
        Assert.Equal(0, result.ExitCode);
        Assert.False(result.IsBackground);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task AgentRunner_EnvironmentOverride_IsApplied()
    {
        using var session = new AgentTerminalSession((_, _) => Task.CompletedTask);
        session.EnvironmentOverrides["WEAVER_TERMINAL_TEST"] = "from-override";
        var command = OperatingSystem.IsWindows()
            ? "Write-Output $env:WEAVER_TERMINAL_TEST"
            : "echo $WEAVER_TERMINAL_TEST";

        var result = await session.RunAsync(command, null, CancellationToken.None);

        Assert.Contains("from-override", result.Output);
    }

    [Fact]
    public async Task AgentRunner_NullEnvironmentOverride_RemovesInheritedVariable()
    {
        const string name = "WEAVER_TERMINAL_TEST_REMOVE";
        Environment.SetEnvironmentVariable(name, "parent-value");
        try
        {
            using var session = new AgentTerminalSession((_, _) => Task.CompletedTask);
            session.EnvironmentOverrides[name] = null;
            var command = OperatingSystem.IsWindows()
                ? $"if ($env:{name}) {{ 'set' }} else {{ 'unset' }}"
                : $"if [ -n \"${name}\" ]; then echo set; else echo unset; fi";

            var result = await session.RunAsync(command, null, CancellationToken.None);

            Assert.Contains("unset", result.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task AgentRunner_InteractiveHandle_WritesStdinToRunningProcess()
    {
        using var session = new AgentTerminalSession((_, _) => Task.CompletedTask);
        var command = OperatingSystem.IsWindows()
            ? "Write-Output 'ready'; $line = [Console]::ReadLine(); Write-Output \"got:$line\""
            : "echo ready; read line; echo got:$line";

        var handle = await session.StartAsync(command, null, CancellationToken.None);
        try
        {
            Assert.True(await WaitUntilAsync(() => handle.Output.Contains("ready"), TimeSpan.FromSeconds(10)),
                "command should print its prompt");
            await handle.WriteAsync("hello");
            var result = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains("got:hello", result.Output);
            Assert.Equal(0, result.ExitCode);
        }
        finally
        {
            await handle.DisposeAsync();
        }
    }

    [Fact]
    public async Task TerminalService_FailedRun_KillsOwnedBackgroundProcess()
    {
        using var terminal = NewTerminal();
        terminal.BeginRun("run-fail", "card-a");

        var result = await terminal.RunAgentCommandAsync(NodeServerCommand, null, CancellationToken.None);
        Assert.True(result.IsBackground, result.Output);
        var pid = result.ProcessId!.Value;

        terminal.EndRun("run-fail", success: false);

        Assert.True(WaitForExit(pid, 5000), "failed run must kill its background server");
    }

    [Fact]
    public async Task TerminalService_SuccessfulCardRun_LeavesServerUntilExplicitStop()
    {
        using var terminal = NewTerminal();
        terminal.BeginRun("run-ok", "card-b");

        var result = await terminal.RunAgentCommandAsync(NodeServerCommand, null, CancellationToken.None);
        Assert.True(result.IsBackground, result.Output);
        var pid = result.ProcessId!.Value;

        terminal.EndRun("run-ok", success: true);
        Assert.False(WaitForExit(pid, 500), "successful card run should leave its server running");

        terminal.KillAgentBackgroundForCard("card-b");
        Assert.True(WaitForExit(pid, 5000), "explicit card stop must kill the server");
    }

    [Fact]
    public async Task TerminalService_NewRunSameCard_SupersedesPreviousServer()
    {
        using var terminal = NewTerminal();
        terminal.BeginRun("run-1", "card-c");
        var first = await terminal.RunAgentCommandAsync(NodeServerCommand, null, CancellationToken.None);
        Assert.True(first.IsBackground, first.Output);
        var pid = first.ProcessId!.Value;

        terminal.BeginRun("run-2", "card-c");

        Assert.True(WaitForExit(pid, 5000), "a new run for the same card must supersede the old server");
        terminal.EndRun("run-2", success: false);
    }

    [Fact]
    public async Task TerminalService_SuccessfulAnonymousRun_CleansUpBackground()
    {
        using var terminal = NewTerminal();
        terminal.BeginRun("anon-1", null);

        var result = await terminal.RunAgentCommandAsync(NodeServerCommand, null, CancellationToken.None);
        Assert.True(result.IsBackground, result.Output);
        var pid = result.ProcessId!.Value;

        terminal.EndRun("anon-1", success: true);

        Assert.True(WaitForExit(pid, 5000), "anonymous runs have no owner; clean up their servers");
    }

    [Fact]
    public async Task TerminalService_AgentAndInteractiveBuffers_AreIsolated_ButTranscriptTeesBoth()
    {
        var db = new DatabaseService(
            Path.Combine(_base, "weaver.db"),
            _base,
            Path.Combine(_base, "weaverconfig.json"));
        using var terminal = new TerminalService(new ConfigFileService(db));

        terminal.Interactive.AppendLine("interactive-only");
        var result = await terminal.RunAgentCommandAsync(Echo("agent-only"), null, CancellationToken.None);

        Assert.Contains("agent-only", result.Output);
        // The interactive shell never sees agent output, and the agent never sees the
        // interactive buffer — the shared-shell contamination class is gone.
        Assert.Contains("interactive-only", terminal.ReadAll());
        Assert.DoesNotContain("agent-only", terminal.ReadAll());
        Assert.Contains("agent-only", terminal.AgentLastOutput);
        Assert.DoesNotContain("interactive-only", terminal.AgentLastOutput);
        // The UI transcript tees both, preserving the terminal panel's visibility.
        var transcript = terminal.ReadTranscriptLastLines(50);
        Assert.Contains("interactive-only", transcript);
        Assert.Contains("agent-only", transcript);
    }
}