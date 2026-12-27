using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>What <c>activity-host.js</c> tells <c>activity-sound.js</c> and when.</summary>
public sealed class ActivitySoundHostScriptTests
{
    /// <summary>`told`: the calls of the sound; `fed`: how many steps each answer had, and the state. `sound`: the one of the map that was mounted last.</summary>
    private const string Listening = """
        var Sound = window.grayMoonActivity.sound, told = [], fed = [], sound = null, broken = '', contexts = [];
        window.AudioContext = function () { return gmContext(); };
        (function () {
            var create = Sound.create; Sound.create = function (o) { return sound = create(o); };
            ['setOn', 'unlock', 'start', 'setVisible', 'feed', 'move', 'tune', 'dispose'].forEach(function (name) {
                var act = Sound[name];
                Sound[name] = function (_, playback, result, status) {
                    told.push(name);
                    if (name === 'feed') fed.push(result.steps.length + ' ' + status.state + (_.isHidden ? ' hidden' : ''));
                    if (name === broken) throw new Error('the sound is broken');
                    return act.apply(null, arguments);
                };
            });
        })();
        function count(name) { return told.filter(function (t) { return t === name; }).length; }
        /** The browser shows no frame from here on, and commits are played in the next tick. */
        function gmWithoutFrames() { world.frames.clear(); fed = []; told = []; for (var i = 0; i < 12; i++) { world.now += 200; motion.fire('change'); } }
        """;

    internal static HostScripts Host(string data = "gmThree('g1', 6)") => new HostScripts(data).Run(ActivitySoundScriptTests.Audio).Run(Listening);

    [Fact]
    public void While_it_is_off_a_story_makes_no_engine_and_no_call()
    {
        var host = Host().Open().Run("told = []; host.replay();").Go(3000).Run("host.zoom(1);").Go(300).Run("host.pause(); host.next();").Go(300);

        Assert.True(host.Number("drawing.draws") > 50);
        Assert.False(host.Is("last().isSoundOn"));
        Assert.Equal(0, host.Number("contexts.length"));
        // `unlock` is asked when the person presses something, never in a frame.
        Assert.Equal(["start"], host.Get<string[]>("Array.from(new Set(told))"));
    }

    [Fact]
    public void The_choice_is_kept_for_every_context_and_waits_for_the_person()
    {
        var host = Host().Open().Run("key('m');").Go();
        Assert.True(host.Is("last().isSoundOn"));
        Assert.Equal("1", host.Text("stored.get('graymoon.activity.v1.sound')"));
        Assert.Equal(1, host.Number("contexts.length"));

        host.Run("host.dispose();").Run("contexts = []; gmMount(2);").Go();
        Assert.True(host.Is("last().isSoundOn"));
        Assert.Equal(0, host.Number("contexts.length")); // no press yet
        host.Run("root.fire('pointerup', { target: parts.stage });").Go();
        Assert.Equal(1, host.Number("contexts.length"));

        host.Run("host.setSound(false);").Go();
        Assert.Equal("0", host.Text("stored.get('graymoon.activity.v1.sound')"));
        Assert.False(host.Is("last().isSoundOn"));
    }

    [Fact]
    public void A_story_sounds_the_same_when_the_map_shows_one_commit_at_a_time()
    {
        static string Heard(string choice)
        {
            var host = Host().Open().Run($"host.setShowsCommit({choice}); key('m');").Go().Run("told = []; fed = []; host.replay();").Go(6000);
            Assert.Equal(choice, host.Text("'' + last().showsCommit"));
            Assert.True(host.Is("fed.some(function (f) { return /^[1-9]/.test(f); })"));
            return host.Text("told.join() + ' | ' + fed.join()");
        }
        Assert.Equal(Heard("false"), Heard("true"));
    }

