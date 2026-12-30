using System.Reflection;
using System.Text.RegularExpressions;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Per-context repository state changes through WorkspaceRepositoryStateWriter (R19), and a context gets a state row only for
/// a repository it has (R17). The scan reads the compiled code: who creates a row, and who sets what a checkout reported. A
/// new place fails the test until it is read and listed.
/// </summary>
public sealed class ContextStateWriteConventionTests
{
    private const string Writer = "WorkspaceRepositoryStateWriter";

    /// <summary>What is read from a checkout. The derived columns (levels, counters, projects) have owners of their own.</summary>
    private static readonly string[] CheckoutFacts =
    [
        nameof(WorkspaceRepositoryContextState.BranchName),
        nameof(WorkspaceRepositoryContextState.CheckedOutTag),
        nameof(WorkspaceRepositoryContextState.HeadCommit),
        nameof(WorkspaceRepositoryContextState.HasNewerTag),
        nameof(WorkspaceRepositoryContextState.GitVersion),
        nameof(WorkspaceRepositoryContextState.GitVersionPending),
        nameof(WorkspaceRepositoryContextState.OutgoingCommits),
        nameof(WorkspaceRepositoryContextState.IncomingCommits),
        nameof(WorkspaceRepositoryContextState.DefaultBranchBehindCommits),
        nameof(WorkspaceRepositoryContextState.DefaultBranchAheadCommits),
        nameof(WorkspaceRepositoryContextState.BranchHasUpstream),
        nameof(WorkspaceRepositoryContextState.SyncStatus),
    ];

    /// <summary>Method that creates a state row -> why, and that it asks FeatureMembership unless the reason says otherwise.</summary>
    private static readonly Dictionary<string, (bool AsksMembership, string Reason)> Creators = new(StringComparer.Ordinal)
    {
        ["WorkspaceRepositoryStateWriter.ApplyAsync"] = (true, "What one repository reported."),
        ["WorkspaceRepositoryStateWriter.ApplyTagRefreshAsync"] = (true, "The tag that is checked out."),
        ["WorkspaceRepositoryStateWriter.ApplyBatchAsync"] = (true, "What several repositories reported."),
        ["WorkspaceRepositoryStateWriter.AddMissingStatesAsync"] = (true, "The first row of a repository that is added to a Feature, or that a member lost."),
        ["WorkspaceProjectRepository.PersistRepositoryDependencyLevelAndDependenciesAsync"] = (true, "Levels and dependency counts of the members."),
        ["WorkspaceFileVersionService.ApplyFileConfigLinkCountersAsync"] = (true, "Version file counters of the members."),
        ["WorkspaceFeatureOperations.SeedInitialFeatureProjectionsAsync"] = (true, "The first rows of a new Feature."),
        ["Migrations.BackfillSpecialWorkspaceContextsAsync"] = (false, "Copies the links into the special Workspace context, which has every repository."),
    };

    /// <summary>Type that sets a checkout fact -> the facts and why.</summary>
    private static readonly Dictionary<string, (string[] Facts, string Reason)> FactWriters = new(StringComparer.Ordinal)
    {
        [Writer] = (CheckoutFacts, "The owner."),
        ["WorkspaceFeatureOperations"] = (CheckoutFacts, "The seed: a new worktree is on the commit it was created from."),
        ["Migrations"] = (CheckoutFacts, "Copies the links into the special Workspace context."),
        ["WorkspaceProjectRepository"] = ([nameof(WorkspaceRepositoryContextState.SyncStatus)], "The first status of a row it has to create."),
    };

    /// <summary>File that changes state rows with one statement in the database, past the setters -> why.</summary>
    private static readonly Dictionary<string, string> BulkWriters = new(StringComparer.Ordinal)
    {
        ["Services/Workspaces/WorkspaceProfileTransition.cs"] = "Clears the dependency state of a Workspace that has no dependency graph any more; no checkout fact.",
        ["Services/Workspaces/WorkspaceRepositoryStateWriter.cs"] = "The owner: the agent commit mark, which no checkout reports, written without a read so that no hook is overwritten.",
    };

