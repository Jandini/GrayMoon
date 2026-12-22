using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Every start of an MCP mutation says what it needs and for which context. A commit or push beyond a client's own
/// permissions is allowed per Feature, so a start that commits or pushes without a context could not be checked.
/// </summary>
public sealed partial class McpStartConventionTests
{
    [GeneratedRegex(@"\bMcpMutationStarts\.Start\s*\(")]
    private static partial Regex StartCall();

    [GeneratedRegex(@"McpCapabilities\.(Commit|RemotePush)|McpMerge\.Needed|\bneeded\b")]
    private static partial Regex CommitsOrPushes();

    [GeneratedRegex(@"new\s+McpOperationStart\s*\(|McpOperationStart\s+Start\(")]
    private static partial Regex Makes();

    private static readonly string McpDirectory = Path.Combine(ConventionSource.AppDirectory, "Services", "Mcp");

    [Fact]
    public void Every_start_that_commits_or_pushes_carries_its_context()
    {
        var starts = ConventionSource.Files(McpDirectory, ".cs").SelectMany(f => Starts(File.ReadAllText(f)).Select(s => (File: ConventionSource.Relative(f), Arguments: s))).ToList();

        Assert.Equal(11, starts.Count);
        Assert.Equal(7, starts.Count(s => CommitsOrPushes().IsMatch(s.Arguments)));
        Assert.DoesNotContain(starts, WithoutContext);
        // Create Feature is the one start whose context does not exist yet; it commits and pushes nothing.
        Assert.Equal(1, starts.Count(s => s.Arguments.Contains("null", StringComparison.Ordinal) && !s.Arguments.Contains("is null", StringComparison.Ordinal) && !s.Arguments.Contains("is not null", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_start_is_made_only_by_the_shared_method()
    {
        var makers = ConventionSource.Files(McpDirectory, ".cs").Where(f => Makes().IsMatch(File.ReadAllText(f))).Select(ConventionSource.Relative);
        Assert.Equal(["Services/Mcp/Tools/WorkspaceMutationTools.cs"], makers);
    }

    [Fact]
    public void Scan_finds_a_commit_without_a_context()
    {
        Assert.True(WithoutContext(("x", Assert.Single(Starts("var s = McpMutationStarts.Start(call, Intent, scope, context: null, McpCapabilities.Commit);")))));
        Assert.False(WithoutContext(("x", Assert.Single(Starts("var s = McpMutationStarts.Start(call, Intent, scope, context, McpCapabilities.Commit);")))));
    }

    private static bool WithoutContext((string File, string Arguments) start) =>
        CommitsOrPushes().IsMatch(start.Arguments) && !Regex.IsMatch(start.Arguments, @",\s*context!?\s*,");

    private static IEnumerable<string> Starts(string source)
    {
        source = ConventionSource.WithoutLineComments(source);
        return StartCall().Matches(source).Select(m => ConventionSource.Balanced(source, m.Index + m.Length - 1, '(', ')'));
    }
}
