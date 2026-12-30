using Xunit;

namespace Weaver.UnitTests;

/// <summary>
/// Ratchet on the size of the AgentController partial-class split. The agent pipeline
/// lives in ~20 files that all share one class (and its per-run state), so new logic
/// added there is the main maintainability risk. New behavior belongs in Services/
/// (stateless, unit-testable). This budget stops the controller from growing while the
/// extraction work proceeds.
///
/// When a change SHRINKS the total, lower <see cref="BaselineLines"/> to the new value in
/// the same commit so the ratchet keeps tightening. Raising it requires a deliberate,
/// reviewed reason, not a passing test.
/// </summary>
public class AgentControllerSizeBudgetTests
{
    // Total lines across Controllers/AgentController*.cs at the time the ratchet was added,
    // counted the same way the test counts (File.ReadAllLines, not wc -l).
    //
    // Note: shrinking this number is welcome but NOT the goal. Per
    // docs/REFACTORING_ANALYSIS.md §4.1 ("Where extraction stops"), the remaining partials
    // are orchestration with a single caller; further extraction would add indirection
    // without changing state ownership. The ratchet exists to stop GROWTH, not to drive
    // extraction — do not split a partial just to buy budget here.
    // Raised 28399 -> 28402 for the ILlmClient transport seam (optional constructor
    // parameter + backing field + assignment), which lets tests inject a fake transport
    // instead of standing up an HTTP handler. The same change removed the redundant
    // OrchestrateCore Reset() (-1), so the net growth is the 3-line seam. Reviewed as a
    // deliberate DI-seam addition, not incidental controller growth.
    private const int BaselineLines = 28402;

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Weaver.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate the Weaver repo root from " + AppContext.BaseDirectory);
    }

    [Fact]
    public void AgentControllerPartials_TotalLines_DoNotExceedBudget()
    {
        var controllers = Path.Combine(FindRepoRoot(), "Controllers");
        var files = Directory.GetFiles(controllers, "AgentController*.cs");
        Assert.NotEmpty(files);

        var total = files.Sum(f => File.ReadAllLines(f).Length);

        Assert.True(total <= BaselineLines,
            $"AgentController partials total {total} lines, over the {BaselineLines}-line budget. " +
            "Put new logic in Services/ instead, or lower the budget if this change removed lines.");
    }
}
