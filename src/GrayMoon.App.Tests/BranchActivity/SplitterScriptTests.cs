using GrayMoon.App.Tests.Conventions;
using Jint;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary><c>git-changes-splitter.js</c> on a stand-in for its elements: a splitter can say how narrow its left side may get.</summary>
public sealed class SplitterScriptTests
{
    private const string Page = """
        var window = globalThis, stored = {}, onPage = {};
        var localStorage = { getItem: function (k) { return k in stored ? stored[k] : null; }, setItem: function (k, v) { stored[k] = v; } };
        function MutationObserver() { this.observe = function () {}; }
        function gmSplitter(id, data) {
            var left = { style: { setProperty: function (n, v) { this[n] = v; }, removeProperty: function (n) { delete this[n]; } }, getBoundingClientRect: function () { return { width: 20 * parseFloat(left.style.width) }; } };
            var handle = { addEventListener: function (t, h) { handle[t] = h; } };
            return { id: id, isConnected: true, offsetWidth: 2000, clientWidth: 2000, dataset: Object.assign({ workspaceId: '7' }, data), left: left, handle: handle, querySelector: function (s) { return s === '.graymoon-splitter__left' ? left : handle; }, getBoundingClientRect: function () { return { left: 0, width: 2000 }; } };
        }
        var shared = gmSplitter('git-changes-splitter', {}), own = gmSplitter('activity-splitter', { minWidthPercent: '10', widthOf: 'activity' }), review = gmSplitter('review-splitter', { minWidthPercent: '10', widthOf: 'activity' });
        var document = { body: { style: {} }, addEventListener: function (t, h) { (onPage[t] = onPage[t] || []).push(h); }, removeEventListener: function (t, h) { onPage[t] = (onPage[t] || []).filter(function (x) { return x !== h; }); }, querySelectorAll: function (s) { return s === '.graymoon-splitter' ? [shared, own, review] : []; } };
        function gmPage(type, event) { (onPage[type] || []).slice().forEach(function (h) { h(event); }); }
        function gmHeard() { return ['mousemove', 'mouseup'].reduce(function (n, t) { return n + (onPage[t] || []).length; }, 0); }
        function gmDrag(splitter, x) { splitter.handle.mousedown({ preventDefault: function () {} }); gmPage('mousemove', { clientX: x }); gmPage('mouseup'); return splitter.left.style.width; }
        """;

    private static Engine Run(string before = "")
    {
        var engine = new Engine();
        engine.Execute(Page + before);
        engine.Execute(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "git-changes-splitter.js")));
        return engine;
    }

    [Theory]
    [InlineData("shared", 100, "20%")] // as it always was
    [InlineData("own", 100, "10%")]
    [InlineData("own", 300, "15%")]
    [InlineData("own", 1900, "70%")]
    public void The_left_side_follows_the_hand_down_to_its_own_least_width(string splitter, int x, string width) =>
        Assert.Equal(width, Run().Evaluate($"gmDrag({splitter}, {x})").AsString());

    [Fact]
    public void A_width_is_kept_for_each_splitter_and_comes_back_as_it_was()
    {
        const string Kept = "stored['graymoon-splitter-width-activity-workspace-7']";
        Assert.Equal("15 undefined", Run().Evaluate($"(gmDrag(own, 300), {Kept} + ' ' + stored['graymoon-splitter-width-git-changes-splitter-workspace-7'])").AsString());
        Assert.Equal("15%", Run(Kept + " = '15';").Evaluate("own.left.style.width").AsString());
    }

    /// <summary>The style counts a percentage without the frame of the splitter. Counted with it, the side came back a little narrower each time.</summary>
    [Fact]
    public void With_a_frame_around_the_splitter_the_width_that_is_kept_is_the_one_that_is_shown()
    {
        var engine = Run("own.offsetWidth = 2002; own.getBoundingClientRect = function () { return { left: 0, width: 2002 }; };");
        Assert.True(engine.Evaluate("gmDrag(own, 600), Math.abs(parseFloat(own.left.style.width) - 30) < 0.1").AsBoolean());
        Assert.True(engine.Evaluate("Math.abs(stored['graymoon-splitter-width-activity-workspace-7'] - parseFloat(own.left.style.width)) < 1e-9 && review.left.style.width === own.left.style.width").AsBoolean());
    }

    /// <summary>The map stays in the page while a commit is reviewed, so a new width reaches both at once.</summary>
    [Fact]
    public void Two_splitters_with_one_width_have_it_both_ways_and_no_other_one_gets_it()
    {
        var engine = Run();
        Assert.Equal("15% 15% ", engine.Evaluate("(gmDrag(own, 300), own.left.style.width + ' ' + review.left.style.width + ' ' + (shared.left.style.width || ''))").AsString());
        Assert.Equal("40% 40%", engine.Evaluate("(gmDrag(review, 800), own.left.style.width + ' ' + review.left.style.width)").AsString());
        Assert.Equal("30% 40%", engine.Evaluate("(gmDrag(shared, 600), shared.left.style.width + ' ' + own.left.style.width)").AsString());
        // Of another Workspace: not the same width.
        Assert.Equal("40%", engine.Evaluate("(review.dataset.workspaceId = '8', gmDrag(review, 1000), own.left.style.width)").AsString());
    }

    /// <summary>Each visit to Changes or to the map brings a new splitter, and the page is the same for hours.</summary>
    [Fact]
    public void The_page_is_listened_to_only_during_a_drag()
    {
        var engine = Run();
        Assert.Equal(0, engine.Evaluate("gmHeard()").AsNumber());
        engine.Execute("own.handle.mousedown({ preventDefault: function () {} }); own.handle.mousedown({ preventDefault: function () {} });");
        Assert.Equal(2, engine.Evaluate("gmHeard()").AsNumber());
        Assert.Equal("0  15%", engine.Evaluate("(gmPage('mousemove', { clientX: 300 }), gmPage('mouseup'), gmHeard() + ' ' + document.body.style.userSelect + ' ' + own.left.style.width)").AsString());
        Assert.Equal("15% 20%", engine.Evaluate("(gmPage('mousemove', { clientX: 900 }), own.left.style.width + ' ' + gmDrag(shared, 100))").AsString());
    }

    [Fact]
    public void A_drag_ends_with_a_splitter_that_leaves_the_page()
    {
        var engine = Run();
        engine.Execute("own.handle.mousedown({ preventDefault: function () {} }); own.isConnected = false; gmPage('mousemove', { clientX: 300 });");
        Assert.Equal("0  undefined 0", engine.Evaluate("gmHeard() + ' ' + document.body.style.userSelect + ' ' + own.left.style.width + ' ' + Object.keys(stored).length").AsString());
    }

    [Fact]
    public void The_view_says_a_least_width_that_the_script_reads() =>
        Assert.Matches("data-min-width-percent=\"1\\d\"", File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity", "BranchActivityView.razor")));
}
