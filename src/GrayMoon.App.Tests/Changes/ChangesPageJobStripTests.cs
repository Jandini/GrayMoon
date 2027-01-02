using System.Text.RegularExpressions;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Ai;
using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;
using static GrayMoon.App.Tests.Changes.ChangesPageMutationTests;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The page shows its own jobs in the strip beside the list, and because nothing covers the page then, it locks its own actions itself.</summary>
public sealed class ChangesPageJobStripTests
{
    private const string WorkerText = "lib/x.txt is in conflict. Stage it by itself when it is solved.";

    private static GitChangeEntry InConflict(string path) =>
        new() { Path = path, IndexChange = GitChangeKind.Unmerged, WorktreeChange = GitChangeKind.Unmerged, IsConflicted = true };

    private static async Task<ChangesPageFixture> OpenTwoAsync(params GitChangeEntry[] filesOfSecond)
    {
        var page = await CreateAsync();
        page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Set(page.Ctx.WorkspaceId, page.Workspace.Value, "Message");
        await page.ScanAsync(null, "feature/x", Files);
        await page.AddRepositoryAsync("second", page.Workspace, filesOfSecond.Length > 0 ? filesOfSecond : [Changed("lib/x.txt")]);
        await page.OpenListAsync();
        return page;
    }

    private static TaskCompletionSource<T> HoldCall<T>(ChangesPageFixture page, string call)
    {
        var held = page.Hold<T>();
        page.Operations.Answers[call] = _ => held.Task;
        return held;
    }

    [Theory]
    [InlineData("stage repository")]
    [InlineData("stage selected")]
    [InlineData("stage all")]
    [InlineData("discard all")]
    [InlineData("commit all")]
    public async Task A_job_of_the_page_is_shown_by_the_page(string way)
    {
        await using var page = await OpenChangedAsync(way);
        await StartAsync(page, way);
        await AnswerAsync(page, way);

        await page.UntilAsync(() => page.Mutations.Count > 0, way);
        Assert.True(page.LastJob!.IsShownInPlace);
    }

    [Fact]
    public async Task The_wait_for_an_ai_message_is_shown_by_the_page()
    {
        await using var page = await OpenChangedAsync("commit with ai", message: null);
        var written = page.Hold<AiGenerationResult<GeneratedCommitMessage>>();
        page.Ai.Answers["GenerateCommitMessageAsync"] = _ => written.Task;

        await page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, false);
        await page.UntilAsync(() => page.Ai.Named("GenerateCommitMessageAsync").Any(), "the message is asked for");

