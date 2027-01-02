using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Tests.Changes;

/// <summary>A restarted Worker connects before its old connection has closed: the state is Online all the time.</summary>
public sealed class ChangesPageWorkerTests
{
    /// <summary>What was asked over the old connection has failed, or never gets an answer.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_difference_the_old_Worker_did_not_give_is_read_from_the_new_one(bool isStillWaiting)
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        var worker = page.Get<WorkerConnectionTracker>();
        worker.OnWorkerConnected("old");
        var asked = page.Hold<GitChangesDiffResult>();
        page.Worker.Answers["GetDiffAsync"] = args => page.Worker.Named("GetDiffAsync").Count == 1 ? asked.Task : Task.FromResult(Difference(args));
        var reading = await SelectAsync(page);
        var failed = new GitChangesDiffResult { Success = false, ErrorMessage = "The Worker disconnected." };
        if (!isStillWaiting)
        {
            asked.SetResult(failed);
            await reading;
            await page.WhenAsync(SaysNotRead);
        }

        worker.OnWorkerConnected("new");
        worker.OnWorkerDisconnected("old");
        await page.UntilAsync(() => page.ShownTexts is ["after"], "the difference");
        asked.TrySetResult(failed);
        await reading;
        await page.Renderer.HtmlAsync();

        Assert.False(SaysNotRead(await page.Renderer.HtmlAsync()));
        Assert.Equal(["after"], page.ShownTexts);
        Assert.Equal(2, page.Worker.Named("GetDiffAsync").Count);
    }

    /// <summary>The new connection opens before the old one closes, so what was asked over the old one can fail after it was asked again.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task The_late_failure_of_the_old_Worker_does_not_touch_the_new_answer(bool isThrown, bool isAnsweredFirst)
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        var worker = page.Get<WorkerConnectionTracker>();
        worker.OnWorkerConnected("old");
        TaskCompletionSource<GitChangesDiffResult> old = page.Hold<GitChangesDiffResult>(), next = page.Hold<GitChangesDiffResult>();
        object?[] asked = [];
        page.Worker.Answers["GetDiffAsync"] = args =>
        {
            asked = args;
            return page.Worker.Named("GetDiffAsync").Count == 1 ? old.Task : next.Task;
        };
        await await SelectAsync(page);
        worker.OnWorkerConnected("new");
        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 2, "the second question");

        if (isAnsweredFirst)
            await AnswerAsync();
        // On the dispatcher, so what follows from it has run when the call returns.
        await page.OnPageAsync(() =>
        {
            if (isThrown)
                old.SetException(new InvalidOperationException("The Worker disconnected."));
            else
                old.SetResult(new GitChangesDiffResult { Success = false, ErrorMessage = "The Worker disconnected." });
            return Task.CompletedTask;
        });
        await page.Renderer.HtmlAsync();
        Assert.False(SaysNotRead(await page.Renderer.HtmlAsync()));
        Assert.Equal(!isAnsweredFirst, (await page.Renderer.HtmlAsync()).Contains("Reading the file..."));
        if (!isAnsweredFirst)
            await AnswerAsync();

        Assert.False(SaysNotRead(await page.Renderer.HtmlAsync()));
        Assert.Equal(2, page.Worker.Named("GetDiffAsync").Count);

        async Task AnswerAsync()
        {
            next.SetResult(Difference(asked));
            await page.UntilAsync(() => page.ShownTexts is ["after"], "the difference");
        }
    }

    [Fact]
    public async Task A_difference_that_is_shown_stays_as_it_is()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        page.Worker.Answers["GetDiffAsync"] = args => Task.FromResult(Difference(args));
        var worker = page.Get<WorkerConnectionTracker>();
        worker.OnWorkerConnected("old");
        await await SelectAsync(page);
        Assert.Equal(["after"], page.ShownTexts);

        worker.OnWorkerConnected("new");
        worker.OnWorkerDisconnected("old");
        await page.Renderer.HtmlAsync();

        Assert.Equal(["after"], page.ShownTexts);
        Assert.Single(page.Worker.Named("GetDiffAsync"));
    }

    private static bool SaysNotRead(string html) => html.Contains(">Retry<") || html.Contains("The file was not read yet.");

    /// <summary>The outer task ends when the difference is asked for, the inner one when the page has the answer.</summary>
    private static async Task<Task> SelectAsync(ChangesPageFixture page)
    {
        await page.ScanAsync(files: ChangesPageFixture.Changed("one.cs"));
        await page.OpenListAsync();
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "one.cs"), "the file");
        await page.WhenKnownAsync(s => s.UncommittedFiles == 1, "the state"); // with the first one the open file is looked at again
        var reading = page.OpenFileAsync("one.cs");
        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 1, "the difference is asked for");
        return reading;
    }

    private static GitChangesDiffResult Difference(object?[] args) => new()
    {
        Success = true,
        Diff = new GitDiffDocument { Path = (string)args[4]!, Comparison = (GitDiffComparison)args[5]!, State = GitDiffContentState.Normal, OriginalContent = "before", ModifiedContent = "after" },
    };
}
