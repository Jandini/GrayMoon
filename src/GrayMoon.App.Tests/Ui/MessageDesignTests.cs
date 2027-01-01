using RepositoriesPage = GrayMoon.App.Components.Pages.Repositories;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;

namespace GrayMoon.App.Tests.Ui;

/// <summary>
/// The message design: callouts with a bold summary and a gray detail, page strips, the bottom-right corner (toasts,
/// results, the Worker card, at most 3 items) and the Worker refusal that brings the card back.
/// </summary>
public sealed class MessageDesignTests
{
    [Theory]
    [InlineData("Push failed. The remote refused it.", "Push failed.", "The remote refused it.")]
    [InlineData("Push stopped\nLevel 2: timeout", "Push stopped", "Level 2: timeout")]
    [InlineData("Only one sentence.", "Only one sentence.", null)]
    [InlineData("Use e.g. the default branch. Then retry.", "Use e.g. the default branch.", "Then retry.")]
    [InlineData("Version 1.2.3 is out", "Version 1.2.3 is out", null)]
    public void A_message_splits_into_a_summary_and_a_detail(string text, string summary, string? detail)
    {
        Assert.Equal((summary, detail), MessageText.Split(text));
    }

    [Fact]
    public void An_empty_message_has_no_summary()
    {
        Assert.Equal((string.Empty, (string?)null), MessageText.Split("  "));
    }

    [Fact]
    public void Each_severity_has_its_full_callout_class()
    {
        Assert.Equal("gm-callout gm-callout--error", MessageText.CalloutClass(MessageSeverity.Error));
        Assert.Equal("gm-callout gm-callout--warning", MessageText.CalloutClass(MessageSeverity.Warning));
        Assert.Equal("gm-callout gm-callout--success", MessageText.CalloutClass(MessageSeverity.Success));
        Assert.Equal("gm-callout gm-callout--info", MessageText.CalloutClass(MessageSeverity.Info));
    }

    [Fact]
    public void Toasts_stack_and_close_one_by_one()
    {
        var toasts = new ToastService();
        toasts.Show("Copied.");
        toasts.ShowError("Push failed.");

        Assert.Equal(["Copied.", "Push failed."], toasts.Toasts.Select(t => t.Message));
        Assert.Equal([ToastService.PlainDurationMs, ToastService.LongDurationMs], toasts.Toasts.Select(t => t.DurationMs));

        toasts.Dismiss(toasts.Toasts[1].Id);

        Assert.Equal("Copied.", Assert.Single(toasts.Toasts).Message);
        Assert.False(toasts.IsError);
    }

    [Fact]
    public void A_plain_toast_is_neutral_and_short_an_error_or_warning_is_long()
    {
        Assert.Equal(2_500, ToastService.DurationFor(MessageSeverity.Info));
        Assert.Equal(6_000, ToastService.DurationFor(MessageSeverity.Error));
        Assert.Equal(6_000, ToastService.DurationFor(MessageSeverity.Warning));

        var toasts = new ToastService();
        toasts.Show("Copied.");
        Assert.Equal(MessageSeverity.Info, toasts.Toasts[0].Severity);
    }

    [Fact]
    public void Only_the_newest_toasts_are_kept()
    {
        var toasts = new ToastService();
        for (var i = 1; i <= ToastService.MaxToasts + 2; i++)
            toasts.Show($"t{i}");

        Assert.Equal(ToastService.MaxToasts, toasts.Toasts.Count);
        Assert.Equal("t3", toasts.Toasts[0].Message);
    }

    [Fact]
    public void The_corner_shows_at_most_three_items_and_the_fixed_ones_never_fold()
    {
        Assert.Equal(3, MessageCornerService.VisibleFoldable(foldable: 5, fixedCount: 0, expanded: false));
        Assert.Equal(2, MessageCornerService.VisibleFoldable(foldable: 5, fixedCount: 1, expanded: false));
        Assert.Equal(0, MessageCornerService.VisibleFoldable(foldable: 5, fixedCount: 4, expanded: false));
        Assert.Equal(1, MessageCornerService.VisibleFoldable(foldable: 1, fixedCount: 0, expanded: false));
        Assert.Equal(5, MessageCornerService.VisibleFoldable(foldable: 5, fixedCount: 1, expanded: true));
    }

