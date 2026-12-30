using System.Reflection;
using GrayMoon.App.Data;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application.WorkspaceManifest;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>
/// The strip about a Workspace definition that differs. It always has a text and Dismiss. It offers to write the definition
/// only when that changes something: a repository that only the definition lists stays in it.
/// </summary>
public sealed class ManifestDriftBannerTests
{
    private const string Title = "Workspace definition on disk differs from this Workspace.", WriteBack = "Write Workspace definition to disk", Dismiss = "Dismiss</button>";
    private const string PendingText = "acme/Impact could not be added: a Feature exists.";

    private static readonly DateTime First = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static WorkspaceManifestDrift Pending(int minute, params string[] unlisted) => new(true, null, ["Impact"], unlisted, [], [], [])
    {
        IncomingRepositories = [new("Impact", "https://github.com/acme/Impact.git", "https://github.com", false)],
        DetectedAt = First.AddMinutes(minute),
    };

    [Fact]
    public async Task With_only_pending_repositories_there_is_no_write_back()
    {
        await using var page = await OpenableAsync(() => Pending(1));

        await page.OpenAsync();

        await ShowsAsync(page, PendingText, hasWriteBack: false);
    }

    [Fact]
    public async Task With_one_more_difference_write_back_is_there_and_the_unlisted_repository_is_named()
    {
        await using var page = await OpenableAsync(() => Pending(1, "Web"));

        await page.OpenAsync();

        await ShowsAsync(page, PendingText + " The Workspace definition does not have Web.", hasWriteBack: true);
    }

    [Fact]
    public async Task Write_back_is_not_offered_before_the_differences_are_known()
    {
        await using var page = await OpenableAsync(() => Pending(1, "Web"));
        var held = page.HoldNext(page.Of<IWorkspaceManifestService>(), "DetectDriftAsync");
        await page.OpenAsync();
        await page.UntilAsync(() => held.IsAsked, "the page compares");

        await ShowsAsync(page, Title, hasWriteBack: false);

        held.Release();
        await ShowsAsync(page, "does not have Web.", hasWriteBack: true);
    }

    [Fact]
    public async Task A_comparison_that_fails_leaves_the_text_and_Dismiss_and_is_not_repeated_on_each_render()
    {
        await using var page = await OpenableAsync(() => throw new InvalidOperationException("Worker not connected."));

        await page.OpenAsync();
        await RenderAgainAsync(page);
        await RenderAgainAsync(page);

        await ShowsAsync(page, Title, hasWriteBack: false);
        Assert.Single(page.Of<IWorkspaceManifestService>().Named("DetectDriftAsync"));
    }

