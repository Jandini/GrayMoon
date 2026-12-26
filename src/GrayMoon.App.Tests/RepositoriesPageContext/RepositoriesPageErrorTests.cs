using GrayMoon.App.Components.Modals;
using GrayMoon.App.Api.Endpoints;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>
/// A job ends when it ends, and the page can show another context by then. What it says belongs to the context it ran in: a
/// push that failed in the Workspace stood at the rows of a Feature, and a push that worked there took away its errors.
/// </summary>
public sealed class RepositoriesPageErrorTests
{
    private const string Failure = "It broke.";

    private static readonly OperationResult Worked = new(true);

    private sealed record Job(string Method, Func<RepositoriesPageFixture, object?[]> Arguments, Func<RepositoriesPageFixture, bool, RepositoriesPageFixture.HeldAnswer> Hold);

    /// <summary>Every job of the page that reports errors, with the operation it waits for. The operation fails or works.</summary>
    private static readonly Dictionary<string, Job> Jobs = new()
    {
        ["pull"] = Of<IWorkspaceSyncOperations>("CommitSyncAsync", p => [p.Ctx.RepositoryId], "PullAsync", Result),
        ["pull a level"] = Of<IWorkspaceSyncOperations>("CommitSyncLevelAsync", p => [Ids(p)], "PullLevelAsync", Result),
        ["undo push"] = Of<IWorkspaceSyncOperations>("OnUndoPushProceedAsync", _ => [true], "UndoPushAsync", Result),
        ["fetch"] = Of<IWorkspaceSyncOperations>("QuickFetchAsync", _ => [], "QuickFetchAsync", Result),
        ["fetch a level"] = Of<IWorkspaceSyncOperations>("FetchForIdsAsync", p => [Ids(p)], "QuickFetchAsync", Result),
        ["return a level"] = Of<IWorkspaceSyncOperations>("ReturnToDefaultLevelAsync", p => [Ids(p)], "ExecuteReturnToDefaultAsync", Result),
        ["return all"] = Of<IWorkspaceSyncOperations>("ExecuteReturnAllToDefaultAsync", p => [Ids(p), false, false], "ExecuteReturnToDefaultAsync", Result),
        ["return one"] = Of<IWorkspaceSyncOperations>("ReturnToDefaultSingleRepoAfterCheckAsync", p => [p.Ctx.RepositoryId, "graymoon-api", "feature/x"], "ExecuteReturnToDefaultAsync", Result),
        ["sync"] = Of<IWorkspaceSyncOperations>("SyncAsync", _ => [], "SyncAsync", (p, fails, _) => Task.FromResult<IReadOnlyDictionary<int, RepoGitVersionInfo>>(
            new Dictionary<int, RepoGitVersionInfo> { [p.Ctx.RepositoryId] = new() { Version = "1.0.0", Branch = "feature/x", ErrorMessage = fails ? Failure : null } })),
        ["push"] = Of<IWorkspacePushOperations>("StartPushJob", p => [new HashSet<int>(Ids(p)), false, new HashSet<string>()], "PushAsync", Result),
        ["push one"] = Of<IWorkspacePushOperations>("PushSingleRepositoryWithUpstreamAsync", p => [p.Ctx.RepositoryId, "feature/x"], "PushSingleAsync", Result),
        ["update"] = Of<IWorkspaceUpdateOperations>("RunUpdateCoreAsync", _ => [], "UpdateAsync", Update),
        ["update and push"] = Of<IWorkspaceUpdateAndPushOperations>("StartUpdateAndPushJob", _ => ["Updating...", null, null, true, false], "ExecuteAsync", (p, fails, args) =>
        {
            var command = args.OfType<UpdateAndPushCommand>().Single();
            return Task.FromResult(fails
                ? new UpdateAndPushExecutionResult("run", p.Ctx.WorkspaceId, command.ContextId, UpdateAndPushStatus.PushFailed, "Push stopped.", Push: Said(p, true))
                : new UpdateAndPushExecutionResult("run", p.Ctx.WorkspaceId, command.ContextId, UpdateAndPushStatus.Completed, "", Update: DependencyUpdateRunResult.Ok(Ids(p).ToHashSet()), Push: Worked));
        }),
        ["prepare"] = Of<IWorkspacePreparationOperations>("HandlePrepareWorkspaceAsync", p => [new PrepareWorkspaceRequest("next", "main", false, true, false, false, p.Selected)], "PrepareAsync", (p, fails, args) =>
        {
            // The first of the two callbacks is about a repository.
            if (fails)
                args.OfType<Action<int, string>>().First()(p.Ctx.RepositoryId, Failure);
            return Task.FromResult(new PrepareWorkspaceResult(!fails, new Dictionary<int, string>(), DependencyUpdateRunResult.Ok(Ids(p).ToHashSet())));
        }),
        ["file versions"] = Of<IWorkspaceFileOperations>("OnUpdateFilesClickAsync", _ => [], "UpdateVersionsAsync", Files),
        ["file versions of one"] = Of<IWorkspaceFileOperations>("UpdateSingleRepositoryFileVersionsAsync", p => [p.Ctx.RepositoryId], "UpdateVersionsAsync", Files),
        ["commit file versions"] = Of<IWorkspaceFileOperations>("CommitFileVersionUpdateAsync", p => [p.Ctx.RepositoryId, true], "UpdateVersionsAsync", Files),
    };