    [Fact]
    public void A_story_that_begins_by_itself_is_silent_until_the_person_asks_for_it()
    {
        var host = Host().Run("stored.set('graymoon.activity.v1.sound', '1');").Open().Run("root.fire('pointerup', { target: parts.stage });").Go();
        Assert.Equal("Playing", host.Text("last().playback.state"));
        Assert.False(host.Is("sound.isReplay"));

        host.Run("host.play();").Go();
        Assert.True(host.Is("sound.isReplay"));
        host.Run("host.pause();");
        Assert.False(host.Is("sound.isReplay"));
        host.Run("host.play();");
        Assert.True(host.Is("sound.isReplay"));
        // To its end.
        host.Run("host.replay();");
        Assert.True(host.Is("sound.isReplay"));
        host.Go(60000);
        Assert.Equal("Live", host.Text("last().playback.state"));
        Assert.False(host.Is("sound.isReplay"));
    }

    [Fact]
    public void Switched_on_in_a_running_story_it_is_heard_from_there_and_in_live_it_is_not()
    {
        var host = Host().Open().Run("host.setSound(true);");
        Assert.True(host.Is("sound.isReplay"));

        host = Host().Open().Run("host.goLive();").Go(60000).Run("host.setSound(true);");
        Assert.Equal("Live", host.Text("last().playback.state"));
        Assert.False(host.Is("sound.isReplay"));

        // Also while a new commit is on its way there.
        host.Run("host.setSound(false); server.data = gmThree('g2', 7); host.load();");
        for (var i = 0; i < 40 && host.Number("last().playback.stepCount") == 6; i++)
            host.Go(16);
        host.Run("told = []; host.setSound(true);");
        Assert.Equal("Live", host.Text("last().playback.state"));
        Assert.Equal(0, host.Number("count('start')"));
    }

    [Fact]
    public void A_mistake_in_the_sound_is_seen_and_the_map_goes_on()
    {
        var host = Host().Open().Run("host.setSound(true); broken = 'feed'; var seen = 0, turn = gmTurn; gmTurn = function (ms) { try { turn(ms); } catch (e) { if (e.message !== 'the sound is broken') throw e; seen++; } }; var before = drawing.draws, position = last().playback.atEnd;").Go(60000);

        Assert.True(host.Number("seen") > 1);
        Assert.True(host.Number("drawing.draws - before") > 50);
        Assert.False(host.Is("position"));
        Assert.True(host.Is("last().playback.atEnd"));
    }

    [Fact]
    public void A_mistake_in_the_sound_keeps_no_new_data_away_when_the_view_is_back()
    {
        var host = Host().Open().Run("host.setSound(true); page.hidden = true; page.fire('visibilitychange'); server.data = gmThree('g2', 7); host.load();").Go()
            .Run("broken = 'setVisible'; page.hidden = false; var seen = ''; try { page.fire('visibilitychange'); } catch (e) { seen = e.message; }").Go(1000);

        Assert.Equal("the sound is broken", host.Text("seen"));
        Assert.Equal(21, host.Number("last().stepCount"));
        Assert.True(host.Number("world.frames.size") > 0);
    }

    [Fact]
    public void A_mistake_in_the_sound_leaves_nothing_of_a_map_that_ends()
    {
        var host = Host().Open().Run("host.setSound(true); broken = 'dispose'; var seen = ''; try { host.dispose(); } catch (e) { seen = e.message; } told = [];").Go(300);

        Assert.Equal("the sound is broken", host.Text("seen"));
        Assert.Equal([0, 0, 0, 1], host.Get<int[]>("[world.frames.size, world.timers.size, world.observers, drawing.ended]"));
        host.Run("key('m'); page.fire('visibilitychange');");
        Assert.Equal(0, host.Number("told.length"));
    }

