using GrayMoon.App.Tests.Conventions;
using Jint;
using Jint.Native;

namespace GrayMoon.App.Tests.Documents;

/// <summary>
/// An open document that changed on disk is updated in place. These tests run <c>updateHtml</c> of
/// <c>MarkdownDiffViewer.razor.js</c> on a small stand-in for the browser's DOM (<c>TestAssets/mini-dom.js</c>),
/// where every element has a height and a place, so they can say which elements stay and what moves on screen.
/// </summary>
public sealed class MarkdownViewerUpdateTests
{
    private static readonly string ViewerScript = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "Components", "GitChanges", "MarkdownDiffViewer.razor.js"));

    private static readonly string MiniDom = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "..", "GrayMoon.App.Tests", "TestAssets", "mini-dom.js"));

    private sealed class Browser
    {
        private readonly Engine _engine = new();

        /// <param name="isIsolated">The first document is of a commit: its diagrams are drawn in the frame.</param>
        public Browser(string html, bool isIsolated = false)
        {
            _engine.Execute(MiniDom);
            // A module's functions become globals; nothing else about the script is changed.
            _engine.Execute(ViewerScript.Replace("\nexport ", "\n", StringComparison.Ordinal));
            _engine.Execute("ensureMermaidLoaded = async () => gmMermaid;");
            _engine.Execute("""
                var gmFrame = { drawn: 0, wait: null };
                openFrameFor = async () => ({
                    async draw(source) {
                        await gmFrame.wait;
                        if (source === 'broken') throw new Error('Parse error');
                        gmFrame.drawn++;
                        const image = document.createElement('img');
                        image.textContent = 'image of ' + source;
                        return { image };
                    },
                    close() {},
                });
                """);
            _engine.SetValue("firstHtml", html);
            Run("init('viewer', gmPage)");
            Run($"setHtml('viewer', firstHtml, null, 'docs/a.md', false, {(isIsolated ? "true" : "false")})");
        }

        /// <summary>How many diagrams were drawn in the page and in the frame.</summary>
        public string Drawn => Run("gmMermaid.drawn + ' ' + gmFrame.drawn").AsString();

        public JsValue Run(string script) => _engine.Evaluate(script).UnwrapIfPromise();

        public bool Update(string html, string key = "docs/a.md", bool isIsolated = false, bool isOtherVersion = false)
        {
            _engine.SetValue("nextHtml", html);
            _engine.SetValue("nextKey", key);
            _engine.SetValue("isIsolated", isIsolated);
            _engine.SetValue("isOtherVersion", isOtherVersion);
            return Run("updateHtml('viewer', nextHtml, nextKey, isIsolated, isOtherVersion)").AsBoolean();
        }

        public string Text => Run("gmText()").AsString();
    }

    private static string P(params string[] texts) => string.Concat(texts.Select(t => $"<p>{t}</p>\n"));

    [Fact]
    public void Unchanged_blocks_keep_their_elements_and_only_the_changed_one_is_replaced()
    {
        var browser = new Browser(P("one", "two", "three", "four"));
        browser.Run("var before = gmBlocks(); before.forEach((e) => { e.mark = 'kept'; });");

        Assert.True(browser.Update(P("one", "two changed", "three", "new", "four")));

        Assert.Equal("one|two changed|three|new|four", browser.Text);
        Assert.Equal("kept,,kept,,kept", browser.Run("gmBlocks().map((e) => e.mark ?? '').join(',')").AsString());
        Assert.Equal("false,true,false,true,false", browser.Run("gmBlocks().map((e) => e.classList.contains('markdown-update-fade')).join(',')").AsString());
        Assert.Equal(0, browser.Run("gmStagings()").AsNumber());
    }

    [Theory]
    [InlineData("a b c d", "a b c d")]
    [InlineData("a b c d", "a c d")]
    [InlineData("a b c d", "d c b a")]
    [InlineData("a a a b", "a b a a")]
    [InlineData("a b c d e f", "x b y d z f")]
    [InlineData("a b", "")]
    [InlineData("", "a b")]
    [InlineData("a b c", "x y z")]
    public void Any_two_versions_end_with_the_new_text_also_after_a_second_update(string first, string second)
    {
        string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var browser = new Browser(P(Words(first)));

        Assert.True(browser.Update(P(Words(second))));
        Assert.Equal(second.Length == 0 ? "Nothing to preview." : second.Replace(' ', '|'), browser.Text);

        Assert.True(browser.Update(P(Words(first))));
        Assert.Equal(first.Length == 0 ? "Nothing to preview." : first.Replace(' ', '|'), browser.Text);
    }

    [Fact]
    public void The_first_unchanged_block_on_screen_does_not_move()
    {
        var browser = new Browser(P([.. Enumerable.Range(0, 40).Select(i => $"p{i}")]));
        // Blocks are 20 high and the pane 100: p10 is cut by the top edge, 5 of it above.
        browser.Run("gmViewer.scrollTop = 205; var anchor = gmBlocks()[10]; var top = anchor.getBoundingClientRect().top;");

        var changed = Enumerable.Range(0, 40).Select(i => $"p{i}").ToList();
        changed.InsertRange(3, ["new", "new", "new"]);
        changed[1] = "p1 changed";
        changed.RemoveAt(20);
        Assert.True(browser.Update(P([.. changed])));

        Assert.Equal(265, browser.Run("gmViewer.scrollTop").AsNumber());
        Assert.True(browser.Run("anchor.isConnected && anchor.getBoundingClientRect().top === top").AsBoolean());
        // The browser's own correction is off while the blocks are swapped, and on again after.
        Assert.Equal("", browser.Run("gmFrames(); gmViewer.style.overflowAnchor").AsString());
    }

    [Fact]
    public void The_same_content_changes_nothing()
    {
        var browser = new Browser(P("one", "two"));
        browser.Run("var writes = gmWrites;");
        Assert.True(browser.Update(P("one", "two")));
        Assert.True(browser.Run("writes === gmWrites").AsBoolean());
    }

    [Fact]
    public void Another_document_or_a_closed_one_is_never_updated()
    {
        var browser = new Browser(P("one"));
        Assert.False(browser.Update(P("other"), "docs/b.md"));
        Assert.Equal("one", browser.Text);

        browser.Run("clear('viewer', false)");
        Assert.False(browser.Update(P("other")));
        Assert.Equal("", browser.Text);
    }

    [Fact]
    public void An_update_that_is_still_drawn_when_another_document_is_set_is_dropped()
    {
        var browser = new Browser(P("one"));
        browser.Run("""
            var release; gmMermaid.wait = new Promise((resolve) => { release = resolve; });
            var update = updateHtml('viewer', '<p>one</p><pre class="mermaid">graph</pre>', 'docs/a.md', false);
            0;
            """);
        browser.Run("setHtml('viewer', '<p>second</p>', null, 'docs/b.md', false)");
        browser.Run("release();");

        Assert.False(browser.Run("update").AsBoolean());
        Assert.Equal("second", browser.Text);
        Assert.Equal(0, browser.Run("gmStagings()").AsNumber());
    }

    [Fact]
    public void Selected_text_holds_up_an_update_of_its_block_and_the_page_is_asked_again_when_it_is_gone()
    {
        var browser = new Browser(P("one", "two", "three"));
        browser.Run("gmSelect(gmBlocks()[1]);");
        Assert.True(browser.Update(P("one", "two", "three changed")), "The selection is in another block.");
        Assert.False(browser.Update(P("one", "two changed", "three changed")));
        Assert.Equal("one|two|three changed", browser.Text);
        Assert.Equal("", browser.Run("gmPage.calls.join(',')").AsString());

        browser.Run("gmSelect(null);");
        Assert.Equal("ResumeUpdateAsync", browser.Run("gmPage.calls.join(',')").AsString());
        Assert.True(browser.Update(P("one", "two changed", "three changed")));
        Assert.Equal("one|two changed|three changed", browser.Text);
        browser.Run("gmSelect(gmBlocks()[0]); gmSelect(null);");
        Assert.Equal("ResumeUpdateAsync", browser.Run("gmPage.calls.join(',')").AsString());
    }

    [Fact]
    public void An_unchanged_diagram_is_not_drawn_again_and_a_broken_one_leaves_the_last_good_one()
    {
        const string good = "<pre class=\"mermaid\">good</pre>\n";
        var browser = new Browser(P("one") + good);
        browser.Run("var frame = gmBlocks()[1];");
        Assert.Equal(1, browser.Run("gmMermaid.drawn").AsNumber());

        Assert.True(browser.Update(P("one changed") + good));
        Assert.Equal(1, browser.Run("gmMermaid.drawn").AsNumber());
        Assert.True(browser.Run("gmBlocks()[1] === frame").AsBoolean());

        Assert.True(browser.Update(P("one changed") + "<pre class=\"mermaid\">broken</pre>\n"));
        Assert.True(browser.Run("gmBlocks().length === 2 && gmBlocks()[1] === frame").AsBoolean());

        Assert.True(browser.Update(P("one changed") + "<pre class=\"mermaid\">better</pre>\n"));
        Assert.True(browser.Run("gmBlocks().length === 2 && gmBlocks()[1] !== frame && gmBlocks()[1].classList.contains('mermaid-panzoom--ready')").AsBoolean());
    }

    private const string Diagram = "<pre class=\"mermaid\">graph</pre>\n";

    /// <summary>A diagram of a commit can come from anybody and load what it names. Who says nothing about a document gets the frame too.</summary>
    [Theory]
    [InlineData("true", "0 1")]
    [InlineData("undefined", "0 1")]
    [InlineData("false", "1 0")]
    public void Each_document_says_for_itself_where_its_diagrams_are_drawn(string isolateDiagrams, string drawn)
    {
        var browser = new Browser(P("one"));
        browser.Run($"setHtml('viewer', '<pre class=\"mermaid\">graph</pre>', null, 'docs/b.md', false, {isolateDiagrams})");
        Assert.Equal(drawn, browser.Drawn);
    }

    /// <summary>The same text in the folder and in a commit: what was drawn for the one is never taken over for the other.</summary>
    [Theory]
    [InlineData(true, "1 1", "graph")]
    [InlineData(false, "1 1", "image of graph")]
    public void The_same_diagram_of_the_other_kind_of_document_is_drawn_again(bool isFirstIsolated, string drawn, string text)
    {
        var browser = new Browser(P("one") + Diagram, isFirstIsolated);
        browser.Run("var paragraph = gmBlocks()[0];");

        Assert.True(browser.Update(P("one") + Diagram, isIsolated: !isFirstIsolated, isOtherVersion: true));
        Assert.Equal(drawn, browser.Drawn);
        Assert.Equal("one|" + text, browser.Text);
        Assert.True(browser.Run("gmBlocks()[0] === paragraph").AsBoolean());

        // And it is known from then on as what it is.
        Assert.True(browser.Update(P("two") + Diagram, isIsolated: !isFirstIsolated));
        Assert.Equal(drawn, browser.Drawn);
    }

    /// <summary>The diagrams are drawn one after the other, and another document can come between two of them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_document_that_is_still_drawn_goes_on_in_its_own_way_when_the_other_kind_comes(bool isFirstIsolated)
    {
        var browser = new Browser(P("one"));
        var (first, second) = isFirstIsolated ? ("gmFrame", "gmMermaid") : ("gmMermaid", "gmFrame");
        browser.Run($$"""
            var release; {{first}}.wait = new Promise((resolve) => { release = resolve; });
            var two = '<pre class="mermaid">a</pre><pre class="mermaid">b</pre>';
            var drawing = setHtml('viewer', two, null, 'docs/a.md', false, {{(isFirstIsolated ? "true" : "false")}}); 0;
            """);
        browser.Run($"setHtml('viewer', two, null, 'docs/a.md', false, {(isFirstIsolated ? "false" : "true")})");
        Assert.Equal(2, browser.Run(second + ".drawn").AsNumber());
        var shown = browser.Text;

        browser.Run("release(); drawing");
        Assert.Equal(2, browser.Run(first + ".drawn").AsNumber());
        Assert.Equal(2, browser.Run(second + ".drawn").AsNumber());
        Assert.Equal(shown, browser.Text);
    }

    /// <summary>A step to another commit is no newer text: it does not wait for a selection, it does not blink, and no diagram of the commit before stays.</summary>
    [Fact]
    public void Another_version_of_the_file_is_shown_at_once_and_as_it_is()
    {
        var browser = new Browser(P("one", "two") + Diagram, isIsolated: true);
        browser.Run("gmSelect(gmBlocks()[1]);");

        Assert.True(browser.Update(P("one", "changed") + "<pre class=\"mermaid\">broken</pre>\n", isIsolated: true, isOtherVersion: true));
        Assert.Equal("one|changed|Mermaid: Parse error|broken", browser.Text);
        Assert.Equal(0, browser.Run("gmViewer.querySelectorAll('.markdown-update-fade').length").AsNumber());
        Assert.Equal("", browser.Run("gmSelect(null), gmPage.calls.join(',')").AsString());
    }

    [Fact]
    public void The_large_view_of_a_diagram_stays_open_and_both_viewers_follow_a_text_that_had_to_wait()
    {
        var start = ViewerScript.IndexOf("// ---- Update in place", StringComparison.Ordinal);
        var update = ViewerScript[start..ViewerScript.IndexOf("/** Scrolls the document shown to one of its headings", start, StringComparison.Ordinal)];
        // Only another version of the file closes it.
        Assert.Equal(1, update.Split("closeMermaidLightbox").Length - 1);
        Assert.Contains("if (isOtherVersion) {\n            closeMermaidLightbox();", update.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("scrollIntoView", update);

        var viewer = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Changes", "ChangesViewer.razor"));
        Assert.Matches("(?s)<GitDiffViewer ((?!/>).)*OnUpdateWanted=\"ShowAsync\"", viewer);
        Assert.Matches("(?s)<MarkdownDiffViewer ((?!/>).)*OnUpdateWanted=\"ShowAsync\"", viewer);
    }

    [Fact]
    public void Updated_blocks_fade_unless_the_system_asks_for_reduced_motion()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "git-changes.css")).ReplaceLineEndings("\n");
        Assert.Contains(".markdown-update-fade {\n    animation: markdown-update-fade 1.5s ease-out;", css);
        Assert.Contains("@media (prefers-reduced-motion: reduce) {\n    .markdown-update-fade {\n        animation: none;", css);
        Assert.Contains("const UPDATE_FADE_MS = 1500;", ViewerScript);
    }
}
