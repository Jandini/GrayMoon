using System.Runtime.CompilerServices;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Features;

/// <summary>The note of Changes and Documents for a Feature whose folders are being created or removed.</summary>
public sealed class PausedContextNoteTests
{
    private const string Text = "GrayMoon is creating or removing these folders; status appears when it is done";
    private static readonly WorkspaceFeatureContextId Shown = new(11);

    [Fact]
    public async Task The_note_comes_and_goes_with_the_pause_of_the_shown_context()
    {
        var pause = TestMonitoringPause.Create();
        await using var services = Services(pause);
        var changes = 0;
        await using var page = await RenderAsync(services, isSpecialWorkspace: false, () => changes++);
        Assert.DoesNotContain(Text, await page.HtmlAsync());

        using (pause.Pause(1, 12))
            Assert.DoesNotContain(Text, await page.HtmlAsync());

        using (pause.Pause(1, Shown.Value))
        {
            var html = await page.HtmlWhenAsync(h => h.Contains(Text, StringComparison.Ordinal));
            Assert.Contains("gm-strips", html);
            Assert.Contains("gm-callout--strip", html);
        }

        Assert.DoesNotContain("gm-strips", await page.HtmlWhenAsync(h => !h.Contains(Text, StringComparison.Ordinal)));
        // The page hears of both, so it can say "No changes" only while that is known.
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task The_note_is_there_when_the_page_opens_during_the_pause()
    {
        var pause = TestMonitoringPause.Create();
        using var lease = pause.Pause(1, Shown.Value);
        await using var services = Services(pause);
        await using var page = await RenderAsync(services, isSpecialWorkspace: false);

        Assert.Contains(Text, await page.HtmlAsync());
    }

    [Fact]
    public async Task The_note_is_never_shown_for_the_workspace_context()
    {
        var pause = TestMonitoringPause.Create();
        using var lease = pause.Pause(1, Shown.Value);
        await using var services = Services(pause);
        await using var page = await RenderAsync(services, isSpecialWorkspace: true);

        Assert.DoesNotContain(Text, await page.HtmlAsync());
        Assert.False(PausedContextNote.IsShownFor(pause, Shown, isSpecialWorkspace: true));
        Assert.False(PausedContextNote.IsShownFor(pause, null, isSpecialWorkspace: false));
    }

    [Fact]
    public async Task A_closed_page_leaves_no_subscription_behind()
    {
        var pause = new SubscriptionCountingPause();
        await using var services = Services(pause);
        var page = await RenderAsync(services, isSpecialWorkspace: false);
        Assert.Equal(1, pause.Subscriptions);

        await page.DisposeAsync();

        Assert.Equal(0, pause.Subscriptions);
    }

    /// <summary>The note says it already: Refresh starts nothing and shows no toast, not even that something else runs.</summary>
    [Fact]
    public void Manual_refresh_of_a_paused_feature_does_nothing()
    {
        Assert.Equal(WorkspaceGitChanges.ManualRefreshDecision.Nothing, WorkspaceGitChanges.DecideManualRefresh(shownContextPaused: true, workRunning: false));
        Assert.Equal(WorkspaceGitChanges.ManualRefreshDecision.Nothing, WorkspaceGitChanges.DecideManualRefresh(shownContextPaused: true, workRunning: true));
        Assert.Equal(WorkspaceGitChanges.ManualRefreshDecision.SayBusy, WorkspaceGitChanges.DecideManualRefresh(shownContextPaused: false, workRunning: true));
        Assert.Equal(WorkspaceGitChanges.ManualRefreshDecision.Scan, WorkspaceGitChanges.DecideManualRefresh(shownContextPaused: false, workRunning: false));
    }

    [Fact]
    public async Task Documents_refresh_of_a_paused_feature_reports_no_error()
    {
        var operations = new WorkspaceDocumentsOperations(
            new FakeWorkerBridge(), null!, null!, null!, new PausedScanner(), null!, NullLogger<WorkspaceDocumentsOperations>.Instance);

        Assert.Null(await operations.RefreshGitStatusAsync(1, Shown, CancellationToken.None));
    }

    /// <summary>No component test can render these pages, so their markup is read.</summary>
    [Fact]
    public void Both_pages_carry_the_note_and_changes_says_no_changes_only_while_it_knows()
    {
        var changes = ReadPage("WorkspaceGitChanges.razor");
        Assert.Contains("<PausedContextNote ContextId=\"_selectedContextId\" IsSpecialWorkspace=\"_isSpecialWorkspace\"", changes);
        Assert.Contains("<PausedContextNote ContextId=\"_selectedContextId\" IsSpecialWorkspace=\"_isSpecialWorkspace\"", ReadPage("WorkspaceDocuments.razor"));

        var label = changes.IndexOf(">No changes<", StringComparison.Ordinal);
        Assert.Equal(label, changes.LastIndexOf(">No changes<", StringComparison.Ordinal));
        var guard = changes.LastIndexOf("@if (", label, StringComparison.Ordinal);
        Assert.StartsWith("@if (!IsShownContextPaused)", changes[guard..], StringComparison.Ordinal);
    }

    private static string ReadPage(string fileName, [CallerFilePath] string thisFile = "")
    {
        // The build output can live outside the repository (--artifacts-path), so fall back to this source file's location.
        foreach (var origin in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(thisFile)! })
        {
            for (var directory = new DirectoryInfo(origin); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "src", "GrayMoon.App", "Components", "Pages", fileName);
                if (File.Exists(candidate))
                    return File.ReadAllText(candidate);
            }
        }

        throw new InvalidOperationException($"Could not locate {fileName}.");
    }

    private static ServiceProvider Services(IWorkspaceGitChangesMonitoringPause pause)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(pause);
        services.AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), new FakeWorkerBridge()));
        return services.BuildServiceProvider();
    }

    private static async Task<ComponentTestRenderer> RenderAsync(IServiceProvider services, bool isSpecialWorkspace, Action? onChanged = null)
    {
        var page = new ComponentTestRenderer(services);
        await page.RenderAsync<PausedContextNote>(new()
        {
            [nameof(PausedContextNote.ContextId)] = (WorkspaceFeatureContextId?)Shown,
            [nameof(PausedContextNote.IsSpecialWorkspace)] = isSpecialWorkspace,
            [nameof(PausedContextNote.OnChanged)] = onChanged is null ? default : EventCallback.Factory.Create(new object(), onChanged),
        });
        return page;
    }

    private sealed class SubscriptionCountingPause : IWorkspaceGitChangesMonitoringPause
    {
        public int Subscriptions { get; private set; }

        public event Action<int>? Changed
        {
            add => Subscriptions++;
            remove => Subscriptions--;
        }

        public IDisposable Pause(int workspaceId, int contextId) => throw new NotSupportedException();

        public bool IsPaused(int contextId) => false;

        public long EndedPauses(int contextId) => 0;

        public void Forget(int contextId)
        {
        }
    }

    private sealed class PausedScanner : IGitChangesWorkspaceScanner
    {
        public Task<GitChangesScanOutcome> ScanWorkspaceAsync(
            int workspaceId,
            WorkspaceFeatureContextId contextId,
            CancellationToken cancellationToken,
            Action<GitChangesWorkspaceScanProgress>? onProgress = null,
            bool includeLineStats = false,
            int? repositoryId = null,
            bool persistImmediately = false) => Task.FromResult(GitChangesScanOutcome.Paused);
    }
}
