using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.Pages;

namespace GrayMoon.App.Tests;

/// <summary>
/// Regression tests for the page-job findings of the 2026-11-10 review on the Repositories, Actions and
/// Git Changes pages: reload applies on the dispatcher (4), the sync hub attaches after the load (5), a job
/// uses the context it was queued with (13), and the sync status dictionary is written on the dispatcher (14).
/// </summary>
public sealed class WorkspacePageJobDisciplineTests
{
    private static readonly Regex CaptureLine = new(@"^var \w+ = RequireSelectedContextId\(\);$", RegexOptions.Compiled);

    /// <summary>
    /// Uses of <c>RequireSelectedContextId()</c> that are not a capture into a local. Each one runs on the
    /// dispatcher before the first <c>await</c> of its event handler, so it reads the context the user acted in.
    /// A read after an <c>await</c> does not belong here: capture it at the top of the method. File name, trimmed line.
    /// </summary>
    private static readonly (string File, string Line)[] AllowedDirectUses =
    [
        ("WorkspaceGitChanges.Ai.cs", "RequireSelectedContextId(),"),
        ("WorkspaceRepositories.Update.cs", "RequireSelectedContextId(),"),
    ];

    [Theory]
    [InlineData(false, 3, 3, true)]
    [InlineData(true, 3, 3, false)]
    [InlineData(false, 3, 4, false)]
    public void Apply_guard_drops_a_result_for_a_disposed_page_or_a_switched_context(
        bool disposed, int capturedGeneration, int currentGeneration, bool expected)
    {
        Assert.Equal(expected, PageStateApplyGuard.ShouldApply(disposed, capturedGeneration, currentGeneration));
    }

    [Fact]
    public void Hub_attaches_on_a_later_render_once_the_data_is_loaded()
    {
        // First render: OnInitializedAsync is still awaiting the load.
        Assert.False(PageRealtimeGate.ShouldAttachHub(hubAttached: false, dataLoaded: false, disposed: false));
        // A later render (firstRender is false by then) with the data present must attach.
        Assert.True(PageRealtimeGate.ShouldAttachHub(hubAttached: false, dataLoaded: true, disposed: false));
        // Never twice, never after dispose.
        Assert.False(PageRealtimeGate.ShouldAttachHub(hubAttached: true, dataLoaded: true, disposed: false));
        Assert.False(PageRealtimeGate.ShouldAttachHub(hubAttached: false, dataLoaded: true, disposed: true));
    }

    [Fact]
    public void Background_refresh_starts_once_after_the_rows_are_loaded()
    {
        Assert.False(PageRealtimeGate.ShouldStartOnce(alreadyStarted: false, isLoading: true, hasRows: false, disposed: false));
        Assert.True(PageRealtimeGate.ShouldStartOnce(alreadyStarted: false, isLoading: false, hasRows: true, disposed: false));
        Assert.False(PageRealtimeGate.ShouldStartOnce(alreadyStarted: true, isLoading: false, hasRows: true, disposed: false));
        Assert.False(PageRealtimeGate.ShouldStartOnce(alreadyStarted: false, isLoading: false, hasRows: true, disposed: true));
    }

    [Fact]
    public void Pages_do_not_gate_the_hub_on_first_render()
    {
        var actions = ReadPage("WorkspaceActions.razor.cs");
        var realtime = ReadPage("WorkspaceRepositories.Realtime.cs");

        Assert.Contains("PageRealtimeGate.ShouldAttachHub(", actions);
        Assert.Contains("PageRealtimeGate.ShouldAttachHub(", realtime);
        Assert.DoesNotContain("if (!firstRender) return;", actions);
        Assert.DoesNotContain("firstRender && workspace != null", realtime);
    }