    [Fact]
    public void A_commit_that_came_while_the_view_was_hidden_is_no_bell_when_it_is_back()
    {
        // The data was asked for before the view was hidden, and came afterwards.
        var host = Host().Open().Run("host.goLive();").Go(60000).Run("host.setSound(true);").Go(10000)
            .Run("server.data = gmThree('g2', 7); host.load(); page.hidden = true; page.fire('visibilitychange');").Go(3000).Run("fed = []; page.hidden = false; page.fire('visibilitychange');").Go(500);

        Assert.Equal(21, host.Number("last().stepCount"));
        Assert.Equal([], host.Get<string[]>("fed.filter(function (f) { return f[0] !== '0' && f.indexOf('hidden') < 0; })"));
        Assert.Equal(0, host.Number("sound.graph.voices.length"));
    }

    /// <summary>What is made up for after the return was not made just now: it gets no fresh mark, and no bell. The next commit has one again.</summary>
    [Fact]
    public void Commits_that_are_made_up_for_after_the_return_are_no_bells()
    {
        var host = Host().Open().Run("host.goLive();").Go(60000).Run("host.setSound(true);").Go(10000)
            .Run("page.hidden = true; page.fire('visibilitychange'); server.data = gmThree('g2', 7); host.load();").Go(3000).Run("fed = []; page.hidden = false; page.fire('visibilitychange');").Go(5000);

        Assert.Equal(21, host.Number("last().stepCount"));
        Assert.Equal([], host.Get<string[]>("fed.filter(function (f) { return f[0] !== '0'; })"));
        Assert.Equal(0, host.Number("sound.graph.voices.length"));

        host.Run("fed = []; server.data = gmThree('g3', 8); host.load();").Go(5000);
        Assert.NotEmpty(host.Get<string[]>("fed.filter(function (f) { return f[0] !== '0'; })"));

        // The person can still ask for one of them.
        host.Run("page.hidden = true; page.fire('visibilitychange'); server.data = gmThree('g4', 9); host.load(); page.hidden = false; page.fire('visibilitychange');").Go(5000).Run("fed = []; host.previous();").Go(300).Run("host.next();").Go(300);
        Assert.NotEmpty(host.Get<string[]>("fed.filter(function (f) { return f === '1 Paused' || f === '1 Live'; })"));
    }

    /// <summary>For the sound they stay made up for until they are read, also when the first try fails. After that a commit is one of now.</summary>
    [Fact]
    public void Commits_are_made_up_for_also_when_the_first_read_after_the_return_fails()
    {
        var host = Host().Open().Run("host.goLive();").Go(60000).Run("host.setSound(true);").Go(10000)
            .Run("page.hidden = true; page.fire('visibilitychange'); server.data = gmThree('g2', 7); host.load(); server.change = function (url) { return /manifest$/.test(url) ? { status: 500, body: { detail: 'Not now.' } } : null; };").Go(3000)
            .Run("fed = []; page.hidden = false; page.fire('visibilitychange');").Go(3000);
        Assert.Equal(18, host.Number("last().stepCount"));

        host.Run("server.change = function () { return null; }; host.load();").Go(5000);
        Assert.Equal(21, host.Number("last().stepCount"));
        Assert.Equal([], host.Get<string[]>("fed.filter(function (f) { return f[0] !== '0'; })"));
        host.Run("fed = []; server.data = gmThree('g3', 8); host.load();").Go(5000);
        Assert.NotEmpty(host.Get<string[]>("fed.filter(function (f) { return f[0] !== '0'; })"));
    }

