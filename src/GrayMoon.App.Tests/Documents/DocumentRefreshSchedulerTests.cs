using GrayMoon.App.Services.Documents;

namespace GrayMoon.App.Tests.Documents;

/// <summary>When the Documents page scans by itself. The harness does what the page does, on a clock the test moves.</summary>
public sealed class DocumentRefreshSchedulerTests
{
    private static TimeSpan Seconds(double value) => TimeSpan.FromSeconds(value);

    /// <summary>The page's side: it starts a scan when one is due, and the test says when that scan ends.</summary>
    private sealed class Page : IDisposable
    {
        public readonly ManualClock Clock = new();
        public readonly DocumentRefreshScheduler Scheduler;
        public readonly List<TimeSpan> Scans = [];
        private readonly DateTimeOffset _opened;
        private long _scanStartTicks;

        /// <summary>Set: a scan ends by itself after no time. Null: it runs until <see cref="EndScan"/>.</summary>
        public bool ScansEndAtOnce = true;
        public string? Failure;

        public Page()
        {
            _opened = Clock.GetUtcNow();
            Scheduler = new DocumentRefreshScheduler(Clock, OnDue);
        }

        public TimeSpan Now => Clock.GetUtcNow() - _opened;

        /// <summary>A catalog that was scanned just now.</summary>
        public Page Open()
        {
            Scheduler.OnCatalogRead(Clock.GetUtcNow().UtcTicks);
            return this;
        }

        public void Change() => Scheduler.OnGitStatus(Clock.GetUtcNow().UtcTicks + 1);

        public void StartScan()
        {
            Scans.Add(Now);
            _scanStartTicks = Clock.GetUtcNow().UtcTicks;
            Scheduler.OnScanStarted();
            if (ScansEndAtOnce)
                EndScan();
        }

        public void EndScan()
        {
            if (Failure is null)
                Scheduler.OnCatalogRead(_scanStartTicks + 1);
            Scheduler.OnScanEnded(Failure);
        }

        private void OnDue()
        {
            if (Scheduler.IsScanDue())
                StartScan();
        }

        public void Dispose() => Scheduler.Dispose();
    }

    [Fact]
    public void A_status_newer_than_the_start_of_the_last_scan_marks_the_list_as_behind_and_an_older_or_equal_one_does_not()
    {
        using var page = new Page();
        var scan = page.Clock.GetUtcNow().UtcTicks;

        page.Scheduler.OnGitStatus(scan);
        Assert.False(page.Scheduler.IsBehind);

        page.Scheduler.OnCatalogRead(scan);
        Assert.False(page.Scheduler.IsBehind);
        page.Clock.Advance(Seconds(60));
        Assert.Empty(page.Scans);

        page.Scheduler.OnGitStatus(scan + 1);
        Assert.True(page.Scheduler.IsBehind);

        // A failed or late read of the projection does not take the mark away.
        page.Scheduler.OnGitStatus(null);
        page.Scheduler.OnGitStatus(scan - 1);
        Assert.True(page.Scheduler.IsBehind);
    }

    [Fact]
    public void A_change_stored_while_the_page_was_closed_is_scanned_after_the_same_delay()
    {
        using var page = new Page();
        page.Change();
        page.Clock.Advance(Seconds(10));
        Assert.Empty(page.Scans);

        page.Scheduler.OnCatalogRead(null);
        page.Clock.Advance(Seconds(2.9));
        Assert.Empty(page.Scans);
        page.Clock.Advance(Seconds(0.1));

        Assert.Equal(Seconds(13), Assert.Single(page.Scans));
        Assert.False(page.Scheduler.IsBehind);
    }

    [Fact]
    public void Constant_changes_still_give_a_scan_after_three_seconds_and_never_two_within_the_gap()
    {
        using var page = new Page().Open();
        for (var i = 0; i < 400; i++)
        {
            page.Change();
            page.Clock.Advance(Seconds(0.1));
        }

        Assert.Equal([Seconds(3), Seconds(18), Seconds(33)], page.Scans);
    }

    [Fact]
    public void The_gap_after_a_slow_scan_is_ten_times_its_duration()
    {
        using var page = new Page { ScansEndAtOnce = false }.Open();
        page.Change();
        page.Clock.Advance(Seconds(3));
        page.Clock.Advance(Seconds(4));
        page.Change();
        page.EndScan();

        page.Clock.Advance(Seconds(39.9));
        Assert.Single(page.Scans);
        page.Clock.Advance(Seconds(0.1));

        Assert.Equal([Seconds(3), Seconds(47)], page.Scans);
    }

