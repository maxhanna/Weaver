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