    /// <summary>The pending repository still differs after the write, so the strip stays.</summary>
    [Fact]
    public async Task After_write_back_the_strip_says_only_what_still_differs()
    {
        var written = false;
        await using var page = await OpenableAsync(() => written ? Pending(2) : Pending(1, "Web"));
        page.Of<IWorkspaceManifestService>().Answers["WriteSharedFilesAsync"] = _ =>
        {
            written = true;
            return Task.FromResult(new WorkspaceSharedFilesResult(WorkspaceDefinitionOutcome.WrittenOrEqual));
        };
        await page.OpenAsync();
        await ShowsAsync(page, "does not have Web.", hasWriteBack: true);

        await page.Renderer.ClickAsync(WriteBack);

        await ShowsAsync(page, PendingText, hasWriteBack: false);
        Assert.DoesNotContain("does not have Web.", await page.Renderer.HtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>The files are written: only the comparison after it is what failed, and what differs now is not known.</summary>
    [Fact]
    public async Task A_comparison_that_fails_after_write_back_does_not_say_that_the_write_failed()
    {
        var written = false;
        await using var page = await OpenableAsync(() => written ? throw new InvalidOperationException("The disk is busy.") : Pending(1, "Web"));
        page.Of<IWorkspaceManifestService>().Answers["WriteSharedFilesAsync"] = _ =>
        {
            written = true;
            return Task.FromResult(new WorkspaceSharedFilesResult(WorkspaceDefinitionOutcome.WrittenOrEqual));
        };
        await page.OpenAsync();
        await ShowsAsync(page, "does not have Web.", hasWriteBack: true);

        await page.Renderer.ClickAsync(WriteBack);

        await ShowsAsync(page, Title, hasWriteBack: false);
        Assert.DoesNotContain("does not have Web.", await page.Renderer.HtmlAsync(), StringComparison.Ordinal);
        Assert.Equal(
            ["Workspace definition written to disk.", "Could not compare the written Workspace definition with this Workspace: The disk is busy."],
            page.Toasts.Toasts.Select(t => t.Message));
    }

    [Fact]
    public async Task A_write_that_fails_says_so_and_write_back_stays()
    {
        await using var page = await OpenableAsync(() => Pending(1, "Web"));
        page.Of<IWorkspaceManifestService>().Answers["WriteSharedFilesAsync"] = _ => throw new InvalidOperationException("The disk is busy.");
        await page.OpenAsync();
        await ShowsAsync(page, "does not have Web.", hasWriteBack: true);

        await page.Renderer.ClickAsync(WriteBack);

        await ShowsAsync(page, "does not have Web.", hasWriteBack: true);
        Assert.Equal(["Could not write the Workspace definition: The disk is busy."], page.Toasts.Toasts.Select(t => t.Message));
    }

    /// <summary>A save whose definition was not written, or a git pull outside GrayMoon, compares while the page is open.</summary>
    [Fact]
    public async Task A_new_comparison_that_the_page_did_not_make_is_shown_when_it_reloads()
    {
        var current = Pending(1);
        await using var page = await OpenableAsync(() => current);
        await page.OpenAsync();
        await ShowsAsync(page, PendingText, hasWriteBack: false);
        var asked = page.Of<IWorkspaceManifestService>().Named("DetectDriftAsync").Count;
        await page.CallAsync("ReloadWorkspaceDataFromFreshScopeAsync");
        await RenderAgainAsync(page);
        Assert.Equal(asked, page.Of<IWorkspaceManifestService>().Named("DetectDriftAsync").Count);

        current = Pending(5, "Web");
        await StoreAsync(page, current.DetectedAt);
        await page.CallAsync("ReloadWorkspaceDataFromFreshScopeAsync");
        await RenderAgainAsync(page);

        await ShowsAsync(page, "does not have Web.", hasWriteBack: true);
    }

    /// <summary>
    /// The first comparison waits for the Worker and stores what it finds, so one that ends after Dismiss would undo it, on
    /// the page and in the database.
    /// </summary>
    [Fact]
    public async Task Dismiss_during_the_first_comparison_stays_dismissed()
    {
        await using var page = await OpenableAsync(() => Pending(1, "Web"));
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Of<IWorkspaceManifestService>().Answers["DetectDriftAsync"] = args => CompareWhenTheWorkerAnswersAsync((CancellationToken)args![1]!);
        await page.OpenAsync();
        await page.UntilAsync(() => page.Of<IWorkspaceManifestService>().Named("DetectDriftAsync").Count == 1, "the page compares");
        await ShowsAsync(page, Title, hasWriteBack: false);

        await page.Renderer.ClickAsync("Dismiss");
        await page.UntilAsync(() => page.Field<GrayMoon.App.Models.Workspace>("workspace").ManifestDriftDetectedAt is null, "the banner goes");
        worker.SetResult();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await RenderAgainAsync(page);
        await page.CallAsync("ReloadWorkspaceDataFromFreshScopeAsync");
        await RenderAgainAsync(page);

        Assert.DoesNotContain(Title, await page.Renderer.HtmlAsync(), StringComparison.Ordinal);
        await using var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.Null((await db.Workspaces.AsNoTracking().SingleAsync()).ManifestDriftDetectedAt);

        async Task<WorkspaceManifestDrift> CompareWhenTheWorkerAnswersAsync(CancellationToken token)
        {
            try
            {
                await worker.Task.WaitAsync(token);
                var drift = Pending(1, "Web");
                await StoreAsync(page, drift.DetectedAt);
                return drift;
            }
            finally
            {
                ended.TrySetResult();
            }
        }
    }

    /// <summary>The page compares again while write-back is offered: what that comparison read is out of date after the write.</summary>
    [Fact]
    public async Task Write_back_during_a_comparison_is_not_undone_by_its_older_result()
    {
        await using var page = await OpenableAsync(() => Pending(1, "Web"));
        await page.OpenAsync();
        await ShowsAsync(page, "does not have Web.", hasWriteBack: true);

        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = false;
        var service = page.Of<IWorkspaceManifestService>();
        service.Answers["DetectDriftAsync"] = args => written ? CompareWrittenAsync() : CompareWhenTheWorkerAnswersAsync((CancellationToken)args![1]!);
        service.Answers["WriteSharedFilesAsync"] = _ =>
        {
            written = true;
            return Task.FromResult(new WorkspaceSharedFilesResult(WorkspaceDefinitionOutcome.WrittenOrEqual));
        };
        await StoreAsync(page, First.AddMinutes(5));
        await page.CallAsync("ReloadWorkspaceDataFromFreshScopeAsync");
        await RenderAgainAsync(page);
        await page.UntilAsync(() => service.Named("DetectDriftAsync").Count == 2, "the page compares again");

        await page.Renderer.ClickAsync(WriteBack);
        await page.UntilAsync(() => page.Field<GrayMoon.App.Models.Workspace>("workspace").ManifestDriftDetectedAt is null, "the banner goes");
        worker.SetResult();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Before a reload: that would compare once more and hide what was stored.
        await using var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.Null((await db.Workspaces.AsNoTracking().SingleAsync()).ManifestDriftDetectedAt);
        Assert.DoesNotContain(Title, await page.Renderer.HtmlAsync(), StringComparison.Ordinal);

        async Task<WorkspaceManifestDrift> CompareWrittenAsync()
        {
            await StoreAsync(page, null);
            return new WorkspaceManifestDrift(false, null, [], [], [], [], []);
        }

        async Task<WorkspaceManifestDrift> CompareWhenTheWorkerAnswersAsync(CancellationToken token)
        {
            try
            {
                await worker.Task.WaitAsync(token);
                var drift = Pending(5, "Web");
                await StoreAsync(page, drift.DetectedAt);
                return drift;
            }
            finally
            {
                ended.TrySetResult();
            }
        }
    }

    /// <summary>A page whose Workspace differs; the comparison stores when it was made, as the service does.</summary>
    private static async Task<RepositoriesPageFixture> OpenableAsync(Func<WorkspaceManifestDrift> compare)
    {
        var page = await RepositoriesPageFixture.CreateAsync();
        await StoreAsync(page, First);
        page.Of<IWorkspaceManifestService>().Answers["DetectDriftAsync"] = _ => CompareAsync();
        page.Of<IWorkspaceIncomingRepositories>().Answers["DescribeAsync"] = _ => Task.FromResult<string?>(PendingText);
        return page;

        async Task<WorkspaceManifestDrift> CompareAsync()
        {
            var drift = compare();
            await StoreAsync(page, drift.DetectedAt);
            return drift;
        }
    }

    private static Task RenderAgainAsync(RepositoriesPageFixture page) => page.OnPageAsync(() =>
    {
        typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Page, null);
        return Task.CompletedTask;
    });

    private static async Task StoreAsync(RepositoriesPageFixture page, DateTime? detectedAt)
    {
        await using var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.ManifestDriftDetectedAt, detectedAt));
    }

    private static async Task ShowsAsync(RepositoriesPageFixture page, string text, bool hasWriteBack)
    {
        var html = "";
        for (var i = 0; i < 300 && !(html.Contains(text, StringComparison.Ordinal) && html.Contains(WriteBack, StringComparison.Ordinal) == hasWriteBack); i++)
        {
            await Task.Delay(10);
            html = await page.Renderer.HtmlAsync();
        }

        Assert.Contains(Title, html, StringComparison.Ordinal);
        Assert.Contains(text, html, StringComparison.Ordinal);
        Assert.Contains(Dismiss, html, StringComparison.Ordinal);
        Assert.Equal(hasWriteBack, html.Contains(WriteBack, StringComparison.Ordinal));
    }
}
