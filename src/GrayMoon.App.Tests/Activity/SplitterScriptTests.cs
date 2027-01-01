using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;
using Jint;

namespace GrayMoon.App.Tests.Activity;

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
        var shared = gmSplitter('other-splitter', {}), own = gmSplitter('activity-splitter', { minWidthPercent: '10', widthOf: 'activity' }), review = gmSplitter('review-splitter', { minWidthPercent: '10', widthOf: 'activity' });
        var document = { body: { style: {} }, addEventListener: function (t, h) { (onPage[t] = onPage[t] || []).push(h); }, removeEventListener: function (t, h) { onPage[t] = (onPage[t] || []).filter(function (x) { return x !== h; }); }, querySelectorAll: function (s) { return s === '.graymoon-splitter' ? [shared, own, review] : []; } };
        var atWindow = {};
        window.addEventListener = function (t, h) { (atWindow[t] = atWindow[t] || []).push(h); };
        window.removeEventListener = function (t, h) { atWindow[t] = (atWindow[t] || []).filter(function (x) { return x !== h; }); };
        function gmPage(type, event) { [onPage, atWindow].forEach(function (at) { (at[type] || []).slice().forEach(function (h) { h(event); }); }); }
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
    [InlineData("shared", 100, "20%")] // what a splitter gets that says nothing
    [InlineData("own", 100, "10%")]
    [InlineData("own", 300, "15%")]
    [InlineData("own", 1900, "70%")]
    public void The_left_side_follows_the_hand_down_to_its_own_least_width(string splitter, int x, string width) =>
        Assert.Equal(width, Run().Evaluate($"gmDrag({splitter}, {x})").AsString());

    [Fact]
    public void A_width_is_kept_for_each_splitter_and_comes_back_as_it_was()
    {
        const string Kept = "stored['graymoon-splitter-width-activity-workspace-7']";
        Assert.Equal("15 undefined", Run().Evaluate($"(gmDrag(own, 300), {Kept} + ' ' + stored['graymoon-splitter-width-other-splitter-workspace-7'])").AsString());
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

    // ---- The Commit control of Changes

    /// <summary>A letter is 10 pixels wide and the composer 320, 304 without the padding of the box: 30 letters are one line.</summary>
    private const string Composer = """
        var observers = [], composer = { clientWidth: 320, isLong: false, toggleAttribute: function (n, on) { if (n === 'data-message-long') composer.isLong = on; } };
        function ResizeObserver(f) { var own = this; own.on = false; own.observe = function () { own.on = true; }; own.disconnect = function () { own.on = false; }; own.tell = f; observers.push(own); }
        window.getComputedStyle = function () { return { font: '13px Arial', paddingLeft: '8px', paddingRight: '8px' }; };
        document.createElement = function () { return { getContext: function () { return { measureText: function (t) { return { width: 10 * t.length }; } }; } }; };
        function gmBox(text) { var on = {}; return { value: text, dataset: {}, isConnected: true, style: { removeProperty: function () {} }, closest: function () { return composer; }, addEventListener: function (t, h) { on[t] = h; }, type: function (t) { this.value = t; on.input(); } }; }
        var box = gmBox(TEXT), splitters = document.querySelectorAll;
        document.querySelectorAll = function (s) { return s === '.git-changes-workspace-commit__message' ? [box] : splitters(s); };
        """;

    [Theory]
    [InlineData("", false)]
    [InlineData("Fix it", false)]
    [InlineData("123456789012345678901234567890", false)] // more than the place beside the buttons, and still one line
    [InlineData("1234567890123456789012345678901", true)]
    [InlineData("Fix\\nit", true)]
    public void The_commit_buttons_go_below_a_message_only_when_it_needs_more_than_one_line(string text, bool isLong)
    {
        Assert.Equal(isLong, Run(Composer.Replace("TEXT", $"'{text}'")).Evaluate("composer.isLong").AsBoolean()); // a text that is there
        Assert.Equal(isLong, Run(Composer.Replace("TEXT", "''")).Evaluate($"box.type('{text}'), composer.isLong").AsBoolean()); // one that is typed
    }

    [Fact]
    public void The_commit_buttons_follow_the_width_until_the_box_is_gone()
    {
        var engine = Run(Composer.Replace("TEXT", "'12345678901234567890123456789012345'"));
        Assert.True(engine.Evaluate("composer.isLong").AsBoolean());
        Assert.False(engine.Evaluate("composer.clientWidth = 500, observers[0].tell(), composer.isLong").AsBoolean());
        Assert.False(engine.Evaluate("composer.clientWidth = 0, observers[0].tell(), composer.isLong").AsBoolean()); // hidden: nothing to measure
        Assert.False(engine.Evaluate("box.isConnected = false, observers[0].tell(), observers[0].on").AsBoolean());
    }

    // ---- One width for the map, the review and Changes

    private static readonly string[] Views = ["BranchActivity/BranchActivityView.razor", "GitChanges/HistoricalChangesView.razor", "Pages/WorkspaceGitChanges.razor"];

    /// <summary>The splitters as the three views write them, in <c>views</c>, on a window of 2000 pixels where no side is ever narrower than 320.</summary>
    private static Engine RunViews()
    {
        var elements = Views.Select(view => Regex.Match(FileTreeLookTests.Read(["Components", .. view.Split('/')]), "<div class=\"graymoon-splitter [^>]*?id=\"(?<id>[^\"]+)\" data-workspace-id=\"@(Moment\\.)?WorkspaceId\"(?<data>[^>]*)>")).ToList();
        Assert.All(elements, e => Assert.True(e.Success));
        var made = elements.Select(e => $"gmSide('{e.Groups["id"].Value}', {{ {string.Join(", ", Regex.Matches(e.Groups["data"].Value, "data-([a-z-]+)=\"([^\"]*)\"").Select(d => $"{Regex.Replace(d.Groups[1].Value, "-([a-z])", m => m.Groups[1].Value.ToUpperInvariant())}: '{d.Groups[2].Value}'"))} }})");
        return Run($$"""
            var gmMutated;
            MutationObserver = function (changed) { gmMutated = changed; this.observe = function () {}; };
            function gmSide(id, data) {
                var splitter = gmSplitter(id, data), left = splitter.left;
                left.getBoundingClientRect = function () { return { width: Math.max(320, 20 * parseFloat(left.style.width || '17.6')) }; };
                return splitter;
            }
            function gmViews() { return [{{string.Join(", ", made)}}]; }
            var views = gmViews(), inPage = views;
            document.querySelectorAll = function (s) { return s === '.graymoon-splitter' ? inPage : []; };
            function gmWidths(list) { return list.map(function (v) { return v.left.style.width; }).join(' '); }
            """);
    }

    public static TheoryData<int, int, string> DragsOfEachView()
    {
        var data = new TheoryData<int, int, string>();
        for (var view = 0; view < Views.Length; view++)
        {
            data.Add(view, 600, "30%");
            data.Add(view, 5, "16%"); // the 320 pixels that are shown, and not the 10 percent that the hand asked for
            data.Add(view, 1900, "70%");
        }

        return data;
    }

    /// <summary>The map stays in the page while Changes or the review is shown, and those two are new each time. All of them have the width of the last drag, whichever view it was in.</summary>
    [Theory]
    [MemberData(nameof(DragsOfEachView))]
    public void The_map_the_review_and_Changes_have_one_width_whichever_is_dragged(int dragged, int x, string width)
    {
        var engine = RunViews();
        engine.Execute($"gmDrag(views[{dragged}], {x});");
        Assert.Equal($"{width} {width} {width}", engine.Evaluate("gmWidths(views)").AsString());

        // One that comes later, or after a reload.
        Assert.Equal($"{width} {width} {width}", engine.Evaluate("(inPage = gmViews(), gmMutated(), gmWidths(inPage))").AsString());
        Assert.Equal(1, engine.Evaluate("Object.keys(stored).length").AsNumber());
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

    // ---- Escape

    /// <summary>A page with what lies over it, and a key as the browser gives it after everything under the document had its turn.</summary>
    private static Engine Review() => Run("""
        var over = [], asked = [], triggered = [], used = 0, phases = {};
        window.getComputedStyle = function (e) { return { visibility: e.visibility || 'visible' }; };
        var all = document.querySelectorAll, add = document.addEventListener;
        document.querySelectorAll = function (s) { return s === '.graymoon-splitter' ? all(s) : over.filter(function (o) { return s.split(',').some(function (p) { return p.trim() === o.is; }); }); };
        document.addEventListener = function (t, h, c) { phases[t] = c === true; add(t, h); };
        function gmOver(is, shown) { return { is: is, getClientRects: function () { return shown === false ? [] : [1]; }, querySelector: function () { return null; } }; }
        // The editors as Monaco lists them: both sides of a diff, and one that has no page yet.
        function gmEditor(box) { return { getDomNode: function () { return box === null ? null : { contains: function (o) { return o === box; } }; }, trigger: function (from, command, value) { triggered.push(from + ' ' + command + ' ' + value + (box === over[0] ? '' : ' in the wrong one')); } }; }
        function gmKey(change) { gmPage('keydown', Object.assign({ key: 'Escape', target: { closest: function () { return null; } }, preventDefault: function () { used++; } }, change)); return asked.length; }
        """);

    private static Engine Bound()
    {
        var engine = Review();
        engine.Execute("graymoonGitChangesBindReviewEscape({ invokeMethodAsync: function (name) { asked.push(name); } });");
        return engine;
    }

    /// <summary>Heard after the page, not before it: an open widget of the editor, a find box or a menu had the key first.</summary>
    [Fact]
    public void Escape_goes_back_from_a_review_wherever_the_focus_is()
    {
        var engine = Bound();
        Assert.Equal("1 BackFromEscapeAsync 1", engine.Evaluate("gmKey() + ' ' + asked[0] + ' ' + used").AsString());
    }

    /// <summary>The map ends a drag with the key and marks it. It is heard at the document, and can be there after the page bound the key.</summary>
    [Fact]
    public void A_drag_in_the_map_has_the_key_first_also_when_the_map_came_later()
    {
        var engine = Bound();
        engine.Execute("var isDragged = true; document.addEventListener('keydown', function (e) { if (isDragged) e.defaultPrevented = true; isDragged = false; });");
        Assert.Equal("0 1", engine.Evaluate("gmKey() + ' ' + gmKey()").AsString());
    }

    /// <summary>The log of a job covers the list only, and the file beside it can be left meanwhile.</summary>
    [Fact]
    public void The_log_strip_of_a_job_does_not_keep_the_key()
    {
        var script = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "git-changes-splitter.js"));
        var strip = FileTreeLookTests.Read(["Components", "Shared", "JobLogStrip.razor"]);
        Assert.DoesNotContain("job-log-strip", script);
        Assert.DoesNotMatch("aria-modal|role=\"(menu|dialog)\"|class=\"[^\"]*\\bloading-overlay ", strip);
    }

    /// <summary>The keyboard of the editor is a text field that marks every Escape as used. What one of its commands or widgets really used is stopped and never comes here.</summary>
    [Fact]
    public void Escape_goes_back_from_the_text_of_the_editor()
    {
        var engine = Bound();
        Assert.Equal(1, engine.Evaluate($"gmKey({InEditor})").AsNumber());
        engine.Execute("over = [gmOver('.monaco-editor .find-widget.visible')]; window.monaco = { editor: { getEditors: function () { return [gmEditor(over[0])]; } } };");
        Assert.Equal("1 graymoon closeFindWidget null", engine.Evaluate($"gmKey({InEditor}) + ' ' + triggered.join()").AsString());
        Assert.Equal(2, engine.Evaluate($"over = [], gmKey({InEditor})").AsNumber());
    }

    private const string InEditor = "{ defaultPrevented: true, target: { tagName: 'TEXTAREA', closest: function (s) { return s === '.git-diff-viewer' || s === '.git-diff-viewer textarea' ? {} : null; } } }";

    /// <summary>The accessible view of the differences (F7) lies in the viewer too. It closes with the key and marks it, but does not stop it.</summary>
    [Fact]
    public void Another_part_of_the_viewer_that_used_the_key_keeps_it() =>
        Assert.Equal("0 0", Bound().Evaluate("gmKey({ defaultPrevented: true, target: { tagName: 'DIV', closest: function (s) { return s === '.git-diff-viewer' ? {} : null; } } }) + ' ' + used").AsString());

    /// <summary>With a text in it the search box clears it, and with none the key goes back.</summary>
    [Theory]
    [InlineData("cs", 0)]
    [InlineData("", 1)]
    public void Escape_in_the_search_box_clears_the_text_first(string text, int back)
    {
        var engine = Bound();
        engine.SetValue("text", text);
        Assert.Equal(back, engine.Evaluate("gmKey({ target: { closest: function (s) { return s === '.filter-search-input' ? { value: text } : null; } } })").AsNumber());
    }

    [Theory]
    [InlineData("key: 'Enter'")]
    [InlineData("repeat: true")]
    [InlineData("defaultPrevented: true")]
    [InlineData("isComposing: true")]
    [InlineData("keyCode: 229")]
    [InlineData("ctrlKey: true")]
    [InlineData("altKey: true")]
    [InlineData("shiftKey: true")]
    [InlineData("metaKey: true")]
    [InlineData("target: { closest: function (s) { return s === 'select' ? {} : null; } }")]
    public void Another_use_of_the_key_does_not_go_back(string change) =>
        Assert.Equal("0 0", Bound().Evaluate($"gmKey({{ {change} }}) + ' ' + used").AsString());

    [Theory]
    [InlineData(".modal.show")]
    [InlineData("[aria-modal=\"true\"]")]
    [InlineData("dialog[open]")]
    [InlineData(".loading-overlay.show")]
    [InlineData(".dropdown-menu.show")]
    [InlineData("[role=\"menu\"]")]
    [InlineData(".markdown-find-widget:not([hidden])")]
    public void What_lies_over_the_page_has_the_key_first(string selector)
    {
        var engine = Bound();
        engine.SetValue("selector", selector);
        Assert.Equal("0 0", engine.Evaluate("over = [gmOver(selector)], gmKey() + ' ' + used").AsString());
        // One that is closed can stay in the page.
        Assert.Equal(1, engine.Evaluate("over = [gmOver(selector, false)], gmKey()").AsNumber());
        Assert.Equal(2, engine.Evaluate("over = [gmOver(selector)], over[0].visibility = 'hidden', gmKey()").AsNumber());
    }

    /// <summary>The focus can be in the other side of the diff or in the tree, where the editor does not hear the key.</summary>
    [Fact]
    public void An_open_find_box_of_the_editor_closes_first_and_only_it()
    {
        var engine = Bound();
        engine.Execute("over = [gmOver('.monaco-editor .find-widget.visible')]; window.monaco = { editor: { getEditors: function () { return [gmEditor(null), gmEditor({}), gmEditor(over[0])]; } } };");
        Assert.Equal("0 graymoon closeFindWidget null 1", engine.Evaluate("gmKey() + ' ' + triggered.join() + ' ' + used").AsString());
        Assert.Equal(1, engine.Evaluate("over = [], gmKey()").AsNumber());
    }

    /// <summary>A box that no editor owns cannot be closed. The key is not lost in it.</summary>
    [Theory]
    [InlineData("{ editor: { getEditors: function () { return [gmEditor({})]; } } }")]
    [InlineData("undefined")]
    public void Escape_is_never_without_effect(string monaco)
    {
        var engine = Bound();
        engine.Execute($"over = [gmOver('.monaco-editor .find-widget.visible')]; window.monaco = {monaco};");
        Assert.Equal("1  1", engine.Evaluate("gmKey() + ' ' + triggered.join() + ' ' + used").AsString());
    }

    /// <summary>The command and the list of editors are Monaco's own. Another version can have others.</summary>
    [Fact]
    public void The_bundled_editor_has_the_command_that_closes_its_find_box()
    {
        var monaco = File.ReadAllText(Path.Combine(Changes.ChangesPageFixture.AppSource(), "wwwroot", "monaco", "vs", "editor", "editor.main.js"));
        Assert.Contains("CloseFindWidgetCommand:\"closeFindWidget\"", monaco);
        // A key that a command used is stopped: that is how the page knows that the editor had no use for one that arrives.
        Assert.Matches(@"_dispatch\((\w+),\1\.target\)&&\(\1\.preventDefault\(\),\1\.stopPropagation\(\)\)", monaco);
        Assert.Matches(@"registerEditorCommand\)\(new \w+\(\{id:\w+\.FIND_IDS\.CloseFindWidgetCommand,", monaco);
        Assert.Matches(@"return\{create:\w+,getEditors:\w+,", monaco);
    }

    /// <summary>The list and the review use one listener: the second takes the place of the first, and nothing stays behind.</summary>
    [Fact]
    public void There_is_one_listener_at_a_time_and_none_after_the_page()
    {
        var engine = Bound();
        const string Listeners = "((onPage.keydown || []).length + (atWindow.keydown || []).length)";
        Assert.Equal(1, engine.Evaluate("graymoonGitChangesBindReviewEscape({ invokeMethodAsync: function (name) { asked.push(name); } }), " + Listeners).AsNumber());
        Assert.Equal("1 true", engine.Evaluate("graymoonGitChangesBindDiffReviewEscape({ invokeMethodAsync: function () {} }), " + Listeners + " + ' ' + phases.keydown").AsString());
        Assert.Equal(0, engine.Evaluate("graymoonGitChangesUnbindDiffReviewEscape(), " + Listeners).AsNumber());
        Assert.Equal(0, engine.Evaluate("gmKey()").AsNumber());
    }

    [Fact]
    public void The_view_says_a_least_width_that_the_script_reads() =>
        Assert.Matches("data-min-width-percent=\"1\\d\"", File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity", "BranchActivityView.razor")));
}
