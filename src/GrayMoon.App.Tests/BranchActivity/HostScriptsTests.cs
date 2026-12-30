namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>What the stand-in for the page in <see cref="HostScripts"/> does as a browser does it. A test of the host is only as good as this.</summary>
[Trait("Category", "BranchActivityScript")]
public sealed class HostScriptsTests
{
    /// <summary>Everything that listens to <c>press</c> on the stage and on the preview writes its name into <c>heard</c>.</summary>
    private const string Listeners = """
        var heard = [];
        function hears(target, name, how, stops) { var h = function (e) { heard.push(name); if (stops) e.stopPropagation(); }; target.addEventListener('press', h, how); return h; }
        """;

    [Fact]
    public void A_capture_listener_of_the_stage_sees_an_event_that_the_preview_stops()
    {
        var host = new HostScripts().Open().Run(Listeners + """
            hears(parts.minimap, 'preview', undefined, true); hears(parts.stage, 'stage');
            hears(parts.stage, 'stage first', { capture: true, passive: true }); hears(parts.minimap, 'preview first', true);
            parts.minimap.fire('press');
            """);

        Assert.Equal("stage first, preview first, preview", host.Text("heard.join(', ')"));
    }

    [Fact]
    public void What_a_capture_listener_stops_reaches_nothing_below()
    {
        var host = new HostScripts().Open().Run(Listeners + """
            hears(parts.stage, 'stage first', true, true); hears(parts.stage, 'stage first too', true); hears(parts.minimap, 'preview first', true); hears(parts.minimap, 'preview'); hears(parts.stage, 'stage');
            parts.minimap.fire('press');
            """);

        Assert.Equal("stage first, stage first too", host.Text("heard.join(', ')"));
    }

    [Fact]
    public void A_listener_is_removed_only_with_its_own_capture()
    {
        var host = new HostScripts().Open().Run(Listeners + "var before = world.listeners, h = hears(parts.stage, 'stage', { capture: true });");

        Assert.Equal("not there: press", host.Text("gmError(function () { parts.stage.removeEventListener('press', h, { passive: true }); })"));
        host.Run("parts.stage.removeEventListener('press', h, true); parts.stage.fire('press');");
        Assert.Equal([0, 0], host.Get<int[]>("[world.listeners - before, heard.length]"));
    }

    [Theory]
    [InlineData("minimap")]
    [InlineData("tools")]
    public void What_lies_in_the_stage_is_found_from_itself_and_from_a_button_in_it(string name)
    {
        var host = new HostScripts().Open().Run($$"""
            var mark = '[data-activity="{{name}}"]', part = root.querySelector(mark), button = Object.assign(gmElement('button'), { up: part });
            """);

        Assert.True(host.Is("part.closest(mark) === part && button.closest(mark) === part && part.up === parts.stage"));
        Assert.True(host.Is("button.closest('input, button') === button && part.closest('button') === null && parts.stage.closest(mark) === null"));
    }

    [Fact]
    public void An_element_can_have_the_focus_and_a_browser_can_refuse_to_say_how_it_looks()
    {
        var host = new HostScripts().Open().Run("var button = gmElement('button');");
        Assert.True(host.Is("page.activeElement === page.body"));
        Assert.False(host.Is("button.matches(':focus-visible')"));

        host.Run("button.looks = [':focus-visible']; page.activeElement = button;");
        Assert.Equal([true, false], host.Get<bool[]>("[page.activeElement.matches(':focus-visible'), button.matches(':hover')]"));
        Assert.Equal("no such selector", host.Text("(button.looks = null, gmError(function () { button.matches(':focus-visible'); }))"));
    }

    [Fact]
    public void A_pointer_says_which_button_is_down_and_where_it_is()
    {
        var host = new HostScripts().Open().Run("""
            var heard = [];
            function hear(e) { heard.push(e.type + ' ' + e.pointerId + ' ' + e.buttons + ' ' + e.clientX); }
            ['pointerdown', 'pointermove', 'pointerup'].forEach(function (type) { parts.stage.addEventListener(type, hear, true); });
            function did(act) { heard = []; act(); return heard.join(', '); }
            """);

        Assert.Equal("pointermove 1 0 11, pointerdown 1 1 12, pointermove 1 1 13, pointermove 2 0 14, pointerup 1 0 15, pointermove 1 0 16", host.Text("""
            did(function () { move({ x: 1, y: 0 }); press({ x: 2, y: 0 }); move({ x: 3, y: 0 }); move({ x: 4, y: 0 }, { pointerId: 2 }); release({ x: 5, y: 0 }); move({ x: 6, y: 0 }); })
            """));
        Assert.Equal("pointerdown 1 1 1, pointermove 1 1 2, pointerup 1 0 3, pointermove 1 0 4", host.Text("""
            did(function () { mini('pointerdown', { x: 2, y: 0 }); mini('pointermove', { x: 4, y: 0 }); mini('pointerup', { x: 6, y: 0 }); mini('pointermove', { x: 8, y: 0 }); })
            """));
        // The browser can lose the end of a press, and a test can say all of it by itself.
        Assert.Equal("pointerdown 1 1 12, pointermove 1 0 16, pointerdown 3 2 99", host.Text("""
            did(function () { press({ x: 2, y: 0 }); parts.stage.fire('pointercancel', point({ x: 2, y: 0 })); move({ x: 6, y: 0 }); mini('pointerdown', { x: 0, y: 0 }, 3, { buttons: 2, clientX: 99 }); })
            """));
    }
}
