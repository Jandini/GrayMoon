using System.Reflection;
using System.Text.RegularExpressions;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// GetWorkerArgsAsync gives the folder of a context, and the Worker adds the name of a repository to it. For a repository the
/// Feature does not have, that folder is not there, and a command can make it. So each method that asks for the folder is
/// listed here with what keeps an absent repository out. A new one fails the test until it is read and listed.
/// </summary>
public sealed class FeatureMembershipConventionTests
{
    internal enum Mark
    {
        /// <summary>A bulk operation: its repositories are the members.</summary>
        Members,

        /// <summary>One named repository: classified, and refused before a command is sent.</summary>
        Classified,

        /// <summary>The command names the root of the context and no repository.</summary>
        RootOnly,

        /// <summary>Asked for the special Workspace context only, which has every repository.</summary>
        SpecialContext,

        /// <summary>Branch Activity. Its repositories are those with a history.</summary>
        History,

        /// <summary>Gives the folder on. The callers are listed themselves.</summary>
        Wrapper,
    }

    /// <param name="Calls">How often the method asks. One call more is a call that nobody has read.</param>
    /// <param name="Via">The method that this one calls before it asks for the folder, and that asks FeatureMembership.</param>
    /// <param name="HandedBy">Every method that calls this one. Each has asked, and hands the repositories over.</param>
    /// <param name="HandsTo">The method that gets the folder from this one, and that asks FeatureMembership.</param>
    internal sealed record Site(Mark Mark, int Calls, string Reason, string? Via = null, string[]? HandedBy = null, string? HandsTo = null);

    /// <summary>A method that gives members only, by the calls that lead to the question: each calls the next, and the last one asks.</summary>
    private static readonly Dictionary<string, string[]> Sources = new(StringComparer.Ordinal)
    {
        ["WorkspaceDependencyService.GetPushPlanPayloadAsync"] = ["WorkspaceProjectRepository.GetPushPlanPayloadAsync", "WorkspaceProjectRepository.GetPushableRepositoryIdsAsync"],
        ["WorkspaceBranchOperations.TryResolveLinkedRepoAsync"] = [],
        ["WorkspaceFileVersionService.GetMemberConfigsAsync"] = [],
    };

    /// <summary>Methods that ask for no folder themselves and stand between a method that asked and a listed one.</summary>
    private static readonly Dictionary<string, string[]> Between = new(StringComparer.Ordinal)
    {
        ["WorkspacePushService.PushLevelAsync"] = ["WorkspacePushService.RunPushAsync", "WorkspacePushService.PushLaneLevelAsync"],
        ["WorkspacePushService.FetchAfterRejectionsAsync"] = ["WorkspacePushService.PushReposAsync", "WorkspacePushService.PushSingleRepositoryWithUpstreamAsync"],
    };