    public static TheoryData<string> AllJobs => new(Jobs.Keys);

    private static List<int> Ids(RepositoriesPageFixture page) => [page.Ctx.RepositoryId];

    private static OperationResult Said(RepositoriesPageFixture page, bool fails) =>
        fails ? new OperationResult(false, Failure, new Dictionary<int, string> { [page.Ctx.RepositoryId] = Failure }) : Worked;

    private static object Result(RepositoriesPageFixture page, bool fails, object?[] args) => Task.FromResult(Said(page, fails));

    private static object Update(RepositoriesPageFixture page, bool fails, object?[] args)
    {
        // Afterwards by its result, and meanwhile by its callbacks: about a repository and about a level.
        if (fails)
            foreach (var report in args.OfType<Action<int, string>>())
                report(page.Ctx.RepositoryId, Failure);
        return Task.FromResult(new DependencyUpdateRunResult(!fails, Ids(page).ToHashSet()));
    }

    private static object Files(RepositoriesPageFixture page, bool fails, object?[] args) =>
        Task.FromResult(new WorkspaceFileVersionUpdateResult(1, 0, fails ? Failure : null, []));

    private static Job Of<T>(string method, Func<RepositoriesPageFixture, object?[]> arguments, string operation, Func<RepositoriesPageFixture, bool, object?[], object> answer) where T : class =>
        new(method, arguments, (page, fails) =>
        {
            var held = new RepositoriesPageFixture.HeldAnswer();
            page.Of<T>().Answers[operation] = args => WhenReleased(new Func<object>(() => answer(page, fails, args)), held, (dynamic)answer(page, false, args));
            return held;
        });

    /// <summary>The operation reports and answers when it is let go, as one that takes a while.</summary>
    private static Task<TAnswer> WhenReleased<TAnswer>(Func<object> answer, RepositoriesPageFixture.HeldAnswer held, Task<TAnswer> shape)
    {
        held.Take();
        return Later();

        async Task<TAnswer> Later()
        {
            await held.Released;
            return await (Task<TAnswer>)answer();
        }
    }

    private static async Task RunAsync(RepositoriesPageFixture page, Job job, bool fails, Func<Task>? meanwhile = null)
    {
        if (job.Method == "OnUndoPushProceedAsync")
            await page.CallAsync("OnUndoPushClickAsync");
        var held = job.Hold(page, fails);
        await page.CallAsync(job.Method, job.Arguments(page));
        await page.UntilAsync(() => held.IsAsked, job.Method + " runs");
        if (meanwhile is not null)
            await meanwhile();
        held.Release();
        await page.UntilIdleAsync();
    }

    [Theory]
    [MemberData(nameof(AllJobs))]
    public async Task What_a_job_reports_stands_in_the_context_it_ran_in(string name)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();

        await RunAsync(page, Jobs[name], fails: true, () => page.SelectAsync(page.Feature));

        Assert.Equal("", page.Errors);

        await page.SelectAsync(page.Workspace);

        Assert.Contains(Failure, page.Errors);