    [Fact]
    public void A_change_during_a_scan_leads_to_one_more_scan()
    {
        using var page = new Page { ScansEndAtOnce = false }.Open();
        page.Change();
        page.Clock.Advance(Seconds(3));
        page.Clock.Advance(Seconds(1));
        page.Change();
        page.Clock.Advance(Seconds(30));
        Assert.Single(page.Scans);

        page.ScansEndAtOnce = true;
        page.EndScan();
        Assert.True(page.Scheduler.IsBehind);
        page.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(2, page.Scans.Count);
        Assert.False(page.Scheduler.IsBehind);
    }

    /// <summary>Refresh reads the Git status first and scans after it, so its own status is older than its scan.</summary>
    [Fact]
    public void Refresh_does_not_trigger_an_automatic_scan_during_or_after_itself()
    {
        using var page = new Page().Open();
        page.Scheduler.Hold();
        page.Change();
        page.Clock.Advance(Seconds(20));
        Assert.Empty(page.Scans);

        page.StartScan();
        page.Scheduler.Release();
        page.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(Seconds(20), Assert.Single(page.Scans));
    }

    [Fact]
    public void A_refresh_that_ends_without_a_scan_gives_the_planned_scan_back()
    {
        using var page = new Page().Open();
        page.Change();
        page.Scheduler.Hold();
        page.Clock.Advance(Seconds(10));
        Assert.Empty(page.Scans);

        page.Scheduler.Release();
        page.Clock.Advance(TimeSpan.Zero);

        Assert.Single(page.Scans);
    }

    [Fact]
    public void A_failed_automatic_scan_is_not_repeated_until_a_scan_succeeds()
    {
        using var page = new Page { Failure = "The index is busy." }.Open();
        page.Change();
        page.Clock.Advance(Seconds(3));
        page.Change();
        page.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Single(page.Scans);
        Assert.True(page.Scheduler.IsBehind);
        Assert.Equal("The index is busy.", page.Scheduler.StoppedReason);

        page.Failure = null;
        page.StartScan();
        Assert.Null(page.Scheduler.StoppedReason);
        page.Clock.Advance(Seconds(1));
        page.Change();
        page.Clock.Advance(Seconds(14));

        Assert.Equal(3, page.Scans.Count);
    }

    [Fact]
    public void A_hidden_tab_does_not_scan_and_scans_once_when_it_is_shown()
    {
        using var page = new Page().Open();
        page.Scheduler.SetHidden(true);
        for (var i = 0; i < 20; i++)
        {
            page.Change();
            page.Clock.Advance(Seconds(10));
        }

        Assert.Empty(page.Scans);
        Assert.True(page.Scheduler.IsBehind);

        page.Scheduler.SetHidden(false);
        page.Clock.Advance(TimeSpan.Zero);
        Assert.Single(page.Scans);
        page.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Single(page.Scans);
    }

    [Fact]
    public void A_planned_scan_of_one_context_never_runs_for_another()
    {
        using var page = new Page().Open();
        page.Change();
        page.Clock.Advance(Seconds(2.9));

        page.Scheduler.Reset();
        // A callback of the old plan that was already on its way finds nothing to do.
        Assert.False(page.Scheduler.IsScanDue());
        page.Open();
        page.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Empty(page.Scans);
        Assert.False(page.Scheduler.IsBehind);
    }

    [Fact]
    public void Another_context_starts_with_automatic_scans_on_and_a_hidden_tab_stays_hidden()
    {
        using var page = new Page { Failure = "Failed." }.Open();
        page.Change();
        page.Clock.Advance(Seconds(3));
        page.Scheduler.SetHidden(true);

        page.Failure = null;
        page.Scheduler.Reset();
        Assert.Null(page.Scheduler.StoppedReason);
        page.Open();
        page.Change();
        page.Clock.Advance(Seconds(10));
        Assert.Single(page.Scans);

        page.Scheduler.SetHidden(false);
        page.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(2, page.Scans.Count);
    }

    [Fact]
    public void Nothing_runs_after_the_page_was_left()
    {
        var page = new Page().Open();
        page.Change();
        page.Dispose();
        page.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Empty(page.Scans);
        Assert.False(page.Scheduler.IsScanDue());
        page.Scheduler.SetHidden(true);
    }
}
