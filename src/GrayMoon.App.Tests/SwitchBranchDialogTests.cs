using System.Reflection;
using System.Runtime.CompilerServices;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchActivity;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>
/// The branch dialog of one repository shows what it read for this opening, and answers for the repository and the context of
/// the click. The consent to discard an external worktree has its own tests in DiscardConsentDialogTests.
/// </summary>
public sealed class SwitchBranchDialogTests
{
    private static readonly WorkspaceFeatureContextId A = new(4), B = new(5);

    public static TheoryData<string, string> LateReads
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var read in new[] { "open", "page job", "fetch", "occupancy" })
                foreach (var meanwhile in new[] { "opened again", "another repository", "another context" })
                    data.Add(read, meanwhile);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(LateReads))]
    public async Task Branches_that_were_read_for_an_earlier_opening_are_not_shown(string read, string meanwhile)
    {
        await using var rig = new Rig();
        var held = await rig.StartReadAsync(read);
        await rig.MoveOnAsync(meanwhile);
        var expected = rig.Shown;

        await held.EndAsync(rig);

        Assert.Equal(expected, rig.Shown);
        Assert.StartsWith("new-", Assert.Single(rig.Field<List<string>>("localBranches")));
        Assert.Equal("new", Assert.Single(rig.Field<IReadOnlyDictionary<string, BranchOccupancyBadge>>("_occupancy")).Key);
    }

    [Theory]
    [MemberData(nameof(LateReads))]
    public async Task A_read_of_an_earlier_opening_that_fails_says_nothing_in_this_one(string read, string meanwhile)
    {
        await using var rig = new Rig();
        var held = await rig.StartReadAsync(read);
        await rig.MoveOnAsync(meanwhile);
        var expected = rig.Shown;

        await held.FailAsync(rig);

        Assert.Equal(expected, rig.Shown);
        Assert.Null(rig.Field<string?>("errorMessage"));
    }

    /// <summary>Without the badges a branch looks free that another worktree holds, so the dialog says why they are missing.</summary>
    [Fact]
    public async Task A_repository_the_Feature_does_not_have_is_said_when_the_worktrees_cannot_be_read()
    {
        await using var rig = new Rig();
        var refusal = new RepositoryNotInFeatureException(A, "partial", "api", FeatureRepositoryMembership.Absent);
        rig.Occupancy.Answers["GetBadgesForRepositoryAsync"] = _ => Task.FromException<IReadOnlyDictionary<string, BranchOccupancyBadge>>(refusal);

        await rig.OpenAsync();

        Assert.Equal(refusal.Message, rig.Field<string?>("errorMessage"));
    }

    [Theory]
    [InlineData("open", "isLoading")]
    [InlineData("fetch", "isRefreshing")]
    public async Task An_opening_does_not_wait_for_a_read_of_an_earlier_one_and_is_not_ended_by_it(string read, string busy)
    {
        await using var rig = new Rig();
        var first = await rig.StartReadAsync(read);
        await rig.ShowAsync(rig.With(repositoryId: 0, visible: false));
        Held second;
        if (read == "open")
        {
            second = rig.HoldLists();
            second.Read = rig.ShowAsync(rig.With(repositoryId: 2));
        }
        else
        {
            await rig.ShowAsync(rig.With(repositoryId: 2));
            Assert.False(rig.Field<bool>(busy));
            second = rig.HoldFetch();
            second.Read = await rig.StartAsync("RefreshBranchesAsync");
        }

        await first.EndAsync(rig);
        Assert.True(rig.Field<bool>(busy));

        await second.EndAsync(rig);
        Assert.False(rig.Field<bool>(busy));
    }

    /// <summary>The branch that was selected for the former repository could be checked out in this one while its lists were read.</summary>
    [Fact]
    public async Task Another_repository_starts_without_the_branches_and_the_selection_of_the_former_one()
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        await rig.SetAsync("selectedBranch", "feature/of-the-first");
        var lists = rig.HoldLists();

        lists.Read = rig.ShowAsync(rig.With(repositoryId: 7));

        Assert.Empty(rig.Field<List<string>>("localBranches"));
        Assert.Empty(rig.Field<IReadOnlyDictionary<string, BranchOccupancyBadge>>("_occupancy"));
        await await rig.StartAsync("CheckoutAsync");
        Assert.Empty(rig.Answers);
        await lists.EndAsync(rig);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_page_hears_of_fetched_branches_also_when_the_dialog_is_gone(bool isGone)
    {
        await using var rig = new Rig();
        var fetch = await rig.StartReadAsync("fetch");
        if (isGone)
            await rig.ShowAsync(rig.With(repositoryId: 0, visible: false));

        await fetch.EndAsync(rig);

        Assert.Equal(1, rig.BranchChanges);
    }

    [Theory]
    [InlineData(true, "opened again")]
    [InlineData(false, "opened again")]
    [InlineData(true, "another repository")]
    [InlineData(false, "another repository")]
    public async Task The_answer_to_a_lock_reaches_only_the_opening_it_was_asked_in(bool isDone, string meanwhile)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var answer = new TaskCompletionSource<WorkspaceReferenceChangeResult>();
        rig.References.Answers["SetRepositoryAsync"] = _ => answer.Task;
        var click = await rig.StartAsync("ToggleReferenceAsync");
        await rig.MoveOnAsync(meanwhile);
        Assert.False(rig.Field<bool>("_referenceRunning"));

        answer.SetResult(new WorkspaceReferenceChangeResult { Success = isDone, Error = isDone ? null : "It has unpushed commits.", Warnings = ["A warning."] });
        await click;

        Assert.False(rig.Field<bool>("_reference"));
        Assert.Null(rig.Field<string?>("_referenceError"));
        Assert.Empty(rig.Field<IReadOnlyList<string>>("_referenceWarnings"));
    }

    [Theory]
    [InlineData("opened again", true)]
    [InlineData("another repository", false)]
    public async Task A_branch_that_was_deleted_leaves_the_list_of_its_repository_and_the_page_hears_of_it(string meanwhile, bool isReadAgain)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var deleted = new TaskCompletionSource<BranchHttpOutcome>();
        rig.Branches.Answers["DeleteBranchAsync"] = _ => deleted.Task;
        await rig.SetAsync("branchToDelete", "feature/a");
        var click = await rig.StartAsync("ProceedWithDeleteAsync");
        await rig.MoveOnAsync(meanwhile);
        Assert.False(rig.Field<bool>("isDeleting"));
        var reads = rig.ListReads;

        deleted.SetResult(BranchHttpOutcome.Ok(new DeleteBranchApiResult { Success = true }));
        await click;

        Assert.Equal((1, isReadAgain ? reads + 1 : reads), (rig.BranchChanges, rig.ListReads));
    }

    [Fact]
    public async Task A_deletion_that_failed_says_nothing_in_a_later_opening()
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var deleted = new TaskCompletionSource<BranchHttpOutcome>();
        rig.Branches.Answers["DeleteBranchAsync"] = _ => deleted.Task;
        await rig.SetAsync("branchToDelete", "feature/a");
        var click = await rig.StartAsync("ProceedWithDeleteAsync");
        await rig.MoveOnAsync("opened again");

        deleted.SetResult(BranchHttpOutcome.Ok(new DeleteBranchApiResult { Success = false, Error = "It is checked out." }));
        await click;

        Assert.Null(rig.Field<string?>("errorMessage"));
    }

    public static TheoryData<string, string, string> ConfirmedWork
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var work in new[] { "delete", "lock", "worktree" })
                foreach (var meanwhile in new[] { "closed", "another repository", "another context", "page left" })
                    foreach (var end in new[] { "refused", "fails", "done" })
                        data.Add(work, meanwhile, end);
            return data;
        }
    }

    /// <summary>The person confirmed it and went on. That it failed was only in the log.</summary>
    [Theory]
    [MemberData(nameof(ConfirmedWork))]
    public async Task Confirmed_work_that_fails_after_the_dialog_was_closed_is_said_in_the_corner(string work, string meanwhile, string end)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var (click, answer) = await rig.ConfirmAsync(work);
        await rig.GoOnAsync(meanwhile);

        answer(end);
        await click;

        if (end == "done")
        {
            Assert.Empty(rig.Corner.Results);
            return;
        }

        var said = Assert.Single(rig.Corner.Results);
        var (title, text, error) = work switch
        {
            "delete" => ("Branch was not deleted", "feature/a in Feature login", "An error occurred while deleting the branch."),
            "lock" => ("Repository was not locked", "Feature login", "The pipe broke."),
            _ => ("Worktree was not removed", "feature/old in Feature login", "An error occurred while removing the external worktree."),
        };
        Assert.Equal((title, text, "api", end == "refused" ? "It is in use." : error), (said.Title, said.Text, said.Lines.Single().Name, said.Lines.Single().Detail));
    }

    /// <summary>The branch of a removed worktree is deleted by the dialog itself, so it stays when the dialog is gone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_branch_that_was_to_go_with_its_worktree_and_stays_is_said_in_the_corner(bool isAskedFor)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var (click, answer) = await rig.ConfirmAsync("worktree", alsoBranch: isAskedFor);
        await rig.GoOnAsync("closed");

        answer("done");
        await click;

        Assert.Equal(isAskedFor ? ["Branch was not deleted feature/old in Feature login"] : [], rig.Corner.Results.Select(r => r.Title + " " + r.Text));
        Assert.Empty(rig.Branches.Named("DeleteBranchAsync"));
    }

    /// <summary>It was locked, but not everything went well. The open dialog says that too.</summary>
    [Fact]
    public async Task Warnings_of_a_lock_after_the_dialog_was_closed_are_said_in_the_corner()
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var answer = new TaskCompletionSource<WorkspaceReferenceChangeResult>();
        rig.References.Answers["SetRepositoryAsync"] = _ => answer.Task;
        var click = await rig.StartAsync("ToggleReferenceAsync");
        await rig.GoOnAsync("closed");

        answer.SetResult(new WorkspaceReferenceChangeResult { Success = true, Warnings = ["The definition was not written."] });
        await click;

        var said = Assert.Single(rig.Corner.Results);
        Assert.Equal((MessageSeverity.Warning, "Repository was locked with warnings", "api: The definition was not written."), (said.Severity, said.Title, said.Lines.Single().ToString()));
    }

    [Theory]
    [InlineData("closed", 0)]
    [InlineData("page left", 0)]
    [InlineData("opened again", 1)]
    public async Task Lists_are_read_again_only_for_a_dialog_that_is_there(string meanwhile, int expected)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var (click, answer) = await rig.ConfirmAsync("delete");
        await rig.GoOnAsync(meanwhile);
        var reads = rig.ListReads;

        answer("done");
        await click;

        Assert.Equal((expected, 1), (rig.ListReads - reads, rig.BranchChanges));
    }

    /// <summary>It is gone. What failed is only the look at what is left, in the dialog or on the page behind it.</summary>
    [Theory]
    [InlineData("delete", "lists", false)]
    [InlineData("delete", "page", false)]
    [InlineData("delete", "page", true)]
    [InlineData("worktree", "lists", false)]
    [InlineData("worktree", "page", false)]
    [InlineData("worktree", "page", true)]
    public async Task What_is_gone_is_not_said_to_be_there_because_it_could_not_be_read_again(string work, string broken, bool isClosed)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var (click, answer) = await rig.ConfirmAsync(work);
        if (isClosed)
            await rig.GoOnAsync("closed");
        if (broken == "page")
            rig.PageRead = () => throw new IOException("The pipe broke.");
        else
            rig.Branches.Answers["GetBranchesAsync"] = _ => Task.FromException<BranchHttpOutcome>(new IOException("The pipe broke."));

        answer("done");
        await click;

        var said = isClosed ? string.Join(" ", rig.Corner.Results.Select(r => r.Title + " " + string.Join(" ", r.Lines))) : rig.Field<string?>("errorMessage")!;
        Assert.Contains(work == "delete" ? "Branch 'feature/a' was deleted. " : "The worktree was removed. ", said);
        Assert.Contains("could not be read again", said);
        Assert.DoesNotContain("was not", said);
        if (isClosed)
            Assert.Equal(MessageSeverity.Warning, Assert.Single(rig.Corner.Results).Severity);
    }

    /// <summary>The branch is deleted only after a look at the lists. When that look fails the branch stays, and nobody said so.</summary>
    [Theory]
    [InlineData("cannot be read", "could not be read again")]
    [InlineData("throws", "could not be read again")]
    [InlineData("other worktree", "another worktree uses it")]
    [InlineData("already gone", null)]
    [InlineData("there", null)]
    public async Task A_branch_that_stays_after_its_worktree_was_removed_is_said_in_the_dialog(string lists, string? said)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        rig.Branches.Answers["DeleteBranchAsync"] = _ => Task.FromResult(BranchHttpOutcome.Ok(new DeleteBranchApiResult { Success = true }));
        var (click, answer) = await rig.ConfirmAsync("worktree", alsoBranch: true);
        rig.Branches.Answers["GetBranchesAsync"] = _ => lists switch
        {
            "cannot be read" => Task.FromResult(new BranchHttpOutcome { StatusCode = 503, ProblemTitle = "Busy." }),
            "throws" => Task.FromException<BranchHttpOutcome>(new IOException("The pipe broke.")),
            _ => Task.FromResult(BranchHttpOutcome.Ok(new BranchesResponse { LocalBranches = lists == "already gone" ? ["main"] : ["main", "feature/old"], CurrentBranch = "main", DefaultBranch = "main" })),
        };
        rig.Occupancy.Answers["GetBadgesForRepositoryAsync"] = _ => Task.FromResult<IReadOnlyDictionary<string, BranchOccupancyBadge>>(
            new Dictionary<string, BranchOccupancyBadge> { ["feature/old"] = new() { Kind = BranchOccupancyKind.Worktree, RequiresExternalCleanup = lists == "other worktree" } });

        answer("done");
        await click;

        if (said is null)
            Assert.Null(rig.Field<string?>("errorMessage"));
        else
            Assert.Contains(said, rig.Field<string?>("errorMessage"));
        Assert.Equal(lists == "there" ? 1 : 0, rig.Branches.Named("DeleteBranchAsync").Count());
        Assert.Empty(rig.Corner.Results);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("lock")]
    [InlineData("worktree")]
    public async Task Work_that_fails_in_the_open_dialog_is_said_there_only(string work)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var (click, answer) = await rig.ConfirmAsync(work);

        answer("refused");
        await click;

        Assert.Equal("It is in use.", rig.Field<string?>(work == "lock" ? "_referenceError" : "errorMessage"));
        Assert.Empty(rig.Corner.Results);
    }

    /// <summary>The opening and the question about a worktree are counted apart: the end of an old removal leaves both as they are.</summary>
    [Fact]
    public async Task The_end_of_a_removal_from_an_earlier_opening_leaves_the_question_of_this_one()
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        var removed = new TaskCompletionSource<OperationResult>();
        rig.Worktrees.Answers["RemoveExternalWorktreeAsync"] = _ => removed.Task;
        await rig.AskAboutWorktreeAsync("C:/first");
        var click = await rig.StartAsync("ProceedWithExternalWorktreeCleanupAsync");
        await rig.MoveOnAsync("opened again");
        Assert.False(rig.Field<bool>("isCleaningUpWorktree"));
        await rig.AskAboutWorktreeAsync("C:/second");
        await rig.SetAsync("_awaitingForceWorktreeCleanupConfirmation", true);

        removed.SetResult(OperationResult.Fail("Its uncommitted changes changed."));
        await click;

        Assert.Equal("C:/second", rig.Field<ExternalWorktreeCleanupPlan>("_worktreeCleanupPlan").WorktreePath);
        Assert.True(rig.Field<bool>("_awaitingForceWorktreeCleanupConfirmation"));
        Assert.Null(rig.Field<string?>("errorMessage"));
    }

    /// <summary>A new question about a worktree is not a new opening: the lists that are read meanwhile are still shown.</summary>
    [Fact]
    public async Task A_question_about_a_worktree_does_not_end_the_read_of_the_lists()
    {
        await using var rig = new Rig();
        var fetch = await rig.StartReadAsync("fetch");
        await rig.AskAboutWorktreeAsync("C:/wt");
        await fetch.EndAsync(rig);

        Assert.Equal(["old"], rig.Field<List<string>>("localBranches"));
        Assert.Equal("C:/wt", rig.Field<ExternalWorktreeCleanupPlan>("_worktreeCleanupPlan").WorktreePath);
    }

    /// <summary>The page forgets the repository when the dialog closes, and the dialog closes itself before some answers.</summary>
    [Theory]
    [InlineData("CheckoutAsync", "2|next|False")]
    [InlineData("CheckoutExistingBranchAsync", "2|existing|False")]
    [InlineData("ReturnToFeatureBranchAsync", "2|login|False")]
    [InlineData("CreateAsync", "2|api|created|__default__|False")]
    [InlineData("ProceedWithCreateAsync", "2|api|existing|main|False")]
    [InlineData("ReturnToDefaultAsync", "2|api|next|main")]
    public async Task An_answer_names_the_repository_and_the_context_of_the_click(string click, string expected)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        foreach (var (field, value) in new[] { ("selectedBranch", "next"), ("currentBranchLocal", "next"), ("defaultBranch", "main"), ("newBranchName", "created"), ("_pendingCreateName", "existing"), ("_pendingCreateBaseBranch", "main") })
            await rig.SetAsync(field, value);

        await await rig.StartAsync(click);

        Assert.Equal(expected + "|" + A, Assert.Single(rig.Answers));
        Assert.Equal(1, rig.Closings);
    }

    /// <summary>The page has started the work and closed the dialog; by then it can be open for another repository.</summary>
    [Theory]
    [InlineData("CreateAsync", "OnCreateBranch")]
    [InlineData("ProceedWithCreateAsync", "OnCreateBranch")]
    [InlineData("ReturnToDefaultAsync", "OnReturnToDefault")]
    public async Task The_end_of_an_answer_does_not_close_a_dialog_that_was_opened_meanwhile(string click, string callback)
    {
        await using var rig = new Rig();
        await rig.OpenAsync();
        foreach (var (field, value) in new[] { ("currentBranchLocal", "next"), ("defaultBranch", "main"), ("newBranchName", "created"), ("_pendingCreateName", "existing"), ("_pendingCreateBaseBranch", "main") })
            await rig.SetAsync(field, value);
        var page = new TaskCompletionSource();
        rig.Answering[callback] = page.Task;
        var answer = await rig.StartAsync(click);
        await rig.MoveOnAsync("another repository");

        page.SetResult();
        await answer;

        Assert.Equal(0, rig.Closings);
    }

    /// <summary>One read that is on its way: how it ends well, and how it fails.</summary>
    private sealed class Held(Func<Task> end, Func<Task> fail)
    {
        public Task? Read { get; set; }

        public async Task EndAsync(Rig rig) => await EndAsync(rig, end);

        public async Task FailAsync(Rig rig) => await EndAsync(rig, fail);

        private async Task EndAsync(Rig rig, Func<Task> how)
        {
            await rig.Page.Dispatcher.InvokeAsync(how);
            if (Read is not null)
                await Read;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly ServiceProvider _services;
        private readonly Created _created = new();
        private string _reads = "first";
        private Dictionary<string, object?> _parameters = [];

        public Rig()
        {
            Branches.Answers["GetBranchesAsync"] = args => { ListReads++; return Task.FromResult(Lists(_reads == "first" ? "first" : "new-" + args[2])); };
            Occupancy.Answers["GetBadgesForRepositoryAsync"] = _ => Task.FromResult(Badges(_reads));
            Worktrees.Answers["AnalyzeExternalWorktreeCleanupAsync"] = args =>
                Task.FromResult(new ExternalWorktreeCleanupPlan { Success = true, IsDirty = true, RequiresForce = true, WorktreePath = (string)args[2]!, WorkingTreeFingerprint = "reviewed" });
            var runner = Recorder<IWorkspaceOperationRunner>.Create();
            runner.Answers["IsBusy"] = _ => false;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IJSRuntime>(new MapBrowser());
            services.AddSingleton<IComponentActivator>(_created);
            services.AddSingleton(Branches.Service);
            services.AddSingleton(Occupancy.Service);
            services.AddSingleton(Worktrees.Service);
            services.AddSingleton(References.Service);
            services.AddSingleton(runner.Service);
            services.AddSingleton(Corner);
            var worker = new FakeWorkerBridge { IsWorkerConnected = true };
            services.AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), worker));
            services.AddSingleton<IWorkerBridge>(worker);
            _services = services.BuildServiceProvider();
            Page = new ComponentTestRenderer(_services);
        }

        public ComponentTestRenderer Page { get; }
        public Recorder<IWorkspaceBranchOperations> Branches { get; } = Recorder<IWorkspaceBranchOperations>.Create();
        public Recorder<IWorkspaceBranchOccupancyService> Occupancy { get; } = Recorder<IWorkspaceBranchOccupancyService>.Create();
        public Recorder<IWorkspaceExternalWorktreeOperations> Worktrees { get; } = Recorder<IWorkspaceExternalWorktreeOperations>.Create();
        public Recorder<IWorkspaceReferenceOperations> References { get; } = Recorder<IWorkspaceReferenceOperations>.Create();
        public GrayMoon.App.Services.Ui.MessageCornerService Corner { get; } = new();
        public List<string> Answers { get; } = [];
        public Dictionary<string, Task> Answering { get; } = [];
        public Action PageRead { get; set; } = () => { };
        public int BranchChanges { get; private set; }
        public int Closings { get; private set; }
        public int ListReads { get; private set; }
        private SwitchBranchModal Dialog => _created.All.OfType<SwitchBranchModal>().Single();

        /// <summary>What a person sees of the lists.</summary>
        public (string Branches, string Badges, string? Selected, bool, bool) Shown =>
            (string.Join(",", Field<List<string>>("localBranches")), string.Join(",", Field<IReadOnlyDictionary<string, BranchOccupancyBadge>>("_occupancy").Keys),
                Field<string?>("selectedBranch"), Field<bool>("isLoading"), Field<bool>("isRefreshing"));

        public Dictionary<string, object?> With(int repositoryId = 2, bool visible = true, WorkspaceFeatureContextId? context = null, bool busy = false) => new()
        {
            ["IsVisible"] = visible, ["IsBusy"] = busy, ["WorkspaceId"] = 1, ["RepositoryId"] = repositoryId, ["WorkspaceRepositoryId"] = repositoryId + 1,
            ["ViewingContextId"] = context ?? A, ["RepositoryName"] = visible ? "api" : null, ["ContextName"] = context == B ? "Feature other" : "Feature login", ["CurrentBranch"] = visible ? "main" : null, ["FeatureBranchName"] = visible ? "login" : null,
            // The page forgets the repository when it closes the dialog.
            ["OnCancel"] = new EventCallback(null, () => { Closings++; return ShowAsync(With(repositoryId: 0, visible: false)); }),
            ["OnBranchChanged"] = new EventCallback(null, () => { BranchChanges++; PageRead(); }),
            ["OnCheckoutBranch"] = Callback("OnCheckoutBranch"), ["OnCreateBranch"] = Callback("OnCreateBranch"), ["OnReturnToDefault"] = Callback("OnReturnToDefault"),
        };

        private object Callback(string name) => typeof(Rig).GetMethod(nameof(CallbackOf), Private)!
            .MakeGenericMethod(typeof(SwitchBranchModal).GetProperty(name)!.PropertyType.GenericTypeArguments[0]).Invoke(this, [name])!;

        private EventCallback<T> CallbackOf<T>(string name) where T : ITuple => new(null, (T answer) =>
        {
            Answers.Add(string.Join("|", Enumerable.Range(0, answer.Length).Select(i => answer[i])));
            return Answering.GetValueOrDefault(name, Task.CompletedTask);
        });

        public Task OpenAsync()
        {
            _parameters = With();
            return Page.RenderAsync<SwitchBranchModal>(_parameters);
        }

        public Task ShowAsync(Dictionary<string, object?> parameters) => Page.SetParametersAsync(_parameters = parameters);

        /// <summary>The page goes, and its dialog with it.</summary>
        public Task LeaveAsync() => Page.Dispatcher.InvokeAsync(() => ((IDisposable)Dialog).Dispose());

        /// <summary>The dialog goes on to something else, for which the services answer "new".</summary>
        public async Task MoveOnAsync(string meanwhile)
        {
            _reads = "new";
            if (meanwhile == "opened again")
                await ShowAsync(With(repositoryId: 0, visible: false));
            await ShowAsync(meanwhile switch { "another repository" => With(repositoryId: 7), "another context" => With(context: B), _ => With() });
        }

        /// <summary>Starts a read whose answer, "old", waits for the test.</summary>
        public async Task<Held> StartReadAsync(string read)
        {
            Held held;
            if (read == "open")
            {
                held = HoldLists();
                // Not waited for: the first rendering ends only when no opening reads any more.
                _ = Page.Dispatcher.InvokeAsync(OpenAsync);
                return held;
            }

            await OpenAsync();
            if (read == "fetch")
            {
                held = HoldFetch();
                held.Read = await StartAsync("RefreshBranchesAsync");
                return held;
            }

            var badges = new TaskCompletionSource<IReadOnlyDictionary<string, BranchOccupancyBadge>>();
            held = read == "page job" ? HoldLists() : new(() => End(badges, Badges("old")), () => Fail(badges));
            if (read == "occupancy")
                HoldOnce(Occupancy, "GetBadgesForRepositoryAsync", badges.Task);
            await ShowAsync(With(busy: true));
            held.Read = ShowAsync(With());
            return held;
        }

        public Held HoldLists()
        {
            var lists = new TaskCompletionSource<BranchHttpOutcome>();
            HoldOnce(Branches, "GetBranchesAsync", lists.Task);
            return new(() => End(lists, Lists("old")), () => Fail(lists));
        }

        public Held HoldFetch()
        {
            var lists = new TaskCompletionSource<BranchHttpOutcome>();
            HoldOnce(Branches, "RefreshBranchesAsync", lists.Task);
            return new(() => End(lists, Lists("old")), () => Fail(lists));
        }

        private static void HoldOnce<T>(Recorder<T> service, string method, object answer) where T : class
        {
            var after = service.Answers.GetValueOrDefault(method);
            service.Answers[method] = _ =>
            {
                if (after is not null)
                    service.Answers[method] = after;
                return answer;
            };
        }

        private static Task End<T>(TaskCompletionSource<T> read, T answer)
        {
            read.SetResult(answer);
            return Task.CompletedTask;
        }

        private static Task Fail<T>(TaskCompletionSource<T> read)
        {
            read.SetException(new IOException("The Worker is offline."));
            return Task.CompletedTask;
        }

        private static BranchHttpOutcome Lists(string name) => BranchHttpOutcome.Ok(new BranchesResponse { LocalBranches = [name], CurrentBranch = name, DefaultBranch = "main" });

        private static IReadOnlyDictionary<string, BranchOccupancyBadge> Badges(string name) => new Dictionary<string, BranchOccupancyBadge> { [name] = new() { Kind = BranchOccupancyKind.Worktree } };

        public async Task AskAboutWorktreeAsync(string path) =>
            await await StartAsync("RequestExternalWorktreeCleanupAsync", "feature/old", new BranchOccupancyBadge { Kind = BranchOccupancyKind.Worktree, WorktreePath = path, RequiresExternalCleanup = true });

        /// <summary>The person confirms; the test says later how it ends.</summary>
        public async Task<(Task Click, Action<string> Answer)> ConfirmAsync(string work, bool alsoBranch = false)
        {
            const string InUse = "It is in use.";
            switch (work)
            {
                case "delete":
                    var deleted = new TaskCompletionSource<BranchHttpOutcome>();
                    Branches.Answers["DeleteBranchAsync"] = _ => deleted.Task;
                    await SetAsync("branchToDelete", "feature/a");
                    return (await StartAsync("ProceedWithDeleteAsync"), end => Complete(deleted, end, BranchHttpOutcome.Ok(new DeleteBranchApiResult { Success = end == "done", Error = end == "done" ? null : InUse })));
                case "lock":
                    var locked = new TaskCompletionSource<WorkspaceReferenceChangeResult>();
                    References.Answers["SetRepositoryAsync"] = _ => locked.Task;
                    return (await StartAsync("ToggleReferenceAsync"), end => Complete(locked, end, new WorkspaceReferenceChangeResult { Success = end == "done", Error = end == "done" ? null : InUse }));
                default:
                    var removed = new TaskCompletionSource<OperationResult>();
                    Worktrees.Answers["RemoveExternalWorktreeAsync"] = _ => removed.Task;
                    await AskAboutWorktreeAsync("C:/first");
                    await SetAsync("_alsoDeleteLocalBranch", alsoBranch);
                    return (await StartAsync("ProceedWithExternalWorktreeCleanupAsync"), end => Complete(removed, end, end == "done" ? new OperationResult(true) : OperationResult.Fail(InUse)));
            }

            static void Complete<T>(TaskCompletionSource<T> work, string end, T answer)
            {
                if (end == "fails")
                    work.SetException(new IOException("The pipe broke."));
                else
                    work.SetResult(answer);
            }
        }

        public Task GoOnAsync(string meanwhile) => meanwhile switch
        {
            "closed" => ShowAsync(With(repositoryId: 0, visible: false)),
            "page left" => LeaveAsync(),
            _ => MoveOnAsync(meanwhile),
        };

        /// <summary>Calls a method of the dialog as a click does; the task inside ends with it.</summary>
        public async Task<Task> StartAsync(string method, params object?[] args)
        {
            Task? called = null;
            await Page.Dispatcher.InvokeAsync(() => { called = (Task)typeof(SwitchBranchModal).GetMethod(method, Private)!.Invoke(Dialog, args)!; });
            return called!;
        }

        public Task SetAsync(string field, object value) => Page.Dispatcher.InvokeAsync(() => typeof(SwitchBranchModal).GetField(field, Private)!.SetValue(Dialog, value));

        public T Field<T>(string name) => (T)typeof(SwitchBranchModal).GetField(name, Private)!.GetValue(Dialog)!;

        public async ValueTask DisposeAsync()
        {
            await Page.DisposeAsync();
            await _services.DisposeAsync();
        }

        private sealed class Created : IComponentActivator
        {
            public List<IComponent> All { get; } = [];

            public IComponent CreateInstance(Type componentType)
            {
                var component = (IComponent)Activator.CreateInstance(componentType)!;
                All.Add(component);
                return component;
            }
        }
    }
}
