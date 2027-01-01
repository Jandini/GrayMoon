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

        public Browser(string html)
        {
            _engine.Execute(MiniDom);
            // A module's functions become globals; nothing else about the script is changed.
            _engine.Execute(ViewerScript.Replace("\nexport ", "\n", StringComparison.Ordinal));
            _engine.Execute("ensureMermaidLoaded = async () => gmMermaid;");
            _engine.SetValue("firstHtml", html);
            Run("init('viewer', gmPage, false)");
            Run("setHtml('viewer', firstHtml, null, 'docs/a.md', false)");
        }

        public JsValue Run(string script) => _engine.Evaluate(script).UnwrapIfPromise();

        public bool Update(string html, string key = "docs/a.md")
        {
            _engine.SetValue("nextHtml", html);
            _engine.SetValue("nextKey", key);
            return Run("updateHtml('viewer', nextHtml, nextKey)").AsBoolean();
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
            var update = updateHtml('viewer', '<p>one</p><pre class="mermaid">graph</pre>', 'docs/a.md');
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

    [Fact]
    public void The_large_view_of_a_diagram_stays_open_and_the_changes_preview_is_not_updated()
    {
        var start = ViewerScript.IndexOf("// ---- Update in place", StringComparison.Ordinal);
        var update = ViewerScript[start..ViewerScript.IndexOf("/** Scrolls the document shown to one of its headings", start, StringComparison.Ordinal)];
        Assert.DoesNotContain("closeMermaidLightbox", update);
        Assert.DoesNotContain("scrollIntoView", update);

        var changesPage = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceGitChanges.razor"))
            + File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Changes", "ChangesFileViewer.razor"));
        Assert.DoesNotContain("OnUpdateWanted", changesPage);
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
