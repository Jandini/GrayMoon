using System.Text.RegularExpressions;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Tests.Conventions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Repos;

/// <summary>
/// Issue 617: the Workspace "Repositories" nav item shows a yellow dot while an operation that shows its overlay on
/// the Repositories page runs for that Workspace, and no dot otherwise.
/// </summary>
public sealed class RepositoriesNotificationDotTests
{
    private const int WorkspaceId = 7;

    [Fact]
    public async Task A_running_Repositories_operation_shows_its_progress_text_and_nothing_once_it_ends()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        await using var running = await StartAsync(runner, WorkspaceId, WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), "Pushing...");

        Assert.Equal("Pushing...", RepositoriesNotificationDot.DetermineTitle(runner.GetRunning(WorkspaceId), WorkspaceId));

        running.Operation.ReportProgress("Pushing level 2...");
        Assert.Equal("Pushing level 2...", RepositoriesNotificationDot.DetermineTitle(runner.GetRunning(WorkspaceId), WorkspaceId));

        await running.FinishAsync();
        Assert.Null(RepositoriesNotificationDot.DetermineTitle(runner.GetRunning(WorkspaceId), WorkspaceId));
    }

    [Fact]
    public async Task An_aborted_operation_shows_no_dot()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        await using var running = await StartAsync(runner, WorkspaceId, WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), "Updating...");

        running.Operation.Abort();
        // An aborted operation stays Running (Cancelling) until its work has returned, and the dot stays with it.
        // The work ends on another thread, so wait for it; asserting at once passed only when that thread was faster.
        await running.Operation.WhenCompleted;

        Assert.Null(RepositoriesNotificationDot.DetermineTitle(running.Operation, WorkspaceId));
    }

    [Fact]
    public async Task An_operation_without_progress_text_shows_the_fixed_line()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        await using var running = await StartAsync(runner, WorkspaceId, WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), " ");

        Assert.Equal(RepositoriesNotificationDot.FallbackTitle, RepositoriesNotificationDot.DetermineTitle(runner.GetRunning(WorkspaceId), WorkspaceId));
    }

    [Fact]
    public async Task A_commit_on_Changes_does_not_show_the_dot()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        await using var running = await StartAsync(runner, WorkspaceId, WorkspaceJobKeys.GitChangesPageKey(WorkspaceId), "Committing...");

        Assert.True(runner.IsBusy(WorkspaceId));
        Assert.Null(RepositoriesNotificationDot.DetermineTitle(runner.GetRunning(WorkspaceId), WorkspaceId));
    }

    [Fact]
    public async Task The_dot_belongs_to_the_Workspace_whose_operation_runs()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        await using var running = await StartAsync(runner, WorkspaceId, WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), "Pushing...");

        Assert.Null(RepositoriesNotificationDot.DetermineTitle(runner.GetRunning(8), 8));
        Assert.Null(RepositoriesNotificationDot.DetermineTitle(runner.GetRunning(WorkspaceId), 8));
    }

    [Fact]
    public async Task The_dot_is_yellow_and_carries_the_progress_text()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        await using var running = await StartAsync(runner, WorkspaceId, WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), "Synchronizing commits...");

        var dot = Assert.Single(await RenderElementsAsync(runner, WorkspaceId));

        Assert.Equal("span", dot.Name);
        Assert.Equal("nav-notification-dot nav-notification-dot--running", dot.Attributes["class"]);
        Assert.Equal("Synchronizing commits...", dot.Attributes["title"]);
        Assert.Equal("status", dot.Attributes["role"]);

        await running.FinishAsync();
        Assert.Empty(await RenderElementsAsync(runner, WorkspaceId));
    }

    [Fact]
    public void The_running_dot_is_yellow_and_the_other_dots_stay_red()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Layout", "NavMenu.razor.css"));

        Assert.Matches(@"\.nav-item ::deep \.nav-notification-dot\s*\{[^}]*background-color:\s*#ff3b30;", css);
        Assert.Matches(@"\.nav-item ::deep \.nav-notification-dot--running\s*\{[^}]*background-color:\s*var\(--warning\);", css);
        Assert.True(
            css.IndexOf(".nav-notification-dot--running", StringComparison.Ordinal)
                > css.IndexOf(".nav-item ::deep .nav-notification-dot {", StringComparison.Ordinal),
            "The yellow rule has the same specificity as the red one, so it must come after it.");
    }

    [Fact]
    public void Only_the_Workspace_Repositories_item_has_the_dot_on_its_icon()
    {
        var markup = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Layout", "NavMenu.razor"));
        var items = Regex.Matches(markup, @"<div class=""nav-item px-3"" data-nav-label=""Repositories"">(?<body>.*?)</div>", RegexOptions.Singleline);

        // The Workspace item (href from WorkspaceHref) and the catalog item (no Workspace open).
        var workspaceItem = Assert.Single(items, item => item.Groups["body"].Value.Contains("WorkspaceHref(\"\")", StringComparison.Ordinal));
        Assert.Matches(
            @"<span class=""nav-link-icon"">\s*<i class=""bi bi-grid"" aria-hidden=""true""></i>\s*<RepositoriesNotificationDot WorkspaceId=""workspaceId.Value"" />\s*</span>",
            workspaceItem.Groups["body"].Value);
        Assert.Single(Regex.Matches(markup, "<RepositoriesNotificationDot"));
    }

    private sealed record RenderedElement(string Name, Dictionary<string, string?> Attributes);

    private static async Task<IReadOnlyList<RenderedElement>> RenderElementsAsync(WorkspaceOperationRunner runner, int workspaceId)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkspaceOperationRunner>(runner);
        await using var provider = services.BuildServiceProvider();
        using var renderer = new FrameRenderer(provider);
        return await renderer.RenderAsync(workspaceId);
    }

    /// <summary>Renders the dot as a root component and reads its element frames (no browser involved).</summary>
    private sealed class FrameRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        // Interactive, as in a circuit: the dot subscribes to the runner, and disposing the renderer unsubscribes it.
        protected override RendererInfo RendererInfo { get; } = new("Test", isInteractive: true);

        public Task<IReadOnlyList<RenderedElement>> RenderAsync(int workspaceId) => Dispatcher.InvokeAsync(async () =>
        {
            var component = InstantiateComponent(typeof(RepositoriesNotificationDot));
            var id = AssignRootComponentId(component);
            await RenderRootComponentAsync(id, ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(RepositoriesNotificationDot.WorkspaceId)] = workspaceId }));

            var frames = GetCurrentRenderTreeFrames(id);
            var elements = new List<RenderedElement>();
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType == RenderTreeFrameType.Element)
                    elements.Add(new RenderedElement(frame.ElementName, []));
                else if (frame.FrameType == RenderTreeFrameType.Attribute && elements.Count > 0)
                    elements[^1].Attributes[frame.AttributeName] = frame.AttributeValue?.ToString();
            }

            return (IReadOnlyList<RenderedElement>)elements;
        });

        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
            componentActivator.CreateInstance(componentType);

        protected override void HandleException(Exception exception) =>
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }

    private static async Task<RunningOperation> StartAsync(WorkspaceOperationRunner runner, int workspaceId, string overlayKey, string message)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(runner.TryStart(
            workspaceId,
            "test",
            overlayKey,
            message,
            async (_, ct) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            },
            out var operation));
        await entered.Task;
        return new RunningOperation(runner, operation, release);
    }

    private sealed class RunningOperation(WorkspaceOperationRunner runner, WorkspaceOperation operation, TaskCompletionSource release)
        : IAsyncDisposable
    {
        public WorkspaceOperation Operation => operation;

        public async Task FinishAsync()
        {
            release.TrySetResult();
            // The runner releases the lock just after the work returns.
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (runner.IsBusy(operation.WorkspaceId))
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("The operation did not end.");
                await Task.Delay(10);
            }
        }

        public async ValueTask DisposeAsync() => await FinishAsync();
    }
}
