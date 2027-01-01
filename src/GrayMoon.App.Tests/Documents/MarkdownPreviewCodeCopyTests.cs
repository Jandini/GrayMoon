using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Documents;

/// <summary>
/// Issue 565: every fenced code block of the Git Changes markdown preview has a copy icon in its corner, shown on
/// hover. The preview's DOM is built by <c>MarkdownDiffViewer.razor.js</c>, so these tests hold the script and the
/// stylesheet to the wiring the feature needs; they do not run the script in a browser.
/// </summary>
public sealed class MarkdownPreviewCodeCopyTests
{
    private static readonly string Script = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "Components", "GitChanges", "MarkdownDiffViewer.razor.js"));

    private static readonly string Css = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "wwwroot", "css", "git-changes.css"));

    private static string Function(string name)
    {
        var start = Script.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected function {name} in the preview script.");
        var end = Script.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
        var export = Script.IndexOf("\nexport ", start + 1, StringComparison.Ordinal);
        if (export >= 0 && (end < 0 || export < end))
            end = export;
        return end < 0 ? Script[start..] : Script[start..end];
    }

    [Fact]
    public void Every_new_document_gets_its_code_blocks_wrapped()
    {
        Assert.Contains("attachCodeCopy(entry.el);", Function("setHtml"));
    }

    [Fact]
    public void A_mermaid_fence_keeps_its_own_controls_and_only_its_source_fallback_is_wrapped()
    {
        Assert.Contains("'pre:not(.mermaid)'", Function("attachCodeCopy"));

        var render = Function("renderMermaidIn");
        var fallback = render.IndexOf("pre.className = 'mermaid-fallback';", StringComparison.Ordinal);
        Assert.True(fallback >= 0);
        Assert.Contains("wrapCodeBlock(pre);", render[fallback..]);

        var lightbox = Function("openMermaidLightbox");
        fallback = lightbox.IndexOf("pre.className = 'mermaid-fallback';", StringComparison.Ordinal);
        Assert.True(fallback >= 0);
        Assert.Contains("wrapCodeBlock(pre);", lightbox[fallback..]);
    }

    [Fact]
    public void The_button_sits_outside_the_pre_and_copies_only_that_block()
    {
        var wrap = Function("wrapCodeBlock");
        // The button is a child of the frame, not of the pre: it does not scroll with the code and is not copied.
        Assert.Contains("frame.appendChild(pre);", wrap);
        Assert.Contains("frame.appendChild(button);", wrap);
        Assert.Contains("copyCodeBlock(pre, button)", wrap);
        // Wrapping twice would nest frames and add a second icon.
        Assert.Contains("classList.contains('markdown-code-block')", wrap);

        var copy = Function("copyCodeBlock");
        Assert.Contains("navigator.clipboard.writeText(codeBlockText(pre))", copy);
        Assert.Contains("graymoonShowToast", copy);
    }

    [Fact]
    public void The_icon_is_hidden_until_the_pointer_is_over_its_block()
    {
        var rule = CssRule(".markdown-code-copy {");
        Assert.Contains("opacity: 0;", rule);
        Assert.Contains("pointer-events: none;", rule);
        Assert.Contains("position: absolute;", rule);
        Assert.Contains("top:", rule);
        Assert.Contains("right:", rule);

        var shown = CssRule(".markdown-code-block:hover .markdown-code-copy,");
        Assert.Contains("opacity: 1;", shown);
        Assert.Contains("position: relative;", CssRule(".markdown-code-block {"));
    }

    [Fact]
    public void Find_in_preview_does_not_search_the_copy_button()
    {
        var line = Script.Split('\n').Single(l => l.StartsWith("const FIND_SKIP_SELECTOR", StringComparison.Ordinal));
        Assert.Contains(".markdown-code-copy", line);
    }

    private static string CssRule(string selectorStart)
    {
        var start = Css.IndexOf(selectorStart, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected CSS rule '{selectorStart}'.");
        var end = Css.IndexOf('}', start);
        return Css[start..end];
    }
}