    [Fact]
    public void Job_context_is_captured_when_the_job_is_queued()
    {
        var offenders = new List<string>();
        var captures = 0;
        foreach (var file in PageFiles("WorkspaceRepositories*.cs").Concat(PageFiles("WorkspaceGitChanges*.cs")))
        {
            var name = Path.GetFileName(file);
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (!line.Contains("RequireSelectedContextId()", StringComparison.Ordinal))
                    continue;
                if (line.StartsWith("private WorkspaceFeatureContextId RequireSelectedContextId()", StringComparison.Ordinal))
                    continue;
                if (CaptureLine.IsMatch(line))
                {
                    captures++;
                    continue;
                }
                if (AllowedDirectUses.Contains((name, line)))
                    continue;
                offenders.Add($"{name}:{i + 1}: {line}");
            }
        }

        Assert.True(captures > 0, "The scan found no context captures at all; it is broken.");
        Assert.True(offenders.Count == 0,
            "RequireSelectedContextId() must be captured into a local before the job is queued, not read inside the job:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void Sync_status_is_written_on_the_dispatcher()
    {
        var sync = ReadPage("WorkspaceRepositories.Sync.cs");
        Assert.Contains("setRepoSyncStatus: (repoId, status) => SafeInvoke(", sync);
    }

    [Fact]
    public void Reload_loads_off_the_dispatcher_and_applies_on_it()
    {
        var loading = ReadPage("WorkspaceRepositories.Loading.cs");
        var load = MethodBody(loading, "LoadWorkspaceReloadSnapshotAsync()");
        foreach (var write in new[] { "workspace =", "_headerState =", "prByRepositoryId =", "repoSyncStatus =", "BuildSlots(", "_linkByRepoId.", "totalCount =", "SetPageError(" })
            Assert.DoesNotContain(write, load);

        var refresh = MethodBody(loading, "private async Task RefreshFromSync()");
        Assert.Contains("await InvokeAsync(() => ApplyWorkspaceReloadSnapshotAsync(snapshot));", refresh);
        foreach (var write in new[] { "workspace =", "BuildSlots(", "repoSyncStatus =" })
            Assert.DoesNotContain(write, refresh);

        var apply = MethodBody(loading, "ApplyWorkspaceReloadSnapshotAsync(WorkspaceReloadSnapshot snapshot)");
        Assert.StartsWith("if (!PageStateApplyGuard.ShouldApply(_disposed, snapshot.ContextGeneration, _contextGeneration))", apply.TrimStart('{', '\r', '\n', ' '));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    // First load and context switch never ask to keep the rows.
    [InlineData(false, true, false, false)]
    // Nothing on screen yet, or a clearing reload already blanked the grid.
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void Search_reload_keeps_the_rows_only_on_a_loaded_grid(
        bool requested, bool hasLoadedOnce, bool isLoading, bool expected)
    {
        Assert.Equal(expected, WorkspaceRepositories.ShouldKeepRowsWhileLoading(requested, hasLoadedOnce, isLoading));
    }

    [Theory]
    [InlineData(false, 5, 5, 2, 2, false, true)]
    // Superseded by a newer search, page gone, context switched, or a clearing reload began meanwhile.
    [InlineData(false, 5, 6, 2, 2, false, false)]
    [InlineData(true, 5, 5, 2, 2, false, false)]
    [InlineData(false, 5, 5, 2, 3, false, false)]
    [InlineData(false, 5, 5, 2, 2, true, false)]
    public void Search_result_replaces_the_rows_only_when_it_is_still_current(
        bool disposed, int queryGeneration, int currentQueryGeneration,
        int contextGeneration, int currentContextGeneration, bool isLoading, bool expected)
    {
        Assert.Equal(expected, WorkspaceRepositories.ShouldApplyKeptReload(
            disposed, queryGeneration, currentQueryGeneration, contextGeneration, currentContextGeneration, isLoading));
    }

    /// <summary>
    /// A search edit used to clear the grid and raise the loading flag before its queries ran, so any render in
    /// between dropped the whole table and the "N repositories" count, then drew them again (flicker).
    /// </summary>
    [Fact]
    public void Search_reload_does_not_blank_the_grid_while_its_queries_run()
    {
        var search = ReadPage("WorkspaceRepositories.Search.cs");
        Assert.Contains("ResetAndLoadFromTopAsync(restoreScroll: false, keepRowsWhileLoading: true)", search);

        var reset = MethodBody(ReadPage("WorkspaceRepositories.Loading.cs"), "private async Task ResetAndLoadFromTopAsync(");
        var keptStart = reset.IndexOf("var newHeaderState =", StringComparison.Ordinal);
        var guard = reset.IndexOf("if (!ShouldApplyKeptReload(", StringComparison.Ordinal);
        Assert.True(keptStart >= 0 && guard > keptStart, "The kept-rows branch or its apply guard was not found.");

        // Between the first query and the guard nothing the markup reads may change.
        var whileLoading = reset[keptStart..guard];
        foreach (var write in new[] { "ClearGridState(", "isInitialLoading =", "totalCount =", "_headerState =", "BuildSlots(", "_appliedSearch =", "ApplyItemsFromDtos(" })
            Assert.DoesNotContain(write, whileLoading);

        // The count text and the empty-state rows follow the search that was applied, not the one being typed.
        var state = ReadPage("WorkspaceRepositories.State.cs");
        Assert.Contains("private bool HasSearchFilter => !string.IsNullOrWhiteSpace(_appliedSearch);", state);
    }

    /// <summary>The text from the method's opening brace to its matching closing brace.</summary>
    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method '{signature}' was not found.");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
                return source[open..(i + 1)];
        }
        throw new InvalidOperationException($"Method '{signature}' has no closing brace.");
    }