    [Fact]
    public void A_result_replaces_the_one_with_its_key_and_closing_runs_its_close_action()
    {
        var corner = new MessageCornerService();
        var changes = 0;
        corner.Changed += () => changes++;
        var closed = 0;
        var at = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

        corner.Post(new CornerResult("push", MessageSeverity.Error, "Push stopped", null, [CornerLine.Parse("a: failed")], at, () => closed++));
        corner.Post(new CornerResult("push", MessageSeverity.Error, "Push stopped", null, [CornerLine.Parse("b: failed")], at, () => closed++));

        Assert.Equal([new CornerLine("b", "failed")], Assert.Single(corner.Results).Lines);
        Assert.Equal(2, changes);

        corner.Close("push");

        Assert.Empty(corner.Results);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void A_corner_line_is_a_name_and_a_gray_detail_without_a_bullet()
    {
        Assert.Equal(new CornerLine("Level 2", "Package wait timed out."), CornerLine.Parse("Level 2: Package wait timed out."));
        Assert.Equal(new CornerLine("No separator here"), CornerLine.Parse("No separator here"));
        Assert.Equal("acme / old to new", new CornerLine("old", Owner: "acme", RenamedTo: "new").ToString());

        var corner = File.ReadAllText(Path.Combine(Conventions.ConventionSource.AppDirectory, "Components", "Shared", "MessageCorner.razor"));
        Assert.DoesNotContain("<ul", corner, StringComparison.Ordinal);
        Assert.DoesNotContain("<li", corner, StringComparison.Ordinal);
    }

    [Fact]
    public void Posting_an_unchanged_result_again_changes_nothing()
    {
        var corner = new MessageCornerService();
        var at = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        corner.Post(new CornerResult("push", MessageSeverity.Error, "Push stopped", null, [CornerLine.Parse("a: failed")], at));
        var changes = 0;
        corner.Changed += () => changes++;

        corner.Post(new CornerResult("push", MessageSeverity.Error, "Push stopped", null, new List<CornerLine> { new("a", "failed") }, at));
        corner.Remove("other");
        corner.SetFixedCount("worker", 0);
        corner.SetFixedCount("worker", 0);

        Assert.Equal(1, changes);
    }

    [Fact]
    public void Removing_a_result_does_not_run_its_close_action()
    {
        var corner = new MessageCornerService();
        var closed = 0;
        corner.Post(new CornerResult("k", MessageSeverity.Error, "t", null, [], DateTime.UtcNow, () => closed++));

        corner.Remove("k");

        Assert.Empty(corner.Results);
        Assert.Equal(0, closed);
    }

    [Fact]
    public void The_fixed_count_adds_up_every_part()
    {
        var corner = new MessageCornerService();
        corner.SetFixedCount("worker", 1);
        corner.SetFixedCount("workspace-actions", 2);

        Assert.Equal(3, corner.FixedCount);
    }

    [Fact]
    public void The_worker_card_waits_for_the_startup_grace_then_shows_while_the_worker_is_away()
    {
        using var notice = NewNotice(connected: false, out _);

        Assert.False(notice.IsVisible);
        notice.Arm();
        Assert.True(notice.IsVisible);
    }

    [Fact]
    public void A_closed_worker_card_comes_back_with_its_outline_when_an_action_is_refused()
    {
        using var notice = NewNotice(connected: false, out _);
        notice.Arm();
        notice.Close();
        Assert.False(notice.IsVisible);

        Assert.True(notice.RefuseIfUnavailable());

        Assert.True(notice.IsVisible);
        Assert.Equal(1, notice.Attention);
    }

    [Fact]
    public void A_refused_action_shows_the_card_even_during_the_startup_grace()
    {
        using var notice = NewNotice(connected: false, out _);

        Assert.True(notice.RefuseIfUnavailable());

        Assert.True(notice.IsVisible);
    }

    [Fact]
    public void An_action_runs_and_no_card_shows_while_the_worker_is_connected()
    {
        using var notice = NewNotice(connected: true, out _);
        notice.Arm();

        Assert.False(notice.RefuseIfUnavailable());
        Assert.False(notice.IsVisible);
        Assert.Equal(0, notice.Attention);
    }

    [Fact]
    public void A_reconnect_reopens_a_closed_card_for_the_next_drop()
    {
        using var notice = NewNotice(connected: false, out var tracker);
        notice.Arm();
        notice.Close();

        tracker.OnWorkerConnected("c1");
        tracker.OnWorkerDisconnected("c1");

        Assert.True(notice.IsVisible);
    }

    [Fact]
    public void The_worker_notice_removes_its_subscription()
    {
        var notice = NewNotice(connected: false, out var tracker);
        var changes = 0;
        notice.Changed += () => changes++;

        notice.Dispose();
        tracker.OnWorkerConnected("c1");

        Assert.Equal(0, changes);
    }

    [Theory]
    [InlineData("Worker not connected. Start the GrayMoon Worker to sync repositories.", true)]
    [InlineData("Sync failed. The GrayMoon Worker is not connected. Start the Worker and try again.", true)]
    [InlineData("Could not read graymoon.json: Worker not connected. Start the GrayMoon Worker to sync repositories.", true)]
    [InlineData("Search failed. Is the worker running?", true)]
    [InlineData("Worker is offline, showing state from 11:40", true)]
    [InlineData("Could not check this repository. Make sure the Worker is running, then try again.", true)]
    [InlineData("Fetch failed. Return to default was aborted.", false)]
    [InlineData("Worker needs an update", false)]
    [InlineData(null, false)]
    public void A_message_that_says_the_worker_is_not_connected_is_recognized(string? text, bool expected)
    {
        Assert.Equal(expected, MessageText.IsWorkerUnavailable(text));
        Assert.True(MessageText.IsWorkerUnavailable(new GrayMoon.Abstractions.Exceptions.WorkerNotConnectedException().Message));
    }

    [Fact]
    public void A_worker_message_is_taken_over_by_the_worker_card()
    {
        using var notice = NewNotice(connected: false, out _);
        notice.Arm();
        notice.Close();

        Assert.True(notice.TakeOver("Sync failed. The GrayMoon Worker is not connected.", MessageSeverity.Error));

        Assert.True(notice.IsVisible);
        Assert.Equal(1, notice.Attention);
    }

    [Fact]
    public void Another_error_while_the_worker_is_away_shows_and_brings_the_card_beside_it()
    {
        using var notice = NewNotice(connected: false, out _);

        Assert.False(notice.TakeOver("Fetch failed. Return to default was aborted.", MessageSeverity.Error));
        Assert.Equal(1, notice.Attention);

        // A warning or a plain message does not call the card back.
        Assert.False(notice.TakeOver("Workspace definition changed.", MessageSeverity.Warning));
        Assert.False(notice.TakeOver("Copied.", MessageSeverity.Info));
        Assert.Equal(1, notice.Attention);
    }

    [Fact]
    public void An_error_while_the_worker_is_connected_only_shows()
    {
        using var notice = NewNotice(connected: true, out _);

        Assert.False(notice.TakeOver("Push failed. The remote refused it.", MessageSeverity.Error));
        // A stale worker message is still not shown, but the card stays away.
        Assert.True(notice.TakeOver("Worker not connected.", MessageSeverity.Error));
        Assert.False(notice.IsVisible);
        Assert.Equal(0, notice.Attention);
    }

    [Fact]
    public void A_worker_toast_is_not_shown_and_the_worker_card_comes_instead()
    {
        using var notice = NewNotice(connected: false, out _);
        var toasts = new ToastService(notice);

        toasts.ShowError("Restore failed. The GrayMoon Worker is not connected. Start the Worker and try again.");
        Assert.Empty(toasts.Toasts);
        Assert.True(notice.IsVisible);

        toasts.ShowError("Fetch failed. Return to default was aborted.");
        Assert.Equal("Fetch failed. Return to default was aborted.", Assert.Single(toasts.Toasts).Message);
        Assert.Equal(2, notice.Attention);
    }

    [Fact]
    public void A_corner_result_that_only_says_the_worker_is_away_is_not_posted()
    {
        var corner = new MessageCornerService();
        var at = DateTime.UtcNow;

        corner.Post(new CornerResult("push", MessageSeverity.Error, "Push stopped", null, [CornerLine.Parse("api: Worker not connected."), CornerLine.Parse("web: Worker not connected.")], at));
        corner.Post(new CornerResult("sync", MessageSeverity.Error, "Sync failed", "Worker not connected.", [], at));
        Assert.Empty(corner.Results);

        corner.Post(new CornerResult("push", MessageSeverity.Error, "Push stopped", null, [CornerLine.Parse("api: Worker not connected."), CornerLine.Parse("web: rejected")], at));
        Assert.Single(corner.Results);
    }

    private static WorkerNoticeService NewNotice(bool connected, out WorkerConnectionTracker tracker)
    {
        tracker = new WorkerConnectionTracker(appSemVer: null);
        return new WorkerNoticeService(tracker, new FakeWorkerBridge { IsWorkerConnected = connected });
    }

    [Fact]
    public void An_operation_outcome_gives_the_corner_a_title_and_one_line_per_failure()
    {
        var outcome = new WorkspaceOperationOutcome(
            "Push",
            DateTime.UtcNow,
            new Dictionary<int, string> { [7] = "rejected\nmore detail" },
            new Dictionary<int, string> { [2] = "Package wait timed out." });

        Assert.Equal("Push stopped", outcome.Title);
        Assert.Equal(["Level 2: Package wait timed out.", "repo: rejected"], outcome.DescribeLines(_ => "repo"));
        Assert.Equal("Push stopped. Level 2: Package wait timed out.\nrepo: rejected", outcome.Describe(_ => "repo"));
    }

    [Fact]
    public void A_repository_fetch_reports_its_errors_renames_and_kept_repositories_as_corner_results()
    {
        var at = DateTime.UtcNow;
        var results = RepositoriesPage.BuildFetchResults(
            [new ConnectorFetchError { ConnectorName = "github", Message = "Bad credentials" }],
            [new RenamedRepositoryInfo { OrgName = "acme", OldName = "old", NewName = "new" }],
            [new KeptRepositoryInfo { RepositoryName = "gone", WorkspaceNames = ["Main", "Docs"] }],
            at);

        Assert.Equal(RepositoriesPage.FetchResultKeys, results.Select(r => r.Key));
        Assert.Equal([MessageSeverity.Error, MessageSeverity.Warning, MessageSeverity.Warning], results.Select(r => r.Severity));
        Assert.Equal([new CornerLine("github", "Bad credentials")], results[0].Lines);
        // A rename is the old name, the owner and the new name: the corner shows "acme / old" with an arrow to "new", not "->".
        Assert.Equal([new CornerLine("old", Owner: "acme", RenamedTo: "new")], results[1].Lines);
        Assert.Equal([new CornerLine("gone", "Used by Main, Docs")], results[2].Lines);
        Assert.DoesNotContain(results.SelectMany(r => r.Lines), line => line.ToString().Contains("->", StringComparison.Ordinal));
        Assert.All(results, r => Assert.Equal(at, r.AtUtc));
    }

    [Fact]
    public void A_clean_repository_fetch_reports_nothing()
    {
        Assert.Empty(RepositoriesPage.BuildFetchResults([], [], [], DateTime.UtcNow));
    }

    [Fact]
    public void An_unavailable_page_says_why_in_one_sentence()
    {
        Assert.Equal(string.Empty, WorkspacePageAccess.GetUnavailableDetail(WorkspacePageAccessOutcome.Available));
        Assert.Contains("profile", WorkspacePageAccess.GetUnavailableDetail(WorkspacePageAccessOutcome.NotAvailable), StringComparison.Ordinal);
        Assert.Contains("removed", WorkspacePageAccess.GetUnavailableDetail(WorkspacePageAccessOutcome.WorkspaceNotFound), StringComparison.Ordinal);
    }
}