    /// <summary>`again`: more came while the view was hidden, and is read after the first answer.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Commits_of_a_read_that_began_before_the_view_was_hidden_are_no_bells_after_the_return(bool again)
    {
        var host = Host().Open().Run("host.goLive();").Go(60000).Run("host.setSound(true);").Go(10000)
            .Run("server.change = function () { return 'never'; }; server.data = gmThree('g2', 7); host.load();").Go(100)
            .Run("page.hidden = true; page.fire('visibilitychange');" + (again ? "host.load();" : "")).Go(3000).Run("fed = []; page.hidden = false; page.fire('visibilitychange');").Go(100)
            .Run("server.change = function () { return null; };" + (again ? "var ask = window.fetch; window.fetch = function (url) { if (/manifest$/.test(url)) server.data = gmThree('g3', 8); return ask.apply(null, arguments); };" : "")).Go(5000);

        Assert.Equal(again ? 24 : 21, host.Number("last().stepCount"));
        Assert.Equal([], host.Get<string[]>("fed.filter(function (f) { return f[0] !== '0'; })"));
        host.Run((again ? "window.fetch = ask; " : "") + "fed = []; server.data = gmThree('g4', 9); host.load();").Go(5000);
        Assert.NotEmpty(host.Get<string[]>("fed.filter(function (f) { return f[0] !== '0'; })"));
    }

    [Fact]
    public void Stop_and_play_before_the_next_frame_are_both_heard()
    {
        var host = Host().Open().Run("host.setSound(true);").Go().Run("fed = []; told = []; host.pause(); host.play();");

        Assert.Equal("Paused,Playing", host.Text("fed.map(function (f) { return f.split(' ')[1]; }).join()"));
        Assert.True(host.Is("sound.isReplay"));
        Assert.Equal("start", host.Text("told[told.length - 1]")); // the stop before it must not end it
    }

    [Fact]
    public void The_steps_of_replaced_data_are_not_heard_as_those_of_the_new_one()
    {
        var host = Host().Open().Run("host.setSound(true);").Go().Run("gmWithoutFrames();");
        Assert.Equal(0, host.Number("fed.length"));
        host.Run("server.data = gmThree('g2', 2); host.load();").Go(300).Run("host.setSpeed(2);");

        Assert.True(host.Number("fed.length") > 12);
        Assert.True(host.Is("fed.slice(0, 12).every(function (f) { return f.indexOf('0 ') === 0; })"), host.Text("fed.join()"));
        Assert.Equal(0, host.Number("world.warnings.length"));
    }

    [Fact]
    public void What_waits_when_the_view_is_hidden_is_told_after_the_sound_is_silent()
    {
        var host = Host().Open().Run("host.setSound(true);").Go().Run("gmWithoutFrames(); timelineCalls.begin(); told = []; page.hidden = true; page.fire('visibilitychange');");

        Assert.Equal("setVisible", host.Text("told[0]"));
        Assert.True(host.Number("count('feed')") >= 12);
        Assert.True(host.Is("fed.some(function (f) { return f.indexOf('0 ') !== 0; })"));
        Assert.True(host.Is("sound.isHidden"));
        host.Run("page.hidden = false; page.fire('visibilitychange');");
        Assert.False(host.Is("sound.isHidden"));
    }