    private static readonly Dictionary<string, Site> Sites = new(StringComparer.Ordinal)
    {
        ["WorkspaceGitChanges.CopyPathAsync"] = new(Mark.Classified, 1, "The path of the row that was clicked; for several rows, the members among them."),
        ["WorkspaceGitChanges.LoadDiffAsync"] = new(Mark.Classified, 1, "The difference of one file."),
        ["WorkspaceGitChanges.ResolveRepositoryAsync"] = new(Mark.Classified, 1, "The checkout a click on the page works in."),
        ["WorkspaceVersions.LoadAsync"] = new(Mark.Members, 1, "The repositories and files the page shows."),
        ["WorkspaceAiGenerationOperations.SendEvidenceAsync"] = new(Mark.Classified, 1, "Each repository of the request."),
        ["WorkspaceBranchOperations.CheckoutAsync"] = new(Mark.Classified, 1, "One repository.", Via: "WorkspaceBranchOperations.TryResolveLinkedRepoAsync"),
        ["WorkspaceBranchOperations.CreateBranchAsync"] = new(Mark.Classified, 1, "One repository.", Via: "WorkspaceBranchOperations.TryResolveLinkedRepoAsync"),
        ["WorkspaceBranchOperations.DeleteBranchAsync"] = new(Mark.Classified, 1, "One repository.", Via: "WorkspaceBranchOperations.TryResolveLinkedRepoAsync"),
        ["WorkspaceBranchOperations.RefreshBranchesAsync"] = new(Mark.Classified, 1, "One repository.", Via: "WorkspaceBranchOperations.TryResolveLinkedRepoAsync"),
        ["WorkspaceBranchOperations.SetUpstreamAsync"] = new(Mark.Classified, 1, "One repository.", Via: "WorkspaceBranchOperations.TryResolveLinkedRepoAsync"),
        ["WorkspaceDocumentsOperations.GetDiffAsync"] = new(Mark.Classified, 1, "The difference of one document."),
        ["WorkspaceDocumentsOperations.ReadCatalogAsync"] = new(Mark.RootOnly, 1, "The documents under the root."),
        ["WorkspaceDocumentsOperations.ReadFileAsync"] = new(Mark.RootOnly, 1, "A file under the root; the Worker reads what is there."),
        ["WorkspaceDocumentsOperations.ScanAsync"] = new(Mark.RootOnly, 1, "The documents under the root."),
        ["WorkspaceFileOperations.SearchAsync"] = new(Mark.Classified, 1, "Refused with a repository name; without one the root is searched."),
        ["WorkspaceFileSearchService.SearchAsync"] = new(Mark.Classified, 1, "Refused with a repository name; without one the root is searched."),
        ["WorkspaceGitChangesOperations.WithResolvedRepo"] = new(Mark.Classified, 1, "Stage, unstage, discard and commit in one repository."),
        ["CodeSymbolWorkerClient.SearchAsync"] = new(Mark.RootOnly, 1, "Asks the code graph of the root."),
        ["WorkspaceGitService.ApplyDefaultTipVersionsForMergedFeatureReposAsync"] = new(Mark.Members, 1, "The merged repositories among the members."),
        ["WorkspaceGitService.CommitDependencyUpdatesAsync"] = new(Mark.Members, 1, "The payloads of members."),
        ["WorkspaceGitService.CommitFilePathsAsync"] = new(Mark.Members, 1, "The payloads of members."),
        ["WorkspaceGitService.CreateBranchesWithOutcomeAsync"] = new(Mark.Members, 1, "The members among the chosen repositories."),
        ["WorkspaceGitService.GetCommitCountsForReposAsync"] = new(Mark.Members, 1, "The members among the asked repositories."),
        ["WorkspaceGitService.GetRepoSyncStatusAsync"] = new(Mark.Members, 1, "Every member."),
        ["WorkspaceGitService.QuickFetchAsync"] = new(Mark.Members, 1, "The members among the asked repositories."),
        ["WorkspaceGitService.RefreshBranchesForRepositoryAsync"] = new(Mark.Classified, 1, "One repository."),
        ["WorkspaceGitService.RefreshSingleRepositoryProjectsAsync"] = new(Mark.Classified, 1, "One repository."),
        ["WorkspaceGitService.RefreshWorkspaceProjectsAsync"] = new(Mark.Members, 1, "Every member."),
        ["WorkspaceGitService.RestoreDependenciesAsync"] = new(Mark.Members, 1, "The members among the named repositories."),
        ["WorkspaceGitService.ReturnToDefaultDirectAsync"] = new(Mark.Classified, 1, "One repository."),
        ["WorkspaceGitService.SyncAsync"] = new(Mark.Members, 1, "The members among the asked repositories; one that was asked for alone is refused when it is not a member."),
        ["WorkspaceGitService.SyncDependenciesAsync"] = new(Mark.Members, 1, "The payloads of members."),
        ["WorkspaceGitService.SyncSingleRepositoryAsync"] = new(Mark.Classified, 1, "One repository."),
        ["WorkspaceFileVersionService.CheckAndPersistFileVersionStatusCoreAsync"] = new(Mark.Members, 1, "The version files of members.", Via: "WorkspaceFileVersionService.GetMemberConfigsAsync"),
        ["WorkspaceFileVersionService.ReadLiveCommitTokenHeadsAsync"] = new(Mark.Members, 1, "The members a version file names."),
        ["WorkspaceFileVersionService.SyncGeneratedPackageDependenciesAsync"] = new(Mark.Members, 1, "The version files of members.", Via: "WorkspaceFileVersionService.GetMemberConfigsAsync"),
        ["WorkspaceFileVersionService.UpdateAllVersionsAsync"] = new(Mark.Members, 1, "The version files of members.", Via: "WorkspaceFileVersionService.GetMemberConfigsAsync"),
        ["WorkspaceFileVersionService.ValidatePatternAgainstFileAsync"] = new(Mark.Classified, 1, "One file of one repository."),
        ["WorkspacePushService.PushReposAsync"] = new(Mark.Members, 1, "The payloads of the push plan.", HandedBy:
        [
            "WorkspacePushService.RunPushAsync", "WorkspacePushService.PushLevelAsync", "WorkspacePushService.RunPushReposInLevelOrderAsync",
            "WorkspacePushService.RunPushReposParallelAsync",
        ]),
        ["WorkspacePushService.PushSingleRepositoryWithUpstreamAsync"] = new(Mark.Classified, 1, "One repository."),
        ["WorkspacePushService.RunPushAsync"] = new(Mark.Members, 1, "The payloads of the push plan.", Via: "WorkspaceDependencyService.GetPushPlanPayloadAsync"),
        ["WorkspacePushService.RunPushLaneAsync"] = new(Mark.Members, 1, "Each level reads the push plan again.", HandsTo: "WorkspacePushService.PushLaneLevelAsync"),
        ["WorkspacePushService.UpdateCommitCountsAndUpstreamAfterPushAsync"] = new(Mark.Members, 1, "What was pushed.", HandedBy:
        [
            "WorkspacePushService.RunPushAsync", "WorkspacePushService.PushLevelAsync", "WorkspacePushService.RunPushLaneAsync",
            "WorkspacePushService.PushSingleRepositoryWithUpstreamAsync", "WorkspacePushService.RunPushReposInLevelOrderAsync",
            "WorkspacePushService.RunPushReposParallelAsync", "WorkspacePushService.FetchAfterRejectionsAsync",
        ]),
        ["WorkspaceBranchUpdateHandler.UpdateBranchFromDefaultAsync"] = new(Mark.Classified, 1, "One repository."),
        ["WorkspaceCommitSyncHandler.CommitSyncAsync"] = new(Mark.Classified, 1, "One repository."),
        ["WorkspaceCommitSyncHandler.PreparePullAsync"] = new(Mark.Members, 1, "Prepares a pull; the level pull gives it members, the pull one by one refuses each other repository.", HandedBy: ["WorkspaceCommitSyncHandler.CommitSyncLevelAsync", "WorkspaceCommitSyncHandler.PullOneByOneWithoutPushAsync"]),
        ["WorkspaceUndoPushHandler.RunUndoPushAsync"] = new(Mark.Members, 1, "The members among the pushed repositories."),
        ["GitChangesMonitorTargets.ResolveAsync"] = new(Mark.Members, 1, "The checkouts that are scanned and watched."),
        ["GitRevisionWorkerClient.SendAsync"] = new(Mark.Classified, 1, "One repository, by name."),
        ["EffectiveVersionResolver.ProbeAsync"] = new(Mark.Members, 1, "The links ResolveAsync loaded.", HandedBy: ["EffectiveVersionResolver.ResolveAsync"]),
        ["WorkspaceBranchActivityOperations.ReadAsync"] = new(Mark.History, 1, "One repository of FeatureMembership.WithHistory, found by the projection store before the folder is asked for."),
        ["WorkingFileReader.GetSideAsync"] = new(Mark.History, 1, "One repository of FeatureMembership.WithHistory, looked up before the folder is asked for."),
        ["WorkingFileReader.RenderAsync"] = new(Mark.History, 1, "One repository of FeatureMembership.WithHistory, looked up before the folder is asked for."),
        ["BranchHistoryHydrator.ReadAsync"] = new(Mark.History, 1, "The history rows in use, of FeatureMembership.WithHistory (BranchHistoryStore)."),
        ["FeatureCodeGraphService.HasWorkspaceConfigAsync"] = new(Mark.RootOnly, 1, "Reads codegraph.json of the root."),
        ["WorkspaceFeatureOperations.RollbackFeatureCoreAsync"] = new(Mark.RootOnly, 2, "The folder of the Feature and that of the Workspace; the worktrees come from the rows."),
        ["WorkspaceFeatureOperations.ResolveRemovalPathsAsync"] = new(Mark.RootOnly, 2, "The folder of the Feature and that of the Workspace; the worktrees come from the rows."),
        ["WorkspaceFeatureOperations.PublishParentBranchesAsync"] = new(Mark.SpecialContext, 1, "Pushes the parent branches from the Workspace checkouts."),
        ["FeatureAdmissionService.AddUnderLockAsync"] = new(Mark.SpecialContext, 1, "The main checkout, for the parent read."),
        ["FeatureAdmissionService.ScanProjectsAsync"] = new(Mark.Members, 1, "The members, and the repositories whose worktree the same operation made."),
        ["McpWorkspaceSetup.WriteContextFilesAsync"] = new(Mark.RootOnly, 1, "Writes .graymoon under the root."),
        ["McpWorkspaceSetup.SpecialArgsAsync"] = new(Mark.SpecialContext, 1, "The Workspace checkout."),
        ["WorkspaceManifestService.GetSpecialContextArgsAsync"] = new(Mark.SpecialContext, 1, "The Workspace definition."),
        ["WorkspaceManifestService.WriteCodeGraphConfigAsync"] = new(Mark.RootOnly, 1, "Writes codegraph.json in the root repository."),
        ["WorkspaceLocalSettings.CanonicalArgsAsync"] = new(Mark.SpecialContext, 1, "The settings file of this computer."),
        ["WorkspaceRepositoryDetacher.SendAsync"] = new(Mark.SpecialContext, 1, "Takes a repository out of the Workspace."),
        ["WorkspaceRepositoryOperations.GetSpecialContextArgsAsync"] = new(Mark.SpecialContext, 1, "The Workspace checkout."),
        ["WorkspaceGitService.ResolveWorkerPathArgsAsync"] = new(Mark.Wrapper, 1, "The private helper of the service."),
        ["WorkspacePushService.ResolveWorkerPathArgsAsync"] = new(Mark.Wrapper, 1, "The private helper of the service."),
    };