        // Coming back shows it again, as often as somebody comes.
        await page.SelectAsync(page.Feature);
        Assert.Equal("", page.Errors);
        await page.SelectAsync(page.Workspace);
        Assert.Contains(Failure, page.Errors);
    }

    /// <summary>
    /// What a person confirmed in the branch, Prepare or merge dialog, ended where nobody sees the rows. After the page was
    /// left it was only in the log.
    /// </summary>
    [Theory]
    [InlineData("return one", true, true)]
    [InlineData("return one", false, true)]
    [InlineData("return one", true, false)]
    [InlineData("return a level", true, true)]
    [InlineData("return a level", false, true)]
    [InlineData("return a level", true, false)]
    [InlineData("return all", true, true)]
    [InlineData("return all", false, true)]
    [InlineData("return all", true, false)]
    [InlineData("pull", true, true)]
    [InlineData("pull", false, true)]
    [InlineData("pull", true, false)]
    [InlineData("pull a level", true, true)]
    [InlineData("pull a level", false, true)]
    [InlineData("undo push", true, true)]
    [InlineData("undo push", false, true)]
    [InlineData("undo push", true, false)]
    [InlineData("prepare", true, true)]
    [InlineData("prepare", false, true)]
    [InlineData("prepare", true, false)]
    public async Task What_a_dialog_confirmed_and_failed_is_said_where_the_person_is(string name, bool isPageLeft, bool fails)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();

        await RunAsync(page, Jobs[name], fails, () => isPageLeft ? page.LeaveAsync() : page.SelectAsync(page.Feature));

        if (!fails)
        {
            Assert.Empty(page.CornerTexts);
            return;
        }

        await page.UntilAsync(() => page.CornerTexts.Count > 0, "the failure is said");
        Assert.EndsWith("graymoon-api: " + Failure, Assert.Single(page.CornerTexts));
        var about = Assert.Single(page.Get<GrayMoon.App.Services.Ui.MessageCornerService>().Results).Text;
        Assert.StartsWith(name switch { "prepare" => "next in Workspace ", "return one" => "feature/x in Workspace ", _ => "Workspace " }, about);
    }

    /// <summary>The operation ends in an error instead of an answer.</summary>
    [Theory]
    [InlineData("return a level", "ExecuteReturnToDefaultAsync")]
    [InlineData("return all", "ExecuteReturnToDefaultAsync")]
    [InlineData("pull", "PullAsync")]
    [InlineData("pull a level", "PullLevelAsync")]
    [InlineData("undo push", "UndoPushAsync")]
    public async Task What_a_click_confirmed_and_broke_after_the_page_was_left_is_said_in_the_corner(string name, string operation)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var held = new RepositoriesPageFixture.HeldAnswer();
        page.Syncs.Answers[operation] = _ => BreakAsync();

        if (name == "undo push")
            await page.CallAsync("OnUndoPushClickAsync");
        await page.CallAsync(Jobs[name].Method, Jobs[name].Arguments(page));
        await page.UntilAsync(() => held.IsAsked, name + " runs");
        await page.LeaveAsync();
        held.Release();
        await page.UntilIdleAsync();

        await page.UntilAsync(() => page.CornerTexts.Count > 0, "the failure is said");
        Assert.Single(page.CornerTexts);

        async Task<OperationResult> BreakAsync()
        {
            held.Take();
            await held.Released;
            throw new IOException("The pipe broke.");
        }
    }

    /// <summary>The page went on showing the outgoing commits, and nobody said that they are not there any more.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_cannot_be_read_again_after_undo_push_is_said_beside_what_was_done(bool fails)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        page.Syncs.Answers["UndoPushAsync"] = _ =>
        {
            page.Reads.Answers["GetIndexAsync"] = _ => Task.FromException<IReadOnlyList<GrayMoon.App.Services.Queries.WorkspaceRepositoryLinkIndexEntry>>(new IOException("disk is full"));
            return Task.FromResult(Said(page, fails));
        };

        await page.CallAsync("OnUndoPushClickAsync");
        await page.CallAsync("OnUndoPushProceedAsync", true);
        await page.UntilIdleAsync();
        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "it is said");

        Assert.Equal(fails ? "The repositories could not be read again." : "The push was undone. The repositories could not be read again.",
            Assert.Single(page.Toasts.Toasts).Message);
        Assert.Equal(fails, page.Errors.Contains(Failure));
        Assert.DoesNotContain("Undo Push Failed", page.Errors);
    }

    /// <summary>The page that is left shows nothing any more, so that it could not be read again is of no use to anyone.</summary>
    [Fact]
    public async Task What_a_page_that_was_left_could_not_read_again_after_undo_push_is_not_said()
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var held = new RepositoriesPageFixture.HeldAnswer();
        page.Syncs.Answers["UndoPushAsync"] = _ =>
        {
            page.Reads.Answers["GetIndexAsync"] = _ => BreakAsync();
            return Task.FromResult(OperationResult.Ok());
        };
        await page.CallAsync("OnUndoPushClickAsync");
        await page.CallAsync("OnUndoPushProceedAsync", true);
        await page.UntilAsync(() => held.IsAsked, "the repositories are read again");

        await page.LeaveAsync();
        held.Release();
        await page.UntilIdleAsync();

        Assert.Empty(page.CornerTexts);
        Assert.Empty(page.Toasts.Toasts);

        async Task<IReadOnlyList<GrayMoon.App.Services.Queries.WorkspaceRepositoryLinkIndexEntry>> BreakAsync()
        {
            held.Take();
            await held.Released;
            throw new IOException("disk is full");
        }
    }

    /// <summary>One repository was not returned, and of another one a branch is still there. Each is said once.</summary>
    [Theory]
    [InlineData("return a level", true)]
    [InlineData("return a level", false)]
    [InlineData("return all", true)]
    [InlineData("return all", false)]
    public async Task The_warnings_of_a_return_that_failed_in_part_are_said_beside_its_failures(string name, bool isPageLeft)
    {
        const string Warning = "graymoon-web: the branch is still there.";
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var held = new RepositoriesPageFixture.HeldAnswer();
        page.Syncs.Answers["ExecuteReturnToDefaultAsync"] = _ => ReturnAsync();

        await page.CallAsync(Jobs[name].Method, Jobs[name].Arguments(page));
        await page.UntilAsync(() => held.IsAsked, name + " runs");
        if (isPageLeft)
            await page.LeaveAsync();
        held.Release();
        await page.UntilIdleAsync();

        var said = page.Get<GrayMoon.App.Services.Ui.MessageCornerService>().Results.Select(r => (r.Severity, r.Lines.Single().ToString())).ToList();
        if (isPageLeft)
        {
            Assert.Equal([(GrayMoon.App.Services.Ui.MessageSeverity.Error, "graymoon-api: " + Failure), (GrayMoon.App.Services.Ui.MessageSeverity.Warning, Warning)], said);
            Assert.Empty(page.Toasts.Toasts);
            return;
        }

        Assert.Empty(said);
        Assert.Contains(Failure, page.Errors);
        Assert.Equal(Warning, Assert.Single(page.Toasts.Toasts).Message);

        async Task<OperationResult> ReturnAsync()
        {
            held.Take();
            await held.Released;
            return OperationResult.Fail("Return to default failed for one or more repositories.", new Dictionary<int, string> { [page.Ctx.RepositoryId] = Failure }) with
            {
                Warnings = [Warning], WarningSummary = Warning,
            };
        }
    }

    /// <summary>It worked, but a branch is still there, or something beside it was not done. A toast of the page is gone with the page.</summary>
    [Theory]
    [InlineData("return one", "page left")]
    [InlineData("return one", "other context")]
    [InlineData("return one", "stays")]
    [InlineData("return a level", "page left")]
    [InlineData("return a level", "other context")]
    [InlineData("return a level", "stays")]
    [InlineData("return all", "page left")]
    [InlineData("return all", "other context")]
    [InlineData("return all", "stays")]
    [InlineData("switch a read only one", "page left")]
    [InlineData("switch a read only one", "stays")]
    [InlineData("checkout", "page left")]
    [InlineData("checkout", "other context")]
    [InlineData("checkout", "stays")]
    [InlineData("create everywhere", "page left")]
    [InlineData("create everywhere", "stays")]
    [InlineData("create one", "page left")]
    [InlineData("create one", "stays")]
    [InlineData("pull", "page left")]
    [InlineData("pull", "stays")]
    public async Task Warnings_of_what_worked_are_said_where_the_person_is(string name, string meanwhile)
    {
        const string Warning = "graymoon-api: the branch is still there.";
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var held = new RepositoriesPageFixture.HeldAnswer();
        foreach (var operation in new[] { "ExecuteReturnToDefaultAsync", "PullAsync" })
            page.Syncs.Answers[operation] = _ => LaterAsync(new OperationResult(true) { Warnings = [Warning], WarningSummary = Warning });
        var branches = page.Of<IWorkspaceBranchOperations>();
        branches.Answers["ReturnToDefaultAsync"] = _ => LaterAsync(BranchHttpOutcome.Ok(new ReturnToDefaultApiResult(true, Warning)));
        branches.Answers["CheckoutAsync"] = _ => LaterAsync(BranchHttpOutcome.Ok(new CheckoutBranchApiResult(true, null) { Warning = Warning }));
        branches.Answers["CreateBranchAsync"] = _ => LaterAsync(BranchHttpOutcome.Ok(new CreateBranchApiResult { Success = true, AlreadyExisted = true }));
        page.Ctx.WorkerBridge.RespondAsync("CreateBranch", (_, _) => LaterAsync(new GrayMoon.Abstractions.Worker.WorkerCommandResponse(true, new { success = true, alreadyExisted = true, branch = "next", currentBranch = "next" }, null)));

        var (method, arguments) = name switch
        {
            "switch a read only one" => ("SwitchReadOnlyRepositoryToDefaultAsync", [page.Ctx.RepositoryId, "feature/x", "main"]),
            "checkout" => ("CheckoutBranchAsync", [(page.Ctx.RepositoryId, "next", false, page.Selected)]),
            "create everywhere" => ("CreateBranchesAsync", [("next", "main", false, page.Selected)]),
            "create one" => ("CreateSingleBranchAsync", [(page.Ctx.RepositoryId, (string?)"graymoon-api", "next", "main", false, page.Selected)]),
            _ => (Jobs[name].Method, Jobs[name].Arguments(page)),
        };
        await page.CallAsync(method, arguments);
        await page.UntilAsync(() => held.IsAsked, name + " runs");
        await (meanwhile switch { "page left" => page.LeaveAsync(), "other context" => page.SelectAsync(page.Feature), _ => Task.CompletedTask });
        held.Release();
        await page.UntilIdleAsync();

        if (meanwhile == "stays")
        {
            await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the warning is said");
            Assert.Empty(page.CornerTexts);
            return;
        }

        await page.UntilAsync(() => page.CornerTexts.Count > 0, "the warning is said");
        var said = Assert.Single(page.Get<GrayMoon.App.Services.Ui.MessageCornerService>().Results);
        Assert.Equal(GrayMoon.App.Services.Ui.MessageSeverity.Warning, said.Severity);
        Assert.Contains("Workspace ", said.Text);
        Assert.Contains(name.StartsWith("create", StringComparison.Ordinal) ? "already exist" : "the branch is still there.", Assert.Single(said.Lines).ToString());
        Assert.Empty(page.Toasts.Toasts);

        async Task<T> LaterAsync<T>(T answer)
        {
            held.Take();
            await held.Released;
            return answer;
        }
    }

    /// <summary>The Worker refuses the branch, for one repository and for all of them.</summary>
    [Theory]
    [InlineData("CreateSingleBranchAsync", true)]
    [InlineData("CreateSingleBranchAsync", false)]
    [InlineData("CheckoutBranchAsync", true)]
    [InlineData("CheckoutBranchAsync", false)]
    [InlineData("CreateBranchesAsync", true)]
    [InlineData("CheckoutCommonBranchAcrossWorkspaceAsync", true)]
    public async Task A_branch_that_was_not_made_or_checked_out_is_said_where_the_person_is(string action, bool isPageLeft)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();
        var sent = new TaskCompletionSource();
        var released = new TaskCompletionSource();
        foreach (var command in new[] { "CreateBranch", "CheckoutBranch" })
            page.Ctx.WorkerBridge.RespondAsync(command, async (_, _) =>
            {
                sent.TrySetResult();
                await released.Task;
                return new GrayMoon.Abstractions.Worker.WorkerCommandResponse(false, null, Failure);
            });
        foreach (var operation in new[] { "CreateBranchAsync", "CheckoutAsync" })
            page.Of<IWorkspaceBranchOperations>().Answers[operation] = _ => RefuseAsync();

        await page.CallAsync(action, action switch
        {
            "CreateSingleBranchAsync" => (page.Ctx.RepositoryId, (string?)"graymoon-api", "next", "main", false, page.Selected),
            "CheckoutBranchAsync" => (page.Ctx.RepositoryId, "next", false, page.Selected),
            "CreateBranchesAsync" => ("next", "main", false, page.Selected),
            _ => (object)("next", false, page.Selected),
        });
        await page.UntilAsync(() => sent.Task.IsCompleted, "the Worker is asked");
        await (isPageLeft ? page.LeaveAsync() : page.SelectAsync(page.Feature));
        released.SetResult();
        await page.UntilIdleAsync();

        await page.UntilAsync(() => page.CornerTexts.Count > 0, "the failure is said");
        var said = Assert.Single(page.Get<GrayMoon.App.Services.Ui.MessageCornerService>().Results);
        Assert.StartsWith("next in Workspace ", said.Text);
        Assert.StartsWith("graymoon-api: ", said.Lines.Single().ToString());

        async Task<BranchHttpOutcome> RefuseAsync()
        {
            sent.TrySetResult();
            await released.Task;
            return new BranchHttpOutcome { StatusCode = 500, ProblemTitle = Failure };
        }
    }

    [Theory]
    [MemberData(nameof(AllJobs))]
    public async Task A_job_that_worked_takes_no_error_of_another_context_away(string name)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        await RunAsync(page, Jobs["push one"], fails: true);
        Assert.Contains(Failure, page.Errors);
        await page.SelectAsync(page.Workspace);

        await RunAsync(page, Jobs[name], fails: false, () => page.SelectAsync(page.Feature));

        Assert.Contains(Failure, page.Errors);
    }

    /// <summary>The question comes out of a job, over whatever the page shows then.</summary>
    [Theory]
    [InlineData(false, "Workspace: ")]
    [InlineData(true, "Feature other: ")]
    public async Task A_question_of_a_job_names_its_context(bool inFeature, string name)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        var (runsIn, shown) = inFeature ? (page.Feature, page.Workspace) : (page.Workspace, page.Feature);
        await page.OpenAsync(runsIn);
        var pushes = 0;
        var held = new RepositoriesPageFixture.HeldAnswer();
        page.Pushes.Answers["PushAsync"] = _ => ++pushes > 1 ? Task.FromResult(Worked) : FailAsync();

        await page.CallAsync("StartPushJob", new HashSet<int>(Ids(page)), true, new HashSet<string>());
        await page.UntilAsync(() => held.IsAsked, "the push runs");
        await page.SelectAsync(shown);
        held.Release();
        await page.UntilAsync(() => page.Dialogs.Contains("_confirmModal"), "the question");
        await page.UntilIdleAsync();

        var question = page.Field<object>("_confirmModal");
        Assert.StartsWith(name, (string)question.GetType().GetProperty("Message")!.GetValue(question)!);

        await page.CallAsync("OnConfirmModalYesAsync");
        await page.UntilIdleAsync();
        Assert.All(page.Mutations, m => Assert.Equal(runsIn, m.Context));
        Assert.Equal(2, page.Mutations.Count);

        async Task<OperationResult> FailAsync()
        {
            held.Take();
            await held.Released;
            throw new GrayMoon.App.Services.Orchestration.SynchronizedPushNotPossibleException(1);
        }
    }

    /// <summary>A click can be on its way while the page takes another context: the dialog that sent it was still open.</summary>
    [Theory]
    [InlineData("CreateBranchesAsync")]
    [InlineData("CheckoutCommonBranchAcrossWorkspaceAsync")]
    [InlineData("HandlePrepareWorkspaceAsync")]
    [InlineData("CreateSingleBranchAsync")]
    [InlineData("CheckoutBranchAsync")]
    [InlineData("ReturnToDefaultFromModalAsync")]
    public async Task An_answer_of_a_dialog_about_another_context_starts_nothing(string action)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync(page.Feature);
        WorkspaceFeatureContextId? answered = page.Workspace;

        await page.CallAsync(action, action switch
        {
            "CreateBranchesAsync" => ("next", "main", false, answered),
            "CheckoutCommonBranchAcrossWorkspaceAsync" => ("main", false, answered),
            "CreateSingleBranchAsync" => (page.Ctx.RepositoryId, (string?)"graymoon-api", "next", "main", false, answered),
            "CheckoutBranchAsync" => (page.Ctx.RepositoryId, "main", false, answered),
            "ReturnToDefaultFromModalAsync" => (page.Ctx.RepositoryId, (string?)"graymoon-api", "other", "main", answered),
            _ => new PrepareWorkspaceRequest("next", "main", false, true, true, false, answered),
        });
        await page.UntilIdleAsync();

        Assert.Empty(page.Mutations);
        Assert.Contains("Nothing was started", Assert.Single(page.Toasts.Toasts).Message);
    }

    [Theory]
    [InlineData("OnUpdateProceedAsync")]
    [InlineData("OnUpdateAndPushProceedAsync")]
    [InlineData("OnLevelOnlyUpdateAndPushProceedAsync")]
    public async Task A_dialog_that_the_page_closed_starts_nothing(string action)
    {
        await using var page = await RepositoriesPageFixture.CreateAsync();
        await page.OpenAsync();

        await page.CallAsync(action, ((string?)null, true, false));
        await page.UntilIdleAsync();

        Assert.Empty(page.Mutations);
    }
}
