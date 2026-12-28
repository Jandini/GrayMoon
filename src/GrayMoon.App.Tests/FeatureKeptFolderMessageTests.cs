using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests;

/// <summary>
/// The folder of a removed Feature that was kept names a path the person has to act on, so it stays in the message corner
/// until they close it. A toast goes away by itself.
/// </summary>
public sealed class FeatureKeptFolderMessageTests
{
    private static readonly KeptFeatureFolder Kept = new(@"C:\features\login", @"The Feature folder C:\features\login was kept. Check it and delete it yourself.");

    [Fact]
    public async Task A_kept_folder_is_one_message_that_stays_until_it_is_closed_and_no_toast()
    {
        await using var tab = await Tab.OpenAsync();

        tab.Queue.Finish("login", OperationResult.Ok() with { RemoveFeatureKeptFolder = Kept, Warnings = [Kept.Message] });

        var card = Assert.Single(tab.Corner.Results);
        Assert.Equal((MessageSeverity.Warning, "Feature login removed.", Kept.Message), (card.Severity, card.Title, card.Text));
        Assert.Empty(card.Lines);
        Assert.Empty(tab.Toasts.Toasts);
        var html = await tab.Page.HtmlAsync();
        Assert.Contains(Kept.Path, html, StringComparison.Ordinal);
        Assert.DoesNotContain("gm-toast-timer", html, StringComparison.Ordinal);

        tab.Corner.Close(card.Key);
        Assert.Empty(tab.Corner.Results);
    }

    [Fact]
    public async Task Each_kept_folder_has_its_own_message_and_the_same_folder_only_one()
    {
        await using var tab = await Tab.OpenAsync();
        var other = new KeptFeatureFolder(@"C:\features\search", "It was kept.");

        foreach (var (name, kept) in new[] { ("login", Kept), ("search", other), ("login", Kept) })
            tab.Queue.Finish(name, OperationResult.Ok() with { RemoveFeatureKeptFolder = kept, Warnings = [kept.Message] });

        Assert.Equal(["Feature search removed.", "Feature login removed."], tab.Corner.Results.Select(r => r.Title));
    }

    [Fact]
    public async Task What_else_the_removal_has_to_say_goes_into_the_same_message()
    {
        await using var tab = await Tab.OpenAsync();
        var report = new RemoveFeatureRepositoryReport(
            1, "api", true, RemoveFeatureBranchOutcome.KeptUnmerged, "has commits", false, 0, [], null);

        tab.Queue.Finish("login", OperationResult.Ok() with { RemoveFeatureReport = [report], RemoveFeatureKeptFolder = Kept, Warnings = [Kept.Message] });

        Assert.Equal("api", Assert.Single(Assert.Single(tab.Corner.Results).Lines).Name);
        Assert.Empty(tab.Toasts.Toasts);
    }

    [Fact]
    public async Task A_removal_that_left_nothing_is_a_toast()
    {
        await using var tab = await Tab.OpenAsync();

        tab.Queue.Finish("login", OperationResult.Ok());

        Assert.Equal("Feature removed.", Assert.Single(tab.Toasts.Toasts).Message);
        Assert.Empty(tab.Corner.Results);
    }

    private static readonly PullBehindResult OneNotPulled = new(
    [
        new(1, "api", PullBehindOutcome.Pulled, "Pulled 2 commits."),
        new(2, "web", PullBehindOutcome.Conflict, "Merge conflict in a.cs."),
    ]);

    /// <summary>The Feature is gone, but not all of what the person ticked was done: never the plain "Feature removed."</summary>
    [Fact]
    public async Task A_main_checkout_that_was_not_pulled_is_named_in_a_warning()
    {
        await using var tab = await Tab.OpenAsync();

        tab.Queue.Finish("login", OperationResult.Ok() with { WorkspacePull = OneNotPulled });

        var toast = Assert.Single(tab.Toasts.Toasts);
        Assert.Equal(MessageSeverity.Warning, toast.Severity);
        Assert.StartsWith("Feature removed. Pulled 1 main checkout.", toast.Message, StringComparison.Ordinal);
        Assert.Contains("web: Merge conflict in a.cs.", toast.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_removal_after_a_pull_without_problems_says_how_much_was_pulled()
    {
        await using var tab = await Tab.OpenAsync();

        tab.Queue.Finish("login", OperationResult.Ok() with { WorkspacePull = new([new(1, "api", PullBehindOutcome.Pulled, "Pulled 2 commits.")]) });
        tab.Queue.Finish("search", OperationResult.Ok() with { WorkspacePull = PullBehindResult.Nothing });

        Assert.Equal(
            [("Feature removed. Pulled 1 main checkout.", MessageSeverity.Info), ("Feature removed.", MessageSeverity.Info)],
            tab.Toasts.Toasts.Select(t => (t.Message, t.Severity)).OrderByDescending(t => t.Message.Length));
    }

    /// <summary>The pull stays when the removal fails after it, so the message says both.</summary>
    [Fact]
    public async Task A_removal_that_failed_after_the_pull_says_both()
    {
        await using var tab = await Tab.OpenAsync();

        tab.Queue.Finish("login", OperationResult.Fail("The worktree is locked.") with { WorkspacePull = OneNotPulled });

        var toast = Assert.Single(tab.Toasts.Toasts);
        Assert.Equal(MessageSeverity.Error, toast.Severity);
        Assert.StartsWith("The worktree is locked. Pulled 1 main checkout.", toast.Message, StringComparison.Ordinal);
        Assert.Contains("web: Merge conflict in a.cs.", toast.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_kept_folder_and_a_checkout_that_was_not_pulled_are_one_message()
    {
        await using var tab = await Tab.OpenAsync();

        tab.Queue.Finish("login", OperationResult.Ok() with { RemoveFeatureKeptFolder = Kept, Warnings = [Kept.Message], WorkspacePull = OneNotPulled });

        Assert.Equal([new CornerLine("web", "Merge conflict in a.cs.")], Assert.Single(tab.Corner.Results).Lines);
        Assert.Empty(tab.Toasts.Toasts);
    }

    private sealed class Tab(ServiceProvider services, ComponentTestRenderer page, Removals queue) : IAsyncDisposable
    {
        public ComponentTestRenderer Page => page;
        public Removals Queue => queue;
        public MessageCornerService Corner => services.GetRequiredService<MessageCornerService>();
        public IToastService Toasts => services.GetRequiredService<IToastService>();

        public static async Task<Tab> OpenAsync()
        {
            var queue = new Removals();
            var services = new ServiceCollection()
                .AddSingleton<IFeatureRemovalQueue>(queue)
                .AddSingleton<IToastService, ToastService>()
                .AddSingleton<MessageCornerService>()
                .AddLogging()
                .AddSingleton<LateMergeFailures>()
                .BuildServiceProvider();
            var page = new ComponentTestRenderer(services);
            await page.RenderAsync<MessageCorner>();
            return new Tab(services, page, queue);
        }

        public async ValueTask DisposeAsync()
        {
            await page.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class Removals : IFeatureRemovalQueue
    {
        public event Action? Waiting { add { } remove { } }
        public event Action<FeatureRemovalCompleted>? Completed;

        public void Finish(string featureName, OperationResult result) =>
            Completed?.Invoke(new FeatureRemovalCompleted(1, new WorkspaceFeatureContextId(2), featureName, result));

        public Task<bool> TryEnqueueAsync(WorkspaceFeatureContextId featureContextId, RemoveFeatureOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public bool IsPending(WorkspaceFeatureContextId featureContextId) => false;

        public IReadOnlyList<FeatureRemovalWaiting> ListWaiting() => [];
    }
}
