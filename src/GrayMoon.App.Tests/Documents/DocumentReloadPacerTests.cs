using GrayMoon.App.Services.Documents;

namespace GrayMoon.App.Tests.Documents;

/// <summary>When the Documents page reads the open document again. The harness does what the page does, on a clock the test moves.</summary>
public sealed class DocumentReloadPacerTests
{
    private sealed class Page : IDisposable
    {
        public readonly ManualClock Clock = new();
        public readonly DocumentReloadPacer Pacer;
        public int Reads;
        /// <summary>Set: a read ends at once. Not set: it runs until the test ends it.</summary>
        public bool ReadsEndAtOnce = true;

        public Page() => Pacer = new DocumentReloadPacer(Clock, OnDue);

        private void OnDue()
        {
            if (!Pacer.IsReloadDue())
                return;
            Reads++;
            Pacer.OnReloadStarted();
            if (ReadsEndAtOnce)
                Pacer.OnReloadEnded();
        }

        public void Advance(double seconds) => Clock.Advance(TimeSpan.FromSeconds(seconds));

        public void Dispose() => Pacer.Dispose();
    }

    [Fact]
    public void The_first_signal_is_answered_at_once()
    {
        using var page = new Page();
        page.Pacer.Signal();
        page.Advance(0.001);
        Assert.Equal(1, page.Reads);
    }

    [Fact]
    public void Constant_signals_give_one_read_every_two_seconds_and_the_last_one_is_read()
    {
        using var page = new Page();
        for (var i = 0; i < 100; i++)
        {
            page.Pacer.Signal();
            page.Advance(0.1);
        }

        Assert.InRange(page.Reads, 5, 6);
        var before = page.Reads;
        page.Pacer.Signal();
        page.Advance(2);
        Assert.Equal(before + 1, page.Reads);
        page.Advance(60);
        Assert.Equal(before + 1, page.Reads);
    }

    [Fact]
    public void A_signal_during_a_read_leads_to_one_more_read_after_it()
    {
        using var page = new Page { ReadsEndAtOnce = false };
        page.Pacer.Signal();
        page.Advance(0.001);
        page.Pacer.Signal();
        page.Pacer.Signal();
        page.Advance(10);
        Assert.Equal(1, page.Reads);

        page.Pacer.OnReloadEnded();
        page.Advance(0.001);
        Assert.Equal(2, page.Reads);
    }

    [Fact]
    public void A_hidden_tab_reads_once_when_it_is_shown_and_only_when_there_was_a_signal()
    {
        using var page = new Page();
        page.Pacer.SetHidden(true);
        page.Pacer.SetHidden(false);
        page.Advance(5);
        Assert.Equal(0, page.Reads);

        page.Pacer.SetHidden(true);
        page.Pacer.Signal();
        page.Pacer.Signal();
        page.Advance(60);
        Assert.Equal(0, page.Reads);

        page.Pacer.SetHidden(false);
        page.Advance(0.001);
        Assert.Equal(1, page.Reads);
        page.Advance(60);
        Assert.Equal(1, page.Reads);
    }

    [Fact]
    public void A_page_that_is_gone_reads_nothing()
    {
        var page = new Page();
        page.Pacer.Signal();
        page.Dispose();
        page.Pacer.Signal();
        page.Advance(10);
        Assert.False(page.Pacer.IsReloadDue());
        Assert.Equal(0, page.Reads);
    }
}