        Assert.True(page.Get<IBackgroundJobService>().GetJob(page.LastJob!.JobKey)!.IsShownInPlace);
    }

    /// <summary>The strip has one place: above the playback, and last so that it lies over what it is beside.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_strip_is_over_the_right_side_and_not_over_the_playback(bool isMap)
    {
        await using var page = await OpenChangedAsync("stage all");
        HoldCall<GitChangesMutationResult>(page, "StageAsync");
        await StartAsync(page, "stage all");
        if (!isMap)
            await page.OpenFileAsync("src/a.cs");

        var html = await page.WhenAsync(h => h.Contains("<section class=\"job-log-strip "));

        Assert.Single(Regex.Matches(html, "<section class=\"job-log-strip "));
        Assert.Contains("<section class=\"job-log-strip \"", html, StringComparison.Ordinal); // the same look over both
        var end = html.IndexOf("</section>", html.IndexOf("<section class=\"job-log-strip ", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Matches("^</section>\\s*</div>\\s*</div>\\s*</div>\\s*<div class=\"changes-playback\"", html[end..]);
    }

    /// <summary>A repository that refuses does not fail the job. The lines stay, with what the Worker said about it.</summary>
    [Theory]
    [InlineData("commit all", "CommitAsync")]
    [InlineData("stage all", "StageAsync")]
    [InlineData("discard all", "DiscardAsync")]
    public async Task A_repository_that_refuses_is_named_with_the_text_of_the_worker(string way, string call)
    {
        await using var page = await OpenTwoAsync();
        var first = page.Ctx.RepositoryId;
        page.Operations.Answers[call] = args => call == "CommitAsync"
            ? Task.FromResult(new GitChangesCommitResult { Success = (int)args[2]! == first, ErrorMessage = (int)args[2]! == first ? null : WorkerText })
            : Task.FromResult(new GitChangesMutationResult { Success = (int)args[2]! == first, ErrorMessage = (int)args[2]! == first ? null : WorkerText });

        await StartAsync(page, way);
        await AnswerAsync(page, way);
        await page.UntilAsync(() => page.Mutations.Count == 2 && page.LastJob is { State: BackgroundJobState.Completed }, "the end of the job");

        Assert.True(page.LastJob!.HasFailed);
        Assert.Contains("second", page.LastJob.FailureText, StringComparison.Ordinal);
        Assert.Contains(WorkerText.TrimEnd('.'), page.LastJob.FailureText, StringComparison.Ordinal);
        Assert.Contains(WorkerText.TrimEnd('.'), await page.WhenAsync(h => h.Contains("job-log-strip__text--failed")), StringComparison.Ordinal);
        Assert.Empty(page.Toasts.Toasts); // once is enough
    }

    /// <summary>One that refuses is finished too, and is not committed.</summary>
    [Fact]
    public async Task While_commit_all_runs_it_counts_the_repositories_that_are_finished()
    {
        await using var page = await OpenTwoAsync();
        var first = page.Ctx.RepositoryId;
        var last = page.Hold<GitChangesCommitResult>();
        page.Operations.Answers["CommitAsync"] = args => (int)args[2]! == first ? Task.FromResult(new GitChangesCommitResult { ErrorMessage = WorkerText }) : last.Task;

        await StartAsync(page, "commit all");
        await AnswerAsync(page, "commit all");

        await page.UntilAsync(() => page.LastJob?.Progress?.Message is "Finished 1 of 2 repositories...", "the repository that refused");
        last.SetResult(new GitChangesCommitResult { Success = true });
    }

    public enum Away { NoPage, OtherContext, StoppedByThePerson }

    /// <summary>The strip is not there to say it, and does not say it a second time when the person comes back.</summary>
    [Theory]
    [InlineData(Away.NoPage)]
    [InlineData(Away.OtherContext)]
    [InlineData(Away.StoppedByThePerson)]
    public async Task A_refusal_that_the_strip_cannot_show_is_said_in_a_toast(Away away)
    {
        await using var page = await OpenTwoAsync();
        var feature = await page.AddFeatureAsync("other");
        var first = page.Ctx.RepositoryId;
        var refused = page.Hold<GitChangesMutationResult>();
        var last = page.Hold<GitChangesMutationResult>();
        page.Operations.Answers["DiscardAsync"] = args => (int)args[2]! == first ? refused.Task : last.Task;
        await StartAsync(page, "discard all");
        await AnswerAsync(page, "discard all");
        await page.UntilAsync(() => page.Mutations.Count == 2, "both are asked");
        var job = page.LastJob!;

        // It is refused while the strip is there. Where the person is at the end counts.
        refused.SetResult(new GitChangesMutationResult { ErrorMessage = WorkerText });
        await page.UntilAsync(() => job.FailureText is not null, "the refusal");
        Assert.Empty(page.Toasts.Toasts);
        if (away == Away.NoPage)
            await page.OnPageAsync(() => page.Page.DisposeAsync().AsTask());
        else if (away == Away.OtherContext)
            await page.CallAsync("SelectPageContext", feature);
        else
            job.Abort();
        if (away == Away.StoppedByThePerson)
            last.SetCanceled();
        else
            last.SetResult(new GitChangesMutationResult { Success = true });

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && job.State != BackgroundJobState.Running, "the toast");
        Assert.Contains(WorkerText, Assert.Single(page.Toasts.Toasts).Message, StringComparison.Ordinal);
        Assert.Null(page.Get<IBackgroundJobService>().FindJobShownInPlace(new Uri(page.Url.Uri)));
    }

    /// <summary>A file has no job, so there is no strip for it.</summary>
    [Fact]
    public async Task A_refusal_for_one_file_is_said_in_a_toast()
    {
        await using var page = await OpenChangedAsync("stage file");
        page.Operations.Answers["StageAsync"] = _ => Task.FromResult(new GitChangesMutationResult { ErrorMessage = WorkerText });

        await StartAsync(page, "stage file");

        Assert.Equal(WorkerText, Assert.Single(page.Toasts.Toasts).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ai_message_that_could_not_be_written_is_said_once(bool isPageLeft)
    {
        await using var page = await OpenChangedAsync("commit with ai", message: null);
        var written = page.Hold<AiGenerationResult<GeneratedCommitMessage>>();
        page.Ai.Answers["GenerateCommitMessageAsync"] = _ => written.Task;
        await page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, false);
        await page.UntilAsync(() => page.Ai.Named("GenerateCommitMessageAsync").Any(), "the message is asked for");
        var job = page.Get<IBackgroundJobService>().GetJob(page.LastJob!.JobKey)!;
        if (isPageLeft)
            await page.OnPageAsync(() => page.Page.DisposeAsync().AsTask());

        written.SetException(new InvalidOperationException("no"));
        await page.UntilAsync(() => job.State != BackgroundJobState.Running, "the end");
        await page.WaitForEarlierJobsAsync();

        Assert.NotNull(job.FailureText);
        Assert.Null(page.Get<WorkspaceGitChangesCommitGeneration>().Error(new(page.Ctx.WorkspaceId, page.Workspace.Value))); // the line below the box
        if (isPageLeft)
            Assert.Equal("Claude could not write the commit message, so nothing was committed.", Assert.Single(page.Toasts.Toasts).Message);
        else
            Assert.Empty(page.Toasts.Toasts);
        Assert.Equal(isPageLeft, page.Get<IBackgroundJobService>().FindJobShownInPlace(new Uri(page.Url.Uri)) is null);
        Assert.Empty(page.Mutations);
    }

    [Fact]
    public async Task While_a_job_runs_nothing_else_starts()
    {
        await using var page = await OpenChangedAsync("stage all");
        HoldCall<GitChangesMutationResult>(page, "StageAsync");
        await StartAsync(page, "stage all");
        await page.UntilAsync(() => page.Mutations.Count == 1, "the job");

        foreach (var way in new[] { "unstage file", "discard file", "discard all", "commit all", "unstage all" })
            await StartAsync(page, way);

        Assert.Single(page.Mutations);
        var html = await page.Renderer.HtmlAsync();
        Assert.DoesNotContain("modal-dialog", html);
        Assert.Matches("data-primary-commit[^>]*disabled", html);
        // Refresh looks at the files after the job.
        await page.Renderer.ClickLabelledAsync("Refresh");
        Assert.Empty(page.Scanner.Named("ScanWorkspaceAsync"));
    }

    /// <summary>A repository in conflict is committed in neither mode, so its files, which git lists as staged, do not turn Commit All into Commit Staged.</summary>
    [Fact]
    public async Task A_repository_in_conflict_does_not_decide_what_commit_takes()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(null, "feature/x", Changed("src/a.cs"));
        await page.AddRepositoryAsync("second", page.Workspace, InConflict("lib/x.txt"), Staged("lib/y.txt"));
        await page.OpenListAsync();

        var html = await page.Renderer.HtmlAsync();
        Assert.Contains("Commit All", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Commit Staged", html, StringComparison.Ordinal);
    }

    /// <summary>Nothing covers the box during the commit any more: what is written in it meanwhile is the next message.</summary>
    [Fact]
    public async Task What_is_written_while_the_commit_runs_stays_in_the_box()
    {
        await using var page = await OpenChangedAsync("commit all");
        var committed = HoldCall<GitChangesCommitResult>(page, "CommitAsync");
        await StartAsync(page, "commit all");
        await page.UntilAsync(() => page.Mutations.Count == 1, "the commit");

        await TypeAsync(page, "The next one");
        committed.SetResult(new GitChangesCommitResult { Success = true });
        await page.UntilAsync(() => page.LastJob is { State: BackgroundJobState.Completed }, "its end");

        Assert.Equal("The next one", page.Field<string>("_workspaceCommitMessage"));
        Assert.Equal("The next one", page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Get(page.Ctx.WorkspaceId, page.Workspace.Value));
    }

    [Fact]
    public async Task What_is_written_while_the_ai_writes_stays_in_the_box()
    {
        await using var page = await OpenChangedAsync("commit with ai", message: null);
        var written = page.Hold<AiGenerationResult<GeneratedCommitMessage>>();
        page.Ai.Answers["GenerateCommitMessageAsync"] = _ => written.Task;
        await page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, false);

        await TypeAsync(page, "The next one");
        written.SetResult(new AiGenerationResult<GeneratedCommitMessage>(new GeneratedCommitMessage("Written", ""), null, "claude", null));
        await page.UntilAsync(() => page.Mutations.Contains("CommitAsync"), "the commit");
        await page.WaitForEarlierJobsAsync();

        Assert.Equal("Written", page.Operations.Named("CommitAsync")[0][3]);
        Assert.Equal("The next one", page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Get(page.Ctx.WorkspaceId, page.Workspace.Value));
        Assert.Equal("The next one", page.Field<string>("_workspaceCommitMessage"));
    }

    private static Task TypeAsync(ChangesPageFixture page, string text) =>
        page.CallAsync("OnWorkspaceCommitMessageInput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = text }, page.Field<int>("_commitMessageBoxKey"));
}