    /// <summary>Source file -> why it reads the state of a Feature row itself.</summary>
    private static readonly Dictionary<string, string> StateReaders = new(StringComparer.Ordinal)
    {
        ["Services/Features/FeatureMembership.cs"] = "The one place that says what a state means for membership.",
        ["Migrations.FeatureRemovingRows.cs"] = "Corrects the rows that a stopped removal of an older version left.",
        ["Migrations.FeatureUntriedRows.cs"] = "Corrects the rows that a stopped creation of an older version left.",
        ["Models/Features/WorkspaceFeatureRepository.cs"] = "The state a new row starts with.",
        ["Services/Features/FeatureAdmissionService.cs"] = "Writes the state of a row: the intent of an addition, and the result of its worktree.",
        ["Services/Features/FeatureAdmissionService.Projection.cs"] = "Makes the repositories members whose state and projects are stored.",
        ["Services/Features/WorkspaceFeatureOperations.cs"] = "Creation, Repair and rollback set and read every state.",
        ["Services/Features/WorkspaceFeatureOperations.Removal.cs"] = "Removal sets and reads every state.",
        ["Services/Features/FeatureRepositoryRemovalRecord.cs"] = "Keeps the state a row had before its removal, to put it back.",
        ["Services/Features/WorkspaceFeatureReconciler.cs"] = "Compares the stored state with the worktrees on disk and corrects it.",
        ["Services/Features/WorkspaceFeatureContextResolver.cs"] = "Says that a removal is not finished; no membership.",
        ["Services/Features/WorkspaceHookContextAttributor.cs"] = "Finds the row of a worktree path that git reported, in each state that has a worktree.",
        ["Services/Mcp/Tools/WorkspaceStatusTool.cs"] = "Says that a removal is not finished, and counts the members of many Features in one query.",
        ["Services/Application/WorkspaceBranchOperations.cs"] = "Offers the Feature branch in the branch dialog, which only reads the database.",
        ["Components/AiOperations/AiOperationsControls.cs"] = "Names the members of many Features in one query.",
        ["Services/Policy/ReferenceActivationChecker.cs"] = "Looks at every worktree a Feature still has on disk before a repository becomes read only.",
    };

