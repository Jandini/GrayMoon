using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// When a part that lies over the map is visible (<c>activity-fade.js</c>). The clock and the timers are those of the test: <c>go(ms)</c> lets the time pass, and
/// each timer runs at its own time. The page has none here, so the module cannot use one of its own.
/// </summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivityFadeScriptTests
{
    private const string Clock = """
        var now = 0, timers = new Map(), next = 1, started = [], cancelled = [], written = [];
        function go(ms) {
            for (var until = now + ms, ran = 0; ; ran++) {
                if (ran > 100) throw new Error('The timers do not end.');
                var due = Array.from(timers).filter(function (t) { return t[1].at <= until; }).sort(function (a, b) { return a[1].at - b[1].at; })[0];
                if (!due) { now = until; return; }
                now = Math.max(now, due[1].at);
                timers.delete(due[0]);
                due[1].act();
            }
        }
        var fader = window.grayMoonActivity.fade.create({
            showMs: 3000, clock: function () { return now; },
            later: function (act, ms) { timers.set(next, { act: act, at: now + ms }); started.push(ms); return next++; },
            cancel: function (timer) { if (!timers.delete(timer)) throw new Error('no such timer: ' + timer); cancelled.push(timer); },
            write: function (isShown) { written.push([now, isShown, fader.isShown()]); }
        });
        """;

    private static ActivityScripts Fader(string script = "") => new ActivityScripts().Run(Script("activity-fade.js")).Run(Clock).Run(script);

    private static string Script(string name) => File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", name));

    /// <summary>The changes that were written: the time and whether the part is visible since then.</summary>
    private static string Written(ActivityScripts scripts) => scripts.Text("written.map(function (w) { return w[0] + ' ' + (w[1] ? 'shown' : 'faded'); }).join(', ')");

    private static int[] Started(ActivityScripts scripts) => scripts.Get<int[]>("started");

    [Fact]
    public void A_new_fader_is_faded_and_waits_for_nothing()
    {
        var scripts = Fader("go(10000);");

        Assert.False(scripts.Is("fader.isShown()"));
        Assert.Equal("", Written(scripts));
        Assert.Empty(Started(scripts));
    }

    // Rule 1 and rule 6.

    [Fact]
    public void A_reveal_shows_the_part_for_the_show_time()
    {
        var scripts = Fader("go(500); fader.reveal(); go(2999);");
        Assert.True(scripts.Is("fader.isShown()"));

        scripts.Run("go(1);");
        Assert.False(scripts.Is("fader.isShown()"));
        Assert.Equal("500 shown, 3500 faded", Written(scripts));
    }

    [Fact]
    public void After_the_fade_no_timer_is_left()
    {
        var scripts = Fader("fader.reveal(); go(3000);");
        Assert.False(scripts.Is("fader.isShown()"));
        Assert.Equal(0, scripts.Number("timers.size"));

        scripts.Run("go(60000);");
        Assert.Equal([3000], Started(scripts));
    }

    [Fact]
    public void A_reveal_during_a_hold_starts_no_timer()
    {
        var scripts = Fader("fader.hold('hover'); go(1000); fader.reveal(); go(60000);");

        Assert.True(scripts.Is("fader.isShown()"));
        Assert.Empty(Started(scripts));
    }

    // Rule 5.

    [Fact]
    public void A_new_reveal_starts_the_show_time_again_and_the_timer_goes_on_for_what_remains()
    {
        var scripts = Fader("fader.reveal(); go(1000); fader.reveal(); go(2999);");
        Assert.True(scripts.Is("fader.isShown()"));

        scripts.Run("go(1);");
        Assert.Equal("0 shown, 4000 faded", Written(scripts));
        Assert.Equal([3000, 1000], Started(scripts));
        Assert.Equal(0, scripts.Number("cancelled.length"));
    }

    [Fact]
    public void Many_reveals_have_one_timer()
    {
        // The cursor moves for five seconds, with an event every 10 ms.
        var scripts = Fader("var most = 0; for (var i = 0; i <= 500; i++) { fader.reveal(); most = Math.max(most, timers.size); go(10); }");

        Assert.Equal(1, scripts.Number("most"));
        Assert.Equal([3000, 2990], Started(scripts));
        Assert.Equal(0, scripts.Number("cancelled.length"));
        Assert.Equal("0 shown, 8000 faded", Written(scripts.Run("go(10000);")));
    }

    // Rule 2.

    [Fact]
    public void A_hold_shows_the_part_and_stops_the_fade()
    {
        var scripts = Fader("fader.hold('focus'); go(60000);");
        Assert.Equal("0 shown", Written(scripts));
        Assert.Empty(Started(scripts));

        scripts = Fader("fader.reveal(); go(2000); fader.hold('hover');");
        Assert.Equal(0, scripts.Number("timers.size"));
        Assert.True(scripts.Run("fader.hold('hover'); go(60000);").Is("fader.isShown()"));
        Assert.Equal(1, scripts.Number("cancelled.length"));
    }

    // Rule 3.

    [Fact]
    public void The_show_time_starts_again_when_the_last_hold_ends()
    {
        var scripts = Fader("fader.reveal(); go(1000); fader.hold('hover'); go(20000); fader.release('hover'); go(2999);");
        Assert.True(scripts.Is("fader.isShown()"));

        Assert.Equal("0 shown, 24000 faded", Written(scripts.Run("go(1);")));
        Assert.Equal([3000, 3000], Started(scripts));
    }

    [Fact]
    public void The_end_of_one_of_two_holds_starts_nothing()
    {
        var scripts = Fader("fader.hold('hover'); fader.hold('focus'); go(1000); fader.release('hover'); go(60000);");
        Assert.True(scripts.Is("fader.isShown()"));
        Assert.Empty(Started(scripts));

        Assert.Equal("0 shown, 64000 faded", Written(scripts.Run("fader.release('focus'); go(3000);")));
    }

    /// <summary>The id is that of a pointer, and 0 is one.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Each_id_of_a_kind_is_a_hold_of_its_own(int first, int second)
    {
        var scripts = Fader($"fader.hold('press', {first}); fader.hold('press', {second}); fader.release('press', {first}); go(60000);");
        Assert.True(scripts.Is("fader.isShown()"));
        Assert.Empty(Started(scripts));

        Assert.False(scripts.Run($"fader.release('press', {second}); go(3000);").Is("fader.isShown()"));
    }

    [Fact]
    public void Without_an_id_each_hold_of_the_kind_ends_and_no_other()
    {
        var scripts = Fader("fader.hold('press', 0); fader.hold('press', 7); fader.hold('touch', 7); fader.release('press'); go(60000);");
        Assert.True(scripts.Is("fader.isShown()"));
        Assert.Empty(Started(scripts));

        Assert.False(scripts.Run("fader.release('touch'); go(3000);").Is("fader.isShown()"));
        Assert.Equal([3000], Started(scripts));
    }

    [Fact]
    public void The_same_hold_twice_is_one_hold()
    {
        var scripts = Fader("fader.hold('hover'); fader.hold('hover'); fader.release('hover'); go(3000);");

        Assert.False(scripts.Is("fader.isShown()"));
    }

    // Rule 4.

    [Theory]
    [InlineData("fader.reveal();")]
    [InlineData("fader.hold('hover'); fader.hold('drag', 3);")]
    public void Conceal_fades_the_part_at_once_and_a_late_end_of_a_hold_changes_nothing(string before)
    {
        var scripts = Fader(before + "go(1000); fader.conceal();");
        Assert.Equal("0 shown, 1000 faded", Written(scripts));
        Assert.Equal(0, scripts.Number("timers.size"));

        scripts.Run("started = []; go(500); fader.release('hover'); fader.release('drag', 3); go(60000);");
        Assert.Equal("0 shown, 1000 faded", Written(scripts));
        Assert.Empty(Started(scripts));

        // No hold is left from before.
        Assert.Equal("0 shown, 1000 faded, 61500 shown, 64500 faded", Written(scripts.Run("fader.reveal(); go(10000);")));
    }

    // Rule 7.

    [Fact]
    public void Only_a_change_is_written_and_it_is_true_already_then()
    {
        var scripts = Fader("fader.conceal(); fader.reveal(); fader.reveal(); fader.hold('hover'); fader.reveal(); fader.release('hover'); go(3000); fader.conceal(); fader.hold('hover'); fader.conceal();");

        Assert.Equal("0 shown, 3000 faded, 3000 shown, 3000 faded", Written(scripts));
        Assert.True(scripts.Is("written.every(function (w) { return w[1] === w[2]; })"));
    }

    // Rule 8.

    [Theory]
    [InlineData("fader.release('hover');")]
    [InlineData("fader.release('press', 5);")]
    [InlineData("fader.hold('press', 1); fader.release('press', 1); go(2000); fader.release('press', 1);")]
    public void The_end_of_a_hold_that_is_not_there_does_nothing(string release)
    {
        var faded = Fader("fader.release('hover'); fader.release('press', 5); go(10000);");
        Assert.Equal("", Written(faded));
        Assert.Empty(Started(faded));

        // The show time of the last reveal, or of the hold that was there, does not start again.
        var shown = Fader("fader.reveal(); " + (release.Contains("hold", StringComparison.Ordinal) ? "" : "go(2000); ") + release + "go(10000);");
        Assert.Equal("0 shown, 3000 faded", Written(shown));
    }

    [Fact]
    public void Two_faders_know_nothing_of_each_other()
    {
        var scripts = Fader("var other = window.grayMoonActivity.fade.create({ showMs: 50, clock: function () { return now; }, later: function () { return 0; }, cancel: function () {}, write: function () {} }); other.hold('hover'); fader.reveal(); go(3000);");

        Assert.Equal([false, true], scripts.Get<bool[]>("[fader.isShown(), other.isShown()]"));
    }

    /// <summary>The host uses the module when it mounts. <see cref="HostScripts"/> loads the files by itself and does not see a missing line.</summary>
    [Theory]
    [InlineData("src/GrayMoon.App/Components/App.razor")]
    [InlineData("dev/activity-benchmark/page/live.html")]
    public void The_page_loads_the_module_before_the_host(string page)
    {
        var text = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "..", "..", page));
        var scripts = Regex.Matches(text, "<script src=\"[^\"]*js/activity/(activity-\\w+\\.js)\"></script>").Select(m => m.Groups[1].Value).ToList();

        Assert.Single(scripts, "activity-fade.js");
        Assert.True(scripts.IndexOf("activity-fade.js") < scripts.IndexOf("activity-host.js"));
    }
}
