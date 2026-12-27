using System.Text.RegularExpressions;

namespace GrayMoon.Worker.Tests.Conventions;

/// <summary>
/// A removal claims the worktree folder exclusively, and the Worker then refuses every process that would start in it.
/// Tests that built the service without the leases passed while the Worker could not say why it refused a removal, so
/// every test takes the service from <see cref="WorktreeTestServices"/>, which wires it as the Worker does.
/// </summary>
public sealed class WorktreeServiceWiringConventionTests
{
    [Fact]
    public void Tests_take_the_worktree_service_from_the_shared_wiring()
    {
        var files = TestProcessStateConventionTests.TestSources();
        Assert.Contains(files, f => f.File.EndsWith("/WorktreeTestServices.cs", StringComparison.Ordinal) && BuildsTheService(f.Text));

        var violations = files
            .Where(f => !f.File.EndsWith("/WorktreeTestServices.cs", StringComparison.Ordinal) && BuildsTheService(f.Text))
            .Select(f => f.File)
            .ToList();

        Assert.True(violations.Count == 0,
            "Use new WorktreeTestServices(...).Worktrees, which runs git behind the folder leases as the Worker does:"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    private static bool BuildsTheService(string source) => Regex.IsMatch(source, @"\bnew\s+GitWorktreeService\s*\(");
}