    [Fact]
    public void A_state_row_is_created_only_in_the_listed_methods_and_each_asks_for_membership()
    {
        var calls = IlCallScanner.Calls(typeof(WorkspaceRepositoryContextState).Assembly).ToList();
        var found = calls.Where(c => c.Callee.IsConstructor && c.Callee.DeclaringType == typeof(WorkspaceRepositoryContextState))
            .Select(c => MethodName(c.Caller)).ToHashSet(StringComparer.Ordinal);
        var asking = calls.Where(c => c.Callee.DeclaringType == typeof(FeatureMembership)).Select(c => MethodName(c.Caller)).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(Creators.Keys.Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
        Assert.Equal(Creators.Where(c => c.Value.AsksMembership).Select(c => c.Key).Where(k => !asking.Contains(k)), []);
        Assert.All(Creators, c => Assert.False(string.IsNullOrWhiteSpace(c.Value.Reason), c.Key));
    }

    [Fact]
    public void What_a_checkout_reported_is_set_only_by_the_state_writer_and_the_listed_types()
    {
        var writers = FindFactWriters(typeof(WorkspaceRepositoryContextState).Assembly);

        Assert.Contains(Writer, writers.Keys);
        var violations = writers
            .Select(w => (w.Key, Extra: w.Value.Except(FactWriters.TryGetValue(w.Key, out var listed) ? listed.Facts : []).Order(StringComparer.Ordinal).ToList()))
            .Where(w => w.Extra.Count > 0).Select(w => $"{w.Key}: {string.Join(", ", w.Extra)}").ToList();
        Assert.True(violations.Count == 0,
            "Write per-context state through WorkspaceRepositoryStateWriter (GrayMoon/AGENTS.md, Feature-context scoping):"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
        var stale = FactWriters.Keys.Where(k => !writers.ContainsKey(k)).ToList();
        Assert.True(stale.Count == 0, "Listed types that set no checkout fact any more: " + string.Join(", ", stale));
    }

    [Fact]
    public void State_rows_are_updated_in_the_database_only_in_the_listed_files()
    {
        var found = ConventionSource.Files(ConventionSource.AppDirectory, ".cs", ".razor")
            .Where(f => Regex.IsMatch(ConventionSource.WithoutLineComments(File.ReadAllText(f)), @"\bWorkspaceRepositoryContextStates\b[^;]*\.ExecuteUpdate"))
            .Select(ConventionSource.Relative);

        Assert.Equal(BulkWriters.Keys.Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_scan_finds_a_setter_in_plain_and_lambda_code_and_not_a_reader()
    {
        var writers = FindFactWriters(typeof(ContextStateWriteConventionTests).Assembly);

        var found = Assert.Contains(nameof(SampleStateWriter), writers);
        Assert.Equal([nameof(WorkspaceRepositoryContextState.BranchName), nameof(WorkspaceRepositoryContextState.HeadCommit)], found.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(nameof(SampleStateReader), writers);
    }

    private static Dictionary<string, HashSet<string>> FindFactWriters(Assembly assembly)
    {
        var factBySetter = CheckoutFacts.ToDictionary(f => "set_" + f, StringComparer.Ordinal);
        return IlCallScanner.Calls(assembly)
            .Where(c => c.Callee.DeclaringType == typeof(WorkspaceRepositoryContextState) && factBySetter.ContainsKey(c.Callee.Name))
            .GroupBy(c => Outermost(c.Caller).Name, c => factBySetter[c.Callee.Name], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    private static Type Outermost(MethodBase method)
    {
        var type = method.DeclaringType!;
        while (type.DeclaringType is { } outer)
            type = outer;
        return type;
    }

    /// <summary>The method as written: the compiler moves an async body and a lambda into a type or method named &lt;Method&gt;.</summary>
    private static string MethodName(MethodBase method)
    {
        var names = new List<string> { method.Name };
        for (var type = method.DeclaringType; type?.DeclaringType is not null; type = type.DeclaringType)
            names.Add(type.Name);
        var written = names.Select(n => Regex.Match(n, "^<([^<>]+)>").Groups[1].Value).LastOrDefault(n => n.Length > 0) ?? method.Name;
        return $"{Outermost(method).Name}.{written}";
    }
}

internal static class SampleStateWriter
{
    public static void Plain(WorkspaceRepositoryContextState state) => state.BranchName = "main";
    public static Action<WorkspaceRepositoryContextState> InLambda() => state => state.HeadCommit = null;
}

internal static class SampleStateReader
{
    public static string? Read(WorkspaceRepositoryContextState state) => state.BranchName + state.HeadCommit;
}