    [Fact]
    public void A_map_that_begins_out_of_sight_makes_no_sound()
    {
        var host = Host().Run("page.hidden = true; stored.set('graymoon.activity.v1.sound', '1'); gmMount(); page.fire('keydown', { key: 'a', target: page.body });");
        Assert.True(host.Is("sound.isHidden"));
        Assert.Equal(0, host.Number("contexts.length"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("host.pause(); ")] // which asks for another tick after this one
    public void A_view_that_ends_inside_a_tick_leaves_no_engine(string before)
    {
        var host = Host().Open().Run($"host.setSound(true); host.replay(); told = []; shown.push = function () {{ {before}host.dispose(); }};");
        for (var i = 0; i < 40 && host.Number("count('dispose')") == 0; i++)
            host.Go(100);
        host.Run("fed = []; told = [];").Go(300).Run("gmRun(1);");

        Assert.Equal(0, host.Number("told.length"));
        Assert.True(host.Is("contexts.every(function (c) { return c.state === 'closed'; })"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void An_empty_map_is_silent_and_nothing_fails()
    {
        var host = Host().Open().Run("host.setSound(true);").Go().Run("server.data = gmData('g2', []); host.load();").Go(1000).Run("host.play(); host.zoom(1); host.pause();").Go(500);

        Assert.Equal("Empty", host.Text("last().phase"), ignoreCase: true);
        Assert.False(host.Is("sound.isReplay"));
        Assert.Equal("", host.Text("world.warnings.join()"));
    }

    [Fact]
    public void Why_it_is_silent_is_reported()
    {
        var host = Host().Open().Run("isRefused = true; host.setSound(true);").Go();
        Assert.Equal("The browser has not started the sound yet.", host.Text("last().soundProblem"));
        host.Run("isRefused = false; key('x');").Go();
        Assert.Equal("", host.Text("last().soundProblem"));

        // Kept from another day: the first press makes the engine, and nothing plays that would report it.
        host = Host().Run("isRefused = true; stored.set('graymoon.activity.v1.sound', '1');").Open().Run("host.pause();").Go(3000).Run("root.fire('pointerup', { target: parts.stage });").Go(50);
        Assert.Equal("The browser has not started the sound yet.", host.Text("last().soundProblem"));
    }

    // The theme.

    [Fact]
    public void Who_never_chose_a_theme_hears_blade_and_a_choice_is_kept_for_every_context()
    {
        var host = Host().Open().Run("told = [];");
        Assert.Equal("Blade", host.Text("last().soundTheme"));
        Assert.True(host.Is("sound.tuning.mode === 'Blade' && sound.tuning.padFrom === Sound.PRESETS.Blade.padFrom"));

        host.Run("host.setSoundTheme('Deep');").Go();
        Assert.Equal("Deep", host.Text("last().soundTheme"));
        Assert.Equal("Deep", host.Text("stored.get('graymoon.activity.v1.soundTheme')"));
        Assert.Equal(6000, host.Number("sound.tuning.reverbDecay"));

        host.Run("host.dispose(); gmMount(2);").Go();
        Assert.Equal("Deep", host.Text("last().soundTheme"));
        Assert.Equal(6000, host.Number("sound.tuning.reverbDecay"));

        // One that a later version took away.
        host.Run("host.dispose(); stored.set('graymoon.activity.v1.soundTheme', 'Base'); gmMount(1);").Go();
        Assert.Equal("Blade", host.Text("last().soundTheme"));
        Assert.Equal("", host.Text("world.warnings.join()"));
    }

    [Theory]
    [InlineData("Glass")]
    [InlineData("Blade")] // the one there is
    public void Choosing_a_theme_switches_the_sound_on(string theme)
    {
        var host = Host().Open().Run($"told = []; host.setSoundTheme('{theme}');").Go();

        Assert.True(host.Is("last().isSoundOn && sound.isOn && !!sound.graph"));
        Assert.Equal(theme, host.Text("last().soundTheme"));
        Assert.Equal("1", host.Text("stored.get('graymoon.activity.v1.sound')"));
        Assert.Equal(1, host.Number("contexts.length"));
    }

    /// <summary>The engine is exchanged (<c>tune</c>, which fades the old one out), and the story goes on where it is.</summary>
    [Fact]
    public void Another_theme_is_heard_at_once_in_a_replay_and_the_same_one_changes_nothing()
    {
        var host = Host().Open().Run("host.setSound(true); host.replay();").Go(1500).Run("var before = sound.playback.clock; told = []; host.setSoundTheme('Glass');").Go(50);
        Assert.Equal(1, host.Number("count('tune')"));
        Assert.Equal(0, host.Number("count('setOn')"));
        Assert.Equal("true true true -17", host.Text("[sound.isReplay, P.status(sound.playback).isPlaying, sound.playback.clock > before, sound.graph.tuning.bellQuiet].join(' ')"));

        host.Run("var graph = sound.graph; told = []; host.setSoundTheme('Glass');").Go(50);
        Assert.Equal(0, host.Number("count('tune') + count('setOn')"));
        Assert.True(host.Is("sound.graph === graph && sound.isReplay"));
    }

    /// <summary>The engine of the theme before fades and is closed, whatever it is doing. One stays.</summary>
    [Theory]
    [InlineData("host.replay();", 2000, "host.setSoundTheme('Glass');", "closed running")] // in the middle of the pads of Blade
    [InlineData("host.replay();", 2000, "host.setSoundTheme('Glass'); host.setSoundTheme('Deep'); host.setSoundTheme('Sparse');", "closed closed closed running")]
    [InlineData("host.pause();", 200, "host.setSoundTheme('Glass');", "closed suspended")] // asleep
    [InlineData("host.replay();", 1000, "page.hidden = true; page.fire('visibilitychange'); host.setSoundTheme('Glass');", "closed")]
    public void After_a_change_of_the_theme_one_engine_is_left(string before, int milliseconds, string act, string expected)
    {
        var host = Host().Open().Run("host.setSound(true);").Go(100).Run(before).Go(milliseconds);
        if (before.Contains("replay", StringComparison.Ordinal)) Assert.True(host.Is("sound.graph.voices.length > 0")); else host.Run("gmRun(9);");
        host.Run(act).Go(100).Run("gmRun(1);").Go(100).Run("gmRun(1);");

        Assert.Equal(expected, host.Text("contexts.map(function (c) { return c.state; }).join(' ')"));
        Assert.True(host.Is("contexts.every(function (c) { return c.state !== 'closed' || c.live.length === 0; }) && last().isSoundOn"));
    }

    [Fact]
    public void Who_had_the_sound_on_and_chose_no_theme_has_blade_and_keeps_it_on()
    {
        var host = Host().Run("stored.set('graymoon.activity.v1.sound', '1');").Open().Run("root.fire('pointerup', { target: parts.stage });").Go();

        Assert.True(host.Is("last().isSoundOn && last().soundTheme === 'Blade' && sound.graph.tuning.mode === 'Blade'"));
        Assert.Equal("1", host.Text("stored.get('graymoon.activity.v1.sound')"));
        Assert.Equal(1, host.Number("contexts.length"));
    }

    /// <summary>The person pressed something for it, so an engine that could not be made out of sight is made when the view is back.</summary>
    [Fact]
    public void A_theme_that_was_changed_out_of_sight_is_heard_when_the_view_is_back()
    {
        var host = Host().Open().Run("host.setSound(true); host.replay();").Go(1000).Run("page.hidden = true; page.fire('visibilitychange'); host.setSoundTheme('Glass');").Go(100).Run("gmRun(9);");
        Assert.Equal("closed", host.Text("contexts.map(function (c) { return c.state; }).join(' ')"));

        host.Run("page.hidden = false; page.fire('visibilitychange');").Go(500);
        Assert.Equal("closed running", host.Text("contexts.map(function (c) { return c.state; }).join(' ')"));
        Assert.True(host.Is("sound.isReplay && gmLevel(sound.graph.bedGate.gain) === 1 && gmLevel(sound.graph.gate.gain) === 1 && sound.graph.tuning.bellQuiet === -17"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("root.fire('pointerup', { target: parts.stage }); host.setSound(false);")]
    public void Coming_back_makes_no_engine_without_a_press_or_while_it_is_off(string before)
    {
        var host = Host().Run("stored.set('graymoon.activity.v1.sound', '1');").Open().Run(before).Go(100).Run("gmRun(1); contexts = []; page.hidden = true; page.fire('visibilitychange');").Go(500).Run("page.hidden = false; page.fire('visibilitychange');").Go(500);
        Assert.Equal(0, host.Number("contexts.length"));
    }

    [Fact]
    public void The_menu_has_the_themes_of_the_script_and_the_sound_is_in_the_page_before_the_map()
    {
        Assert.Equal(Host().Get<string[]>("Object.keys(Sound.PRESETS)"), BranchActivitySound.Themes);
        Assert.Matches("activity-sound\\.js[\\s\\S]*activity-host\\.js", File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "App.razor")));
    }
}
