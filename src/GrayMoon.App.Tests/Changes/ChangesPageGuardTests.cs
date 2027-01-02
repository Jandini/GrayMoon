using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;
using static GrayMoon.App.Tests.Changes.ChangesPageMutationTests;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What has to be true before the page changes a checkout, at the click and again when a question is answered.</summary>
public sealed class ChangesPageGuardTests
{
    public static readonly TheoryData<string> Some = ["stage file", "unstage folder", "discard file", "discard all", "stage all", "commit all"];

    private static async Task<(ChangesPageFixture Page, IDisposable Pause)> OpenPausedFeatureAsync(string way, bool isPausedAtOnce)
    {
        var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Set(page.Ctx.WorkspaceId, feature.Value, "Message");
        await page.ScanAsync(feature, "feature/x", Files);
        await page.OpenListAsync();
        await page.ChooseAsync(feature);
        await page.WhenAsync(h => h.Contains("git-changes-commit-message"));
        if (!isPausedAtOnce)
            await StartAsync(page, way);
        return (page, page.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(page.Ctx.WorkspaceId, feature.Value));
    }

    /// <summary>GrayMoon creates or removes these folders at this moment.</summary>
    [Theory]
    [MemberData(nameof(Some))]
    public async Task Nothing_starts_in_a_context_that_is_paused(string way)
    {
        var (page, pause) = await OpenPausedFeatureAsync(way, isPausedAtOnce: true);
        await using var _ = page;
        using var __ = pause;

        await StartAsync(page, way);
        await AnswerAsync(page, way);
        await page.WaitForEarlierJobsAsync();

        Assert.Empty(page.Mutations);
        Assert.DoesNotContain("modal-dialog", await page.Renderer.HtmlAsync());
    }

    [Theory]
    [InlineData("discard file")]
    [InlineData("discard all")]
    public async Task An_answer_counts_for_nothing_when_the_context_was_paused_meanwhile(string way)
    {
        var (page, pause) = await OpenPausedFeatureAsync(way, isPausedAtOnce: false);
        await using var _ = page;
        using var __ = pause;
        Assert.Contains("modal-dialog", await page.Renderer.HtmlAsync());

        await AnswerAsync(page, way);
        await page.WaitForEarlierJobsAsync();

        Assert.Empty(page.Mutations);
        Assert.Empty(page.Toasts.Toasts); // nothing was started that had to be refused
    }

    /// <summary>The click was right, and the folders are taken away while the commit gets ready.</summary>
    [Fact]
    public async Task A_commit_stops_before_the_worker_when_the_context_is_paused_meanwhile()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Set(page.Ctx.WorkspaceId, feature.Value, "Message");
        await page.ScanAsync(feature, "feature/x", Files);
        await page.OpenListAsync();
        await page.ChooseAsync(feature);
        await page.WhenAsync(h => h.Contains("git-changes-commit-message"));
        IDisposable? pause = null;
        page.Operations.Answers["CommitAsync"] = _ => throw new InvalidOperationException("The Worker was asked.");
        page.Reads.Answers["GetContextSummariesAsync"] = args =>
        {
            pause ??= page.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(page.Ctx.WorkspaceId, feature.Value);
            return page.Ctx.CreateScope().ServiceProvider.GetRequiredService<WorkspaceGitChangesReadService>()
                .GetContextSummariesAsync((int)args[0]!, (GrayMoon.Application.Features.WorkspaceFeatureContextId)args[1]!, (CancellationToken)args[2]!);
        };

        await StartAsync(page, "commit all");
        await page.UntilAsync(() => page.LastJob is { State: BackgroundJobState.Completed }, "the end of the job");

        Assert.NotNull(pause);
        Assert.Empty(page.Mutations);
        Assert.Contains("Nothing was changed here", page.LastJob!.FailureText, StringComparison.Ordinal);
        Assert.Equal("Message", page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Get(page.Ctx.WorkspaceId, feature.Value));
        pause.Dispose();
    }

    /// <summary>What is on the screen was read before: it can be old.</summary>
    [Theory]
    [MemberData(nameof(Some))]
    public async Task Nothing_starts_from_a_list_that_could_not_be_read_again(string way)
    {
        await using var page = await OpenChangedAsync(way);
        SetField(page, "_errorMessage", "Failed to load Changes.");

        await StartAsync(page, way);
        await AnswerAsync(page, way);
        await page.WaitForEarlierJobsAsync();

        Assert.Empty(page.Mutations);
    }

    /// <summary>Another tab, or an agent, started it under another key.</summary>
    [Theory]
    [MemberData(nameof(Some))]
    public async Task Nothing_starts_while_other_work_runs_in_the_context(string way)
    {
        await using var page = await OpenChangedAsync(way);
        var held = page.Hold();
        page.Get<IBackgroundJobService>().StartWorkspaceJob(
            WorkspaceJobKeys.RepositoriesOverlayKey(page.Ctx.WorkspaceId), "Elsewhere", OperationDescriptors.ChangesStage,
            OperationScope.Context(page.Ctx.WorkspaceId, page.Workspace), (_, _) => held.Task);

        await StartAsync(page, way);
        await AnswerAsync(page, way);

        Assert.Empty(page.Mutations);
        held.SetResult();
        await page.WaitForEarlierJobsAsync();
        Assert.Empty(page.Mutations);
    }
}
