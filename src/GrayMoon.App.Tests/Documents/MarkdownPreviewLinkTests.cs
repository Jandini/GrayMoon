using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Workspaces;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Documents;

/// <summary>
/// Issue 583: a link of the Git Changes markdown Preview to another markdown file of the repository shows that
/// file in the Preview, from the document and from a Mermaid click target. The path is resolved by
/// <see cref="MarkdownLinkResolver"/> and read by the Worker; the click is handled by
/// <c>MarkdownDiffViewer.razor.js</c>, which these tests hold to the wiring the feature needs without running it
/// in a browser.
/// </summary>
public sealed class MarkdownPreviewLinkTests
{
    private static readonly string Script = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "Components", "GitChanges", "MarkdownDiffViewer.razor.js"));

    private static readonly string ViewerMarkup = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "Components", "GitChanges", "MarkdownDiffViewer.razor"));

    private static readonly string PageMarkup = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceGitChanges.razor"));

    private static readonly string FileViewerMarkup = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "Components", "Changes", "ChangesFileViewer.razor"));

    private static string Function(string name)
    {
        var start = Script.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected function {name} in the preview script.");
        var end = Script.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
        foreach (var marker in new[] { "\nexport ", "\nasync function ", "\nconst " })
        {
            var other = Script.IndexOf(marker, start + 1, StringComparison.Ordinal);
            if (other >= 0 && (end < 0 || other < end))
                end = other;
        }

        return end < 0 ? Script[start..] : Script[start..end];
    }

    // ---- which file a link names ----

    [Theory]
    [InlineData("docs/guide.md", "other.md", "docs/other.md")]
    [InlineData("docs/guide.md", "./other.md", "docs/other.md")]
    [InlineData("docs/guide.md", "../README.md", "README.md")]
    [InlineData("docs/guide.md", "sub/deep/page.markdown", "docs/sub/deep/page.markdown")]
    [InlineData("README.md", "docs/rules.mdc", "docs/rules.mdc")]
    [InlineData("docs/a/b.md", "/docs/root.md", "docs/root.md")]
    [InlineData("docs/guide.md", "My%20Notes.md", "docs/My Notes.md")]
    [InlineData("docs/guide.md", "sub\\win.md", "docs/sub/win.md")]
    [InlineData("docs/guide.md", "other.MD?plain=1", "docs/other.MD")]
    public void A_relative_link_resolves_against_the_directory_of_the_file_shown(string current, string href, string expected)
    {
        var target = MarkdownLinkResolver.Resolve(current, href);

        Assert.Equal(MarkdownLinkKind.Markdown, target.Kind);
        Assert.Equal(expected, target.FilePath);
        Assert.Null(target.Fragment);
    }

    [Theory]
    [InlineData("other.md#setup", "docs/other.md", "setup")]
    [InlineData("other.md#1-setup--run", "docs/other.md", "1-setup--run")]
    [InlineData("other.md#caf%C3%A9", "docs/other.md", "caf\u00E9")]
    [InlineData("other.md#", "docs/other.md", null)]
    public void A_link_to_a_heading_of_another_file_keeps_the_heading(string href, string expectedPath, string? expectedFragment)
    {
        var target = MarkdownLinkResolver.Resolve("docs/guide.md", href);

        Assert.Equal(MarkdownLinkKind.Markdown, target.Kind);
        Assert.Equal(expectedPath, target.FilePath);
        Assert.Equal(expectedFragment, target.Fragment);
    }

    [Theory]
    [InlineData("../../outside.md")]
    [InlineData("../../../etc/notes.md")]
    [InlineData("/../outside.md")]
    [InlineData("a/../../../outside.md")]
    public void A_path_that_leaves_the_repository_is_not_a_file_of_it(string href)
    {
        var target = MarkdownLinkResolver.Resolve("docs/guide.md", href);

        Assert.Equal(MarkdownLinkKind.OutsideRepository, target.Kind);
        Assert.Null(target.FilePath);
    }

    [Theory]
    [InlineData("../src/Program.cs")]
    [InlineData("image.png")]
    [InlineData("notes.txt#top")]
    [InlineData("folder/")]
    public void A_link_that_is_not_markdown_is_told_apart(string href)
    {
        Assert.Equal(MarkdownLinkKind.NotMarkdown, MarkdownLinkResolver.Resolve("docs/guide.md", href).Kind);
    }

    [Theory]
    [InlineData("https://example.com/readme.md")]
    [InlineData("http://example.com/")]
    [InlineData("mailto:someone@example.com")]
    [InlineData("//example.com/readme.md")]
    [InlineData("C:\\notes\\readme.md")]
    [InlineData("")]
    [InlineData("   ")]
    public void A_link_with_a_scheme_or_a_host_is_never_a_repository_file(string href)
    {
        Assert.Equal(MarkdownLinkKind.External, MarkdownLinkResolver.Resolve("docs/guide.md", href).Kind);
    }

    [Fact]
    public void A_link_that_is_only_a_heading_stays_in_the_file_shown()
    {
        var target = MarkdownLinkResolver.Resolve("docs/guide.md", "#getting-started");

        Assert.Equal(MarkdownLinkKind.Heading, target.Kind);
        Assert.Null(target.FilePath);
        Assert.Equal("getting-started", target.Fragment);
    }

    [Theory]
    [InlineData("a.md", true)]
    [InlineData("a.MARKDOWN", true)]
    [InlineData("rules/x.mdc", true)]
    [InlineData("a.mkd", true)]
    [InlineData("a.txt", false)]
    [InlineData("md", false)]
    public void The_extensions_Changes_treats_as_markdown_are_the_ones_a_link_opens(string path, bool expected)
    {
        Assert.Equal(expected, MarkdownLinkResolver.IsMarkdownPath(path));
    }

    // ---- headings a link can name ----

    [Theory]
    [InlineData("## Getting Started", "getting-started")]
    [InlineData("## 1. Setup & Run", "1-setup--run")]
    [InlineData("# API_Reference (v2)", "api_reference-v2")]
    public void Heading_ids_are_the_ones_GitHub_makes(string heading, string expectedId)
    {
        var result = new MarkdownProseDiffService().Render(null, heading + "\n\ntext", MarkdownProsePreviewMode.After);

        Assert.True(result.Success);
        Assert.Contains($"id=\"{expectedId}\"", result.Html);
    }

    [Fact]
    public void A_relative_link_and_a_heading_link_reach_the_Preview_unchanged()
    {
        var result = new MarkdownProseDiffService().Render(
            null, "[other](docs/other.md#setup) and [here](#top)", MarkdownProsePreviewMode.After);

        Assert.Contains("href=\"docs/other.md#setup\"", result.Html);
        Assert.Contains("href=\"#top\"", result.Html);
    }

    // ---- reading the linked file ----

    [Fact]
    public async Task The_linked_file_is_read_from_disk_by_the_Worker_as_text()
    {
        object? sent = null;
        var bridge = new FakeWorkerBridge();
        bridge.RespondAsync("GetFileContents", (args, _) =>
        {
            sent = args;
            return Task.FromResult(new WorkerCommandResponse(true, new { content = "# Other" }, null));
        });

        var result = await Client(bridge).GetFileTextAsync(@"C:\ws", "ws", "repo", "root-repo", "docs/other.md", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("# Other", result.Content);
        Assert.Null(result.ErrorMessage);
        Assert.Equal("docs/other.md", Arg(sent, "filePath"));
        Assert.Equal("repo", Arg(sent, "repositoryName"));
        Assert.Equal("ws", Arg(sent, "workspaceName"));
        Assert.Equal("root-repo", Arg(sent, "workspaceRepositoryName"));
        Assert.Equal(@"C:\ws", Arg(sent, "workspaceRoot"));
        // Text, not the Base64 form the image embedder asks for.
        Assert.Null(sent!.GetType().GetProperty("asBase64"));
    }

    [Theory]
    [InlineData("File not found: docs/missing.md")]
    [InlineData("Path escapes the repository.")]
    public async Task A_file_the_Worker_does_not_return_is_a_failure_with_its_reason(string workerError)
    {
        var bridge = new FakeWorkerBridge();
        bridge.RespondAsync("GetFileContents", (_, _) =>
            Task.FromResult(new WorkerCommandResponse(true, new { errorMessage = workerError }, null)));

        var result = await Client(bridge).GetFileTextAsync(@"C:\ws", "ws", "repo", null, "docs/missing.md", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.Content);
        Assert.Equal(workerError, result.ErrorMessage);
    }

    [Fact]
    public async Task A_Worker_that_does_not_answer_is_a_failure_with_its_reason()
    {
        var bridge = new FakeWorkerBridge();
        bridge.RespondAsync("GetFileContents", (_, _) =>
            Task.FromResult(new WorkerCommandResponse(false, null, "Worker not connected.")));

        var result = await Client(bridge).GetFileTextAsync(@"C:\ws", "ws", "repo", null, "docs/other.md", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Worker not connected.", result.ErrorMessage);
    }

    [Fact]
    public async Task An_empty_file_is_read_as_empty_text()
    {
        var bridge = new FakeWorkerBridge();
        bridge.RespondAsync("GetFileContents", (_, _) =>
            Task.FromResult(new WorkerCommandResponse(true, new { content = "" }, null)));

        var result = await Client(bridge).GetFileTextAsync(@"C:\ws", "ws", "repo", null, "docs/empty.md", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(string.Empty, result.Content);
    }

    private static GitChangesWorkerClient Client(FakeWorkerBridge bridge) => new(bridge, new NoCapabilities());

    private static object? Arg(object? args, string name) => args!.GetType().GetProperty(name)!.GetValue(args);

    private sealed class NoCapabilities : IWorkspaceCapabilitiesResolver
    {
        public Task<WorkspaceCapabilities> GetAsync(int workspaceId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, WorkspaceCapabilities>> GetManyAsync(
            IReadOnlyCollection<int> workspaceIds, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // ---- the click, in the preview script ----

    [Fact]
    public void Mermaid_keeps_the_strict_security_level()
    {
        Assert.Contains("api.initialize({ ...MERMAID_CONFIG });", Function("configureMermaid"));
        Assert.Matches(@"const MERMAID_CONFIG = \{[^}]*securityLevel: 'strict',", Script);
    }

    [Fact]
    public void A_link_is_read_from_the_document_and_from_a_diagram_node()
    {
        var href = Function("linkHref");
        Assert.Contains("a.getAttribute('href')", href);
        // Mermaid draws a node with a click target inside an SVG link.
        Assert.Contains("a.getAttributeNS(XLINK_NS, 'href')", href);
        Assert.Contains("const XLINK_NS = 'http://www.w3.org/1999/xlink';", Script);
    }

    [Fact]
    public void Only_a_link_with_a_scheme_or_a_host_opens_in_a_new_tab()
    {
        var kind = Function("linkKind");
        Assert.Contains("href.startsWith('#')", kind);
        Assert.Contains("href.startsWith('//') || LINK_SCHEME.test(href)", kind);
        Assert.Contains("return 'file';", kind);

        var safe = Function("openSafeLinks");
        Assert.Contains("root.querySelectorAll('a')", safe);
        Assert.Contains("linkKind(linkHref(a)) === 'external'", safe);
        Assert.Contains("a.setAttribute('target', '_blank');", safe);
        // A file or heading link must not open the Changes route in another tab.
        Assert.Contains("a.removeAttribute('target');", safe);
    }

    [Fact]
    public void A_heading_link_scrolls_and_a_file_link_goes_to_the_page()
    {
        var follow = Function("followLink");
        Assert.Contains("event?.preventDefault();", follow);
        Assert.Contains("scrollToHeadingIn(entry, headingId);", follow);
        Assert.Contains("entry.dotNetRef?.invokeMethodAsync('OpenLinkAsync', href)", follow);
        // An external link is left to the browser.
        Assert.Contains("if (kind !== 'heading' && kind !== 'file') {\n        return false;", follow.Replace("\r\n", "\n"));

        var scroll = Function("scrollToHeadingIn");
        Assert.Contains("CSS.escape(headingId)", scroll);
        Assert.Contains("target.scrollIntoView(", scroll);
    }

    [Fact]
    public void Clicks_are_handled_for_the_document_and_released_with_the_viewer()
    {
        var init = Function("init");
        Assert.Contains("dotNetRef: dotNetRef ?? null,", init);
        Assert.Contains("el.addEventListener('click', entry.onLinkClick);", init);

        var dispose = Function("dispose");
        Assert.Contains("entry.el.removeEventListener('click', entry.onLinkClick);", dispose);
        Assert.Contains("entry.dotNetRef = null;", dispose);
    }

    [Fact]
    public void Diagram_links_work_inline_and_expanded()
    {
        Assert.Contains("host.innerHTML = svg;\n    openSafeLinks(host);", Function("drawInPage").Replace("\r\n", "\n"));
        var inline = Function("renderMermaidIn");
        Assert.Contains("await drawInPage(mermaid, ", inline);
        Assert.Contains("onLink: (anchor) => activateLink(entry, anchor),", inline);
        Assert.Contains("onExpand: () => openMermaidLightbox(entry, source, findPrecedingHeadingTitle(wrap), image),", inline);

        var lightbox = Function("openMermaidLightbox");
        Assert.Contains("await drawInPage(mermaid, ", lightbox);
        Assert.Contains("onLink: (anchor) => activateLink(entry, anchor),", lightbox);
        Assert.Contains("overlay.addEventListener('click', (e) => onPreviewLinkClick(entry, e));", lightbox);
    }

    [Fact]
    public void A_pan_follows_a_link_only_when_the_pointer_did_not_move()
    {
        var pan = Function("attachPanZoom");
        Assert.Contains("panAnchor = e.target.closest?.('a') ?? null;", pan);
        Assert.Contains("> PAN_CLICK_SLOP_PX", pan);
        Assert.Contains("const anchor = e.type === 'pointerup' && !panMoved ? panAnchor : null;", pan);
        Assert.Contains("onLink(anchor);", pan);
        // The click that may follow a pan is swallowed, so a drag over a node never opens its link.
        Assert.Contains("if (suppressClick && !e.target.closest('.mermaid-panzoom-controls'))", pan);
    }

    [Fact]
    public void A_heading_of_the_opened_file_is_scrolled_to_after_the_diagrams_are_drawn()
    {
        var set = Function("setHtml");
        var render = set.IndexOf("await Promise.all([highlightCodeIn(entry.el), renderMermaidIn(entry, isIsolated)]);", StringComparison.Ordinal);
        var scroll = set.IndexOf("scrollToHeadingIn(entry, headingId);", StringComparison.Ordinal);
        Assert.True(render >= 0 && scroll > render);
        // A document that was replaced meanwhile is not scrolled.
        Assert.Contains("version === entry.contentVersion", set);
    }

    // ---- the page ----

    [Fact]
    public void The_preview_header_names_the_file_shown_and_offers_the_way_back()
    {
        Assert.Contains("@if (CanGoBack)", ViewerMarkup);
        Assert.Contains("@onclick=\"OnGoBack\"", ViewerMarkup);
        Assert.Contains("title=\"@FilePath\">@FileName</strong>", ViewerMarkup);

        Assert.Contains("FileName=\"@System.IO.Path.GetFileName(PreviewFilePath)\"", FileViewerMarkup);
        Assert.Contains("CanGoBack=\"@CanGoBack\"", FileViewerMarkup);
        Assert.Contains("OnGoBack=\"OnGoBack\"", FileViewerMarkup);
        Assert.Contains("OnOpenLink=\"OnOpenLink\"", FileViewerMarkup);
        Assert.Contains("PreviewFilePath=\"@MarkdownPreviewFilePath\"", PageMarkup);
        Assert.Contains("CanGoBack=\"@CanGoBackInPreview\"", PageMarkup);
        Assert.Contains("OnGoBack=\"GoBackInPreviewAsync\"", PageMarkup);
        Assert.Contains("OnOpenLink=\"OpenMarkdownLinkAsync\"", PageMarkup);
    }

    /// <summary>
    /// Issue 587: the Back button made the preview header taller, and the file name was not level with it. The
    /// button (1.35rem) is taller than one line of the header, so its margin has to take the difference, and the
    /// header has to center its items. Measured in a browser once; this holds the numbers that give the result.
    /// </summary>
    [Fact]
    public void The_back_button_does_not_make_the_preview_header_taller_and_is_level_with_the_text()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "git-changes.css"));

        var header = CssRule(css, ".markdown-diff-viewer-header {");
        Assert.Contains("align-items: center;", header);

        // Bootstrap's body line height, which the header inherits.
        const decimal lineHeight = 1.5m;
        var line = Rem(header, "font-size") * lineHeight;

        var button = Rem(CssRule(css, ".git-diff-expand-btn {"), "height");
        var margin = Rem(CssRule(css, ".markdown-diff-viewer-header__back {"), "margin-block");
        Assert.True(button > line, "The button is expected to be taller than the line; if not, the margin can go.");
        Assert.True(
            button + (2 * margin) <= line,
            $"The Back button takes {button + (2 * margin)}rem of the header row and one line of text is {line}rem.");
    }

    private static string CssRule(string css, string selectorStart)
    {
        var start = css.IndexOf("\n" + selectorStart, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected CSS rule '{selectorStart}'.");
        return css[start..css.IndexOf('}', start)];
    }

    private static decimal Rem(string rule, string property)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            rule, @"(?<![\w-])" + property + @":\s*(-?[\d.]+)rem;");
        Assert.True(match.Success, $"Expected '{property}' in rem in: {rule}");
        return decimal.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void A_linked_file_that_is_not_a_change_has_no_diff_controls()
    {
        var guard = FileViewerMarkup.IndexOf("@if (!IsLinkedDocument)", StringComparison.Ordinal);
        var surface = FileViewerMarkup.IndexOf("aria-label=\"Markdown surface\"", StringComparison.Ordinal);
        var actions = FileViewerMarkup.IndexOf("git-diff-chrome__actions", StringComparison.Ordinal);
        Assert.Contains("IsLinkedDocument=\"@(_linkedDocument != null)\"", PageMarkup);
        Assert.True(guard >= 0 && surface > guard && actions > surface);
    }
}