    /// <summary>
    /// Coordinator contract step 8.6: every Git Changes page job names its intent, and the helper locks the context
    /// captured when the job is queued (structural only for an intent that writes shared rows), not the whole Workspace.
    /// </summary>
    [Fact]
    public void Git_Changes_page_jobs_lock_the_queued_context_with_a_named_intent()
    {
        var helper = ReadPage("WorkspaceGitChanges.JobHelper.cs");
        Assert.Contains("StartPageJobFor(PageJobKey, lockedContextId, label, descriptor, work, options);", helper);
        Assert.Contains("JobService.StartWorkspaceJob(jobKey, label, descriptor, scope,", helper);
        Assert.Contains("OperationScope.Context(WorkspaceId, lockedContextId)", helper);
        Assert.DoesNotContain("JobService.StartJob(PageJobKey,", helper);

        var calls = PageFiles("WorkspaceGitChanges*.cs")
            .SelectMany(f => File.ReadAllLines(f).Select(l => (File: Path.GetFileName(f), Line: l.Trim())))
            .Where(x => x.Line.StartsWith("StartPageJob(", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(calls);
        Assert.All(calls, c => Assert.True(
            c.Line.Contains("OperationDescriptors.Changes", StringComparison.Ordinal)
            || c.Line == "StartPageJob(",
            c.File + ": " + c.Line));

        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesStage.Structural);
        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesUnstage.Structural);
        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesCommit.Structural);
        Assert.False(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesDiscard.Structural);
        Assert.True(GrayMoon.App.Services.Jobs.OperationDescriptors.ChangesCommitAndPush.Structural);
    }

    /// <summary>
    /// Issue 3: the Repositories Fetch jobs took the structural lock (their key was the bare path), so work in any other
    /// context, an AI operation included, refused them. Each now locks only the context captured when it is queued.
    /// </summary>
    [Theory]
    [InlineData("WorkspaceRepositories.Branches.cs", "private Task FetchSwitchBranchModalAsync()", "OperationDescriptors.RepositoriesFetchBranches")]
    [InlineData("WorkspaceRepositories.Branches.cs", "private async Task FetchCommonBranchesAcrossWorkspaceAsync()", "OperationDescriptors.RepositoriesFetchBranches")]
    [InlineData("WorkspaceRepositories.Sync.cs", "private Task FetchForIdsAsync(", "OperationDescriptors.RepositoriesFetch")]
    [InlineData("WorkspaceRepositories.Sync.cs", "private Task QuickFetchAsync()", "OperationDescriptors.RepositoriesFetch")]
    public void Repositories_fetch_jobs_lock_only_the_context_they_were_queued_for(string file, string signature, string descriptor)
    {
        var body = MethodBody(ReadPage(file), signature);

        Assert.Contains(descriptor + ", jobContextId,", body);
        Assert.DoesNotContain("StartPageJob(", body);
        Assert.DoesNotContain("JobService.StartJob(", body);
        // The context is captured before the first await, so a switch while links load cannot retarget the fetch.
        var capture = body.IndexOf("var jobContextId = RequireSelectedContextId();", StringComparison.Ordinal);
        var firstAwait = body.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(capture >= 0 && (firstAwait < 0 || capture < firstAwait), "The context must be captured before the first await.");

        var helper = ReadPage("WorkspaceRepositories.JobHelper.cs");
        Assert.Contains("JobService.StartWorkspaceJob(key, label, descriptor, OperationScope.Context(WorkspaceId, contextId), work);", helper);
    }

    /// <summary>
    /// Issue 16a: the Repositories context selector was disabled by a person's job in any context, and the actions by
    /// the Workspace-wide flag. The selector follows this page's own overlay job; the actions ask for the selected context.
    /// </summary>
    [Fact]
    public void Repositories_selector_follows_its_own_job_and_the_actions_ask_for_the_selected_context()
    {
        var state = ReadPage("WorkspaceRepositories.State.cs");
        Assert.Contains("private bool IsJobRunning => RepositoriesPageJobs.IsBusy(JobService, WorkspaceId, _selectedContextId, _isFeatureContext);", state);
        Assert.Contains("RepositoriesPageJobs.IsContextSelectorLocked(JobService, new Uri(NavigationManager.Uri))", state);

        var page = ReadPage("WorkspaceRepositories.razor");
        Assert.Contains("IsContextSelectorLocked=\"@IsOwnPageJobRunning\"", page);

        var header = File.ReadAllText(Path.Combine(PagesDirectory(), "..", "Shared", "WorkspaceRepositoriesHeader.razor"));
        Assert.Contains("Disabled=\"@IsContextSelectorLocked\">", header);
        Assert.DoesNotContain("Disabled=\"@(IsSyncing || IsUpdating || IsPushing)\">", header);
    }

    /// <summary>
    /// Issue 16b: Commit with "Generate commit message" wrote the message as the first step of the commit job, so the
    /// context lock was held for the whole AI CLI run. The message is now written first, with no lock.
    /// </summary>
    [Fact]
    public void Commit_writes_the_AI_message_before_it_starts_the_locked_job()
    {
        var multiRepo = ReadPage("WorkspaceGitChanges.MultiRepo.cs");
        var core = MethodBody(multiRepo, "private void CommitWorkspaceCoreAsync(");
        Assert.Contains("WorkspaceCommitMessageFirst.TryStart(", core);
        Assert.DoesNotContain("StartPageJob(", core);
        // The write still shows the loading overlay and its terminal.
        Assert.Contains("WorkspaceCommitMessageFirst.WithOverlayAsync(", core);

        var job = MethodBody(multiRepo, "private void StartCommitJob(");
        Assert.DoesNotContain("GenerateCommitMessage", job);
        Assert.Contains("messageWrittenForClick: messageWriter is not null", job);

        Assert.DoesNotContain("GenerateCommitMessageInJobAsync", ReadPage("WorkspaceGitChanges.Ai.cs"));
    }

    private static string ReadPage(string fileName) => File.ReadAllText(Path.Combine(PagesDirectory(), fileName));

    private static IEnumerable<string> PageFiles(string pattern) => Directory.EnumerateFiles(PagesDirectory(), pattern);

    private static string PagesDirectory([CallerFilePath] string thisFile = "")
    {
        // The build output can live outside the repository (--artifacts-path), so fall back to this source file's location.
        foreach (var origin in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(thisFile)! })
        {
            var dir = new DirectoryInfo(origin);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "GrayMoon.slnx")))
                dir = dir.Parent;
            if (dir != null)
                return Path.Combine(dir.FullName, "src", "GrayMoon.App", "Components", "Pages");
        }
        throw new InvalidOperationException("GrayMoon.slnx was not found above the test output or the test source.");
    }
}
