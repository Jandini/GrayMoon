using GrayMoon.App.Services;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Issue 577: an operation's progress adapter must deliver a report before <c>Report</c> returns. The adapters were
/// <see cref="Progress{T}"/>, which posts each report to the synchronization context it was created on, or to the
/// thread pool when there is none (a job body, a REST request). A report could then arrive after a later one, or
/// after the operation had already returned its result: Create Feature completed with no progress message recorded.
/// </summary>
public sealed class OperationProgressDeliveryTests
{
    [Fact]
    public void A_message_action_adapter_delivers_before_Report_returns()
    {
        var messages = new List<string>();

        RunWhereNothingPostedEverRuns(() =>
        {
            var progress = new Action<string>(messages.Add).ToOperationProgress();
            progress.Report(new OperationProgress("first"));
            progress.Report(new OperationProgress("second"));
        });

        Assert.Equal(["first", "second"], messages);
    }

    [Fact]
    public void A_workspace_operation_shows_the_message_before_Report_returns()
    {
        var operation = TestOperations.Create(1, "test", "/workspaces/1", "Starting...");

        RunWhereNothingPostedEverRuns(() => operation.ToOperationProgress().Report(new OperationProgress("Working...")));

        Assert.Equal("Working...", operation.DisplayMessage);
    }

    [Fact]
    public void A_job_handle_shows_the_message_before_Report_returns()
    {
        var job = new BackgroundJobHandle("/workspaces/1", "Starting...");

        RunWhereNothingPostedEverRuns(() => job.ToOperationProgress().Report(new OperationProgress("Working...")));

        Assert.Equal("Working...", job.DisplayMessage);
    }

    [Fact]
    public void The_Feature_overlay_adapter_reaches_the_overlay_and_the_caller_before_Report_returns()
    {
        var operation = TestOperations.Create(1, "create-feature", "/workspaces/1", "Creating feature...");
        var caller = new List<string>();

        RunWhereNothingPostedEverRuns(() =>
        {
            var progress = WorkspaceFeatureOperations.BindOverlayProgress(operation, new SynchronousOperationProgress(p => caller.Add(p.Message)));
            progress.Report(new OperationProgress("Synchronizing 1 repository that changed outside GrayMoon..."));
            progress.Report(new OperationProgress("Synchronized 1 of 1 repositories"));
        });

        Assert.Equal(["Synchronizing 1 repository that changed outside GrayMoon...", "Synchronized 1 of 1 repositories"], caller);
        Assert.Equal("Synchronized 1 of 1 repositories", operation.DisplayMessage);
    }

    [Fact]
    public void The_Workspace_repository_adapter_reaches_the_overlay_and_the_caller_before_Report_returns()
    {
        var operation = TestOperations.Create(1, "workspace-repository", "/workspaces/1", "Starting...");
        var caller = new List<string>();

        RunWhereNothingPostedEverRuns(() =>
            WorkspaceRepositoryOperations.BindProgress(operation, new SynchronousOperationProgress(p => caller.Add(p.Message)))
                .Report(new OperationProgress("Cloning...")));

        Assert.Equal(["Cloning..."], caller);
        Assert.Equal("Cloning...", operation.DisplayMessage);
    }

    /// <summary>
    /// Service code builds its own progress adapter on whatever thread the operation runs on. A <see cref="Progress{T}"/>
    /// there delivers late and out of order, so services and endpoints use <see cref="SynchronousOperationProgress"/>.
    /// A page may still create a <see cref="Progress{T}"/> on the dispatcher to get its callback back on the dispatcher.
    /// </summary>
    [Fact]
    public void Services_and_endpoints_do_not_build_operation_progress_on_Progress_of_T()
    {
        var folders = new[]
        {
            Path.Combine(ConventionSource.AppDirectory, "Services"),
            Path.Combine(ConventionSource.AppDirectory, "Api"),
            Path.Combine(ConventionSource.RepositoryRoot(), "src", "GrayMoon.Application"),
        };

        var offenders = folders
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => File.ReadAllText(file).Contains("new Progress<OperationProgress>", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(ConventionSource.RepositoryRoot(), file))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "Progress<OperationProgress> delivers a report later, on another thread. Use SynchronousOperationProgress:\n"
            + string.Join("\n", offenders));
    }

    /// <summary>
    /// Runs <paramref name="body"/> with a synchronization context that keeps everything posted to it and never runs
    /// it. Whatever is not delivered on the reporting thread is therefore not delivered at all, every time.
    /// </summary>
    private static void RunWhereNothingPostedEverRuns(Action body)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new HoldingContext());
        try
        {
            body();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class HoldingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }
}