    [Fact]
    public void Every_method_that_asks_for_the_folder_of_a_context_is_listed()
    {
        var found = FindSites(typeof(FeatureMembership).Assembly);

        var problems = found.Where(f => !Sites.TryGetValue(f.Key, out var site) || site.Calls != f.Value)
            .Select(f => $"{f.Key}: {f.Value} call(s), listed {(Sites.TryGetValue(f.Key, out var site) ? site.Calls : 0)}")
            .Concat(Sites.Keys.Where(k => !found.ContainsKey(k)).Select(k => $"{k}: listed, and it does not ask any more"))
            .Order(StringComparer.Ordinal).ToList();
        Assert.True(problems.Count == 0,
            "Read these calls. A bulk operation takes its repositories from FeatureMembership.Members, one named repository is refused "
            + "with FeatureMembership.RefusalAsync before a command is sent. Then list the method with its mark:"
            + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void A_listed_method_for_members_or_one_repository_asks_FeatureMembership_before_it_has_the_folder()
    {
        var problems = FindUnasked(typeof(FeatureMembership).Assembly, Sites, Sources, Between);

        Assert.True(problems.Count == 0, "Marked, but FeatureMembership is not asked in time:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
        Assert.All(Sites, s => Assert.False(string.IsNullOrWhiteSpace(s.Value.Reason), s.Key));
    }

    /// <summary>The meaning of a row state for membership is in FeatureMembership. A second reading of it would come to differ.</summary>
    [Fact]
    public void The_state_of_a_Feature_row_is_read_only_in_the_listed_files()
    {
        var readers = ConventionSource.Files(ConventionSource.AppDirectory, ".cs", ".razor")
            .Where(f => Regex.IsMatch(ConventionSource.WithoutLineComments(File.ReadAllText(f)), @"\bWorkspaceFeatureRepositoryState\."))
            .Select(ConventionSource.Relative).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Services/Features/FeatureMembership.cs", readers);
        var unlisted = readers.Where(r => !StateReaders.ContainsKey(r)).ToList();
        Assert.True(unlisted.Count == 0,
            "These files read the state of a Feature row. Ask FeatureMembership whether the Feature has the repository, or list the file with the reason:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = StateReaders.Keys.Where(k => !readers.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "Listed files that do not read the state any more: " + string.Join(", ", stale));
        Assert.All(StateReaders, s => Assert.False(string.IsNullOrWhiteSpace(s.Value), s.Key));
    }

    [Fact]
    public void Scan_finds_a_call_in_plain_async_and_lambda_code_and_tells_who_asks_FeatureMembership()
    {
        var found = FindSites(typeof(SampleFolderReader).Assembly);
        Assert.Equal(1, found["SampleFolderReader.Plain"]);
        Assert.Equal(2, found["SampleFolderReader.InAsync"]);
        Assert.Equal(1, found["SampleFolderReader.InLambda"]);
        Assert.DoesNotContain("SampleFolderReader.Root", found.Keys);

        var asking = FindAskingMethods(typeof(SampleFolderReader).Assembly);
        Assert.Contains("SampleFolderReader.InAsync", asking);
        Assert.DoesNotContain("SampleFolderReader.Plain", asking);
    }

    [Theory]
    [InlineData("AskedInTime", null, null)]
    [InlineData("InAsync", null, "InAsync: asks for the folder before FeatureMembership")]
    [InlineData("Plain", null, "Plain: does not ask FeatureMembership")]
    [InlineData("AskedByHelper", "Helper", null)]
    [InlineData("AskedByHelper", "Other", "AskedByHelper: does not call SampleFolderReader.Other")]
    [InlineData("AskedByHelper", "Plain", "Plain: does not ask FeatureMembership")]
    public void The_order_scan_reports_a_question_that_comes_too_late_or_is_not_asked(string method, string? via, string? problem)
    {
        var sites = new Dictionary<string, Site>
        {
            [$"SampleFolderReader.{method}"] = new(Mark.Members, 1, "Sample.", via is null ? null : $"SampleFolderReader.{via}"),
        };
        var sources = via is null ? [] : new Dictionary<string, string[]> { [$"SampleFolderReader.{via}"] = [] };

        var problems = FindUnasked(typeof(SampleFolderReader).Assembly, sites, sources, []);

        if (problem is null)
            Assert.Empty(problems);
        else
            Assert.Contains("SampleFolderReader." + problem, problems);
    }

    [Fact]
    public void The_order_scan_reports_a_caller_that_did_not_ask_and_one_that_is_not_listed()
    {
        var sites = new Dictionary<string, Site>
        {
            ["SampleFolderReader.Handed"] = new(Mark.Members, 1, "Sample.", HandedBy: ["SampleFolderReader.HandsWithoutAsking"]),
        };

        var problems = FindUnasked(typeof(SampleFolderReader).Assembly, sites, [], []);

        Assert.Contains("SampleFolderReader.Handed: SampleFolderReader.HandsWithoutAsking hands it repositories and does not ask FeatureMembership", problems);
        Assert.Contains("SampleFolderReader.Handed: SampleFolderReader.HandsAfterAsking calls it and is not listed", problems);
    }

    /// <summary>
    /// The listed methods where nothing keeps an absent repository out. The order is that of the calls in one compiled body, which
    /// is the order they are written in: a question in one branch only, or with an answer nobody uses, is not found here.
    /// </summary>
    private static List<string> FindUnasked(
        Assembly assembly, Dictionary<string, Site> sites, Dictionary<string, string[]> sources, Dictionary<string, string[]> between)
    {
        var calls = IlCallScanner.Calls(assembly)
            .Select(c => (c.Caller, From: SourceMethod(c.Caller), To: SourceMethod(c.Callee),
                Asks: c.Callee.DeclaringType == typeof(FeatureMembership), Folder: IsFolderCall(c.Callee)))
            .ToList();
        var asking = calls.Where(c => c.Asks).Select(c => c.From).ToHashSet(StringComparer.Ordinal);
        var called = calls.Select(c => (c.From, c.To)).ToHashSet();
        var callers = calls.Where(c => c.From != c.To).ToLookup(c => c.To, c => c.From, StringComparer.Ordinal);
        var problems = new List<string>();

        foreach (var (source, path) in sources)
        {
            var last = source;
            foreach (var next in path)
            {
                if (!called.Contains((last, next)))
                    problems.Add($"{source}: {last} does not call {next}");
                last = next;
            }

            if (!asking.Contains(last))
                problems.Add($"{last}: does not ask FeatureMembership");
        }

        var handed = sites.Where(s => s.Value.HandedBy is not null).ToDictionary(s => s.Key, s => s.Value.HandedBy!, StringComparer.Ordinal);
        foreach (var (method, by) in between)
            handed.Add(method, by);
        bool Asked(string method) => asking.Contains(method) || handed.ContainsKey(method)
            || sources.Keys.Any(s => called.Contains((method, s)))
            || (sites.TryGetValue(method, out var site) && site.HandsTo is not null);
        foreach (var (method, by) in handed)
        {
            var found = callers[method].Distinct(StringComparer.Ordinal).ToList();
            problems.AddRange(found.Except(by).Select(c => $"{method}: {c} calls it and is not listed"));
            problems.AddRange(by.Except(found).Select(c => $"{method}: {c} is listed and does not call it"));
            problems.AddRange(by.Where(c => !Asked(c)).Select(c => $"{method}: {c} hands it repositories and does not ask FeatureMembership"));
        }

        foreach (var (method, site) in sites.Where(s => s.Value.Mark is Mark.Members or Mark.Classified && s.Value.HandedBy is null))
        {
            if (site.HandsTo is { } receiver)
            {
                if (!called.Contains((method, receiver)))
                    problems.Add($"{method}: does not call {receiver}");
                if (!asking.Contains(receiver) && !sources.Keys.Any(s => called.Contains((receiver, s))))
                    problems.Add($"{receiver}: does not ask FeatureMembership");
                continue;
            }

            if (site.Via is { } via && !sources.ContainsKey(via))
                problems.Add($"{method}: {via} is not a listed source");
            foreach (var body in calls.Where(c => c.From == method).GroupBy(c => c.Caller).Select(g => g.ToList()))
            {
                var folder = body.FindIndex(c => c.Folder);
                var question = body.FindIndex(c => site.Via is null ? c.Asks : c.To == site.Via);
                if (folder < 0)
                    continue;
                if (question < 0)
                    problems.Add(site.Via is null ? $"{method}: does not ask FeatureMembership" : $"{method}: does not call {site.Via}");
                else if (question > folder)
                    problems.Add($"{method}: asks for the folder before {site.Via ?? nameof(FeatureMembership)}");
            }
        }

        return problems;
    }

    private static bool IsFolderCall(MethodBase callee) =>
        callee.Name is nameof(IWorkspaceContextPathResolver.GetWorkerArgsAsync) or "ResolveWorkerPathArgsAsync";

    /// <summary>"Type.Method" as written in the source, with how often it asks for the folder of a context.</summary>
    private static Dictionary<string, int> FindSites(Assembly assembly) =>
        IlCallScanner.Calls(assembly)
            .Where(c => IsFolderCall(c.Callee))
            .GroupBy(c => SourceMethod(c.Caller), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    private static HashSet<string> FindAskingMethods(Assembly assembly) =>
        IlCallScanner.Calls(assembly).Where(c => c.Callee.DeclaringType == typeof(FeatureMembership))
            .Select(c => SourceMethod(c.Caller)).ToHashSet(StringComparer.Ordinal);

    /// <summary>A lambda, a local function and an async method are compiled under names that hold the method they were written in.</summary>
    private static string SourceMethod(MethodBase method)
    {
        var name = method.Name;
        var owner = method.DeclaringType!;
        while (owner.DeclaringType is { } outer)
        {
            name = $"{owner.Name} {name}";
            owner = outer;
        }

        var written = Regex.Match(name, @"<(\w+)>");
        return $"{owner.Name}.{(written.Success ? written.Groups[1].Value : method.Name)}";
    }
}

/// <summary>Synthetic code the scan must report.</summary>
internal static class SampleFolderReader
{
    public static Task<WorkerWorkspaceArgs> Plain(IWorkspaceContextPathResolver resolver) => resolver.GetWorkerArgsAsync(default);

    public static async Task<int> InAsync(IWorkspaceContextPathResolver resolver, GrayMoon.App.Data.AppDbContext db)
    {
        await resolver.GetWorkerArgsAsync(default);
        await resolver.GetWorkerArgsAsync(default);
        return FeatureMembership.Members(db, default).Count();
    }

    public static async Task<WorkerWorkspaceArgs> AskedInTime(IWorkspaceContextPathResolver resolver, GrayMoon.App.Data.AppDbContext db)
    {
        _ = FeatureMembership.Members(db, default).Count();
        return await resolver.GetWorkerArgsAsync(default);
    }

    public static async Task<WorkerWorkspaceArgs> AskedByHelper(IWorkspaceContextPathResolver resolver, GrayMoon.App.Data.AppDbContext db)
    {
        await Helper(db);
        _ = Plain(resolver);
        return await resolver.GetWorkerArgsAsync(default);
    }

    public static Task<int> Helper(GrayMoon.App.Data.AppDbContext db) => Task.FromResult(FeatureMembership.Members(db, default).Count());

    public static Task<int> Other(GrayMoon.App.Data.AppDbContext db) => Helper(db);

    public static Task<WorkerWorkspaceArgs> Handed(IWorkspaceContextPathResolver resolver) => resolver.GetWorkerArgsAsync(default);

    public static Task HandsWithoutAsking(IWorkspaceContextPathResolver resolver) => Handed(resolver);

    public static Task HandsAfterAsking(IWorkspaceContextPathResolver resolver, GrayMoon.App.Data.AppDbContext db)
    {
        _ = FeatureMembership.Members(db, default).Count();
        return Handed(resolver);
    }

    public static Func<Task> InLambda(IWorkspaceContextPathResolver resolver) => async () => await resolver.GetWorkerArgsAsync(default);

    public static Task<string> Root(IWorkspaceContextPathResolver resolver) => resolver.GetContextRootAsync(default);
}
