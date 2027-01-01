using GrayMoon.App.Services.GitChanges;

namespace GrayMoon.App.Tests.Documents;

public sealed class MarkdownProseDiffServiceTests
{
    private readonly MarkdownProseDiffService _sut = new();

    [Fact]
    public void After_renders_heading_and_emphasis()
    {
        var result = _sut.Render("# Title\n\nHello **world**", "# Title\n\nHello **world**", MarkdownProsePreviewMode.After);

        Assert.True(result.Success);
        Assert.Contains("<h1", result.Html);
        Assert.Contains("<strong>world</strong>", result.Html);
        Assert.DoesNotContain("<ins", result.Html);
    }

    [Fact]
    public void Changes_highlights_word_edit()
    {
        var result = _sut.Render("Hello old world", "Hello new world", MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.Contains("<del", result.Html);
        Assert.Contains("<ins", result.Html);
        Assert.Contains("old", result.Html);
        Assert.Contains("new", result.Html);
    }

    [Fact]
    public void Changes_preserves_table()
    {
        const string table = "| A | B |\n| --- | --- |\n| 1 | 2 |\n";
        var result = _sut.Render(table, table.Replace("2", "3"), MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.Contains("<table", result.Html);
    }

    [Fact]
    public void New_file_wraps_as_all_inserts()
    {
        var result = _sut.Render(null, "# Brand new", MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.Contains("markdown-diff-all-ins", result.Html);
        Assert.Contains("<h1", result.Html);
    }

    [Fact]
    public void Deleted_file_wraps_as_all_deletes()
    {
        var result = _sut.Render("# Gone", null, MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.Contains("markdown-diff-all-del", result.Html);
        Assert.Contains("<h1", result.Html);
    }

    [Fact]
    public void Empty_both_sides_returns_empty_html()
    {
        var result = _sut.Render("", "", MarkdownProsePreviewMode.After);

        Assert.True(result.Success);
        Assert.True(string.IsNullOrEmpty(result.Html));
    }

    private const string HtmlTableDocument =
        "<a id=\"section-2-2\"></a>\r\n###### 2.2 Index and Kind\r\n\r\nThe structure.\r\n\r\n"
        + "<table>\r\n<colgroup>\r\n<col style=\"width: 50%\" />\r\n<col style=\"width: 50%\" />\r\n</colgroup>\r\n"
        + "<thead>\r\n<tr class=\"header\">\r\n<th>0</th>\r\n<th><p>1</p>\r\n<p>0</p></th>\r\n</tr>\r\n</thead>\r\n"
        + "<tbody>\r\n<tr class=\"odd\">\r\n<td colspan=\"2\">Property Index</td>\r\n</tr>\r\n</tbody>\r\n</table>\r\n";

    [Theory]
    [InlineData(MarkdownProsePreviewMode.After)]
    [InlineData(MarkdownProsePreviewMode.Changes)]
    public void An_html_table_in_the_markdown_is_rendered_as_a_table(MarkdownProsePreviewMode mode)
    {
        var result = _sut.Render(mode == MarkdownProsePreviewMode.Changes ? "Old text.\r\n" : null, HtmlTableDocument, mode);

        Assert.True(result.Success);
        var html = result.Html!;
        Assert.Contains("<table>", html);
        // In Changes the cell text is wrapped in the mark of an insertion.
        Assert.Contains("<td colspan=\"2\">", html);
        Assert.Contains("Property Index", html);
        Assert.Contains("<tr class=\"header\">", html);
        Assert.Contains("width: 50%", html);
        Assert.DoesNotContain("&lt;table", html);
        Assert.DoesNotContain("&lt;td", html);
        // The anchor a link to the section points at, and the heading right below it.
        Assert.Contains("<a id=\"section-2-2\"></a>", html);
        Assert.Contains("<h6", html);
    }

    [Fact]
    public void A_tag_that_is_not_plain_document_html_stays_visible_text()
    {
        var result = _sut.Render(
            null,
            "Set <PackageVersion> and List<string> here.\n\n<div>\n<script>alert(1)</script>\n<iframe src=\"https://example.com\"></iframe>\n"
            + "<form action=\"https://example.com\"><input name=\"a\"><button>Go</button></form>\n</div>\n",
            MarkdownProsePreviewMode.After);

        Assert.True(result.Success);
        var html = result.Html!;
        Assert.Contains("&lt;PackageVersion&gt;", html);
        Assert.Contains("List&lt;string&gt;", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.Contains("&lt;iframe", html);
        Assert.Contains("&lt;form", html);
        foreach (var tag in new[] { "<script", "<iframe", "<form", "<input", "<button" })
            Assert.DoesNotContain(tag, html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Html_in_the_markdown_cannot_run_script_or_cover_the_page()
    {
        var result = _sut.Render(
            null,
            "<div onclick=\"alert(1)\" style=\"position: fixed; top: 0; width: 40%; background: url(javascript:alert(1))\">x</div>\n\n"
            + "<a href=\"javascript:alert(1)\">link</a> <img src=\"x\" onerror=\"alert(1)\">\n",
            MarkdownProsePreviewMode.After);

        Assert.True(result.Success);
        var html = result.Html!;
        Assert.DoesNotContain("onclick", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("position", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("background", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("width: 40%", html);
    }

    [Fact]
    public void Strips_script_payload_from_markdown_html_attempt()
    {
        // A script tag is not document HTML: it is shown as text, and the sanitizer would drop it anyway.
        var result = _sut.Render(
            "Safe",
            "Safe <script>alert(1)</script>",
            MarkdownProsePreviewMode.After);

        Assert.True(result.Success);
        Assert.DoesNotContain("<script", result.Html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Mermaid_fence_emitted_as_pre_mermaid()
    {
        const string md = "```mermaid\nflowchart LR\n  A --> B\n```\n";
        var result = _sut.Render(md, md, MarkdownProsePreviewMode.After);

        Assert.True(result.Success);
        Assert.Contains("class=\"mermaid\"", result.Html);
        Assert.Contains("flowchart LR", result.Html);
        Assert.DoesNotContain("language-mermaid", result.Html);
    }

    [Fact]
    public void Too_large_returns_too_large_flag()
    {
        var huge = new string('x', MarkdownProseDiffService.SoftCharLimitPerSide + 1);
        var result = _sut.Render(huge, "small", MarkdownProsePreviewMode.Changes);

        Assert.False(result.Success);
        Assert.True(result.TooLarge);
        Assert.Contains("too large", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Before_uses_original_only()
    {
        var result = _sut.Render("# Before", "# After", MarkdownProsePreviewMode.Before);

        Assert.True(result.Success);
        Assert.Contains("Before", result.Html);
        Assert.DoesNotContain("After", result.Html);
    }

    [Fact]
    public void Changes_preserves_unicode_box_drawing()
    {
        // Regression: HtmlDiff must not turn U+251C (├) into Windows-1252 mojibake (â"œ).
        var oldMd = "```\nRoot\n\u251C\u2500\u2500 child\n```\n";
        var newMd = "Root responsibilities:\n\n- child\n";
        var result = _sut.Render(oldMd, newMd, MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.NotNull(result.Html);
        Assert.DoesNotContain("\u00E2", result.Html);
        Assert.True(
            result.Html.Contains('\u251C') || result.Html.Contains("child", StringComparison.Ordinal),
            "Expected box drawing or the shared word 'child' to survive the diff.");
    }

    [Fact]
    public void RepairUtf8Mojibake_restores_box_drawing_tee()
    {
        // â"œâ"€â"€ as committed in Desktop README HEAD~1 (UTF-8 of CP1252-misread ├──).
        var mojibake = "\u00E2\u201D\u0153\u00E2\u201D\u20AC\u00E2\u201D\u20AC starts App";
        var repaired = MarkdownProseDiffService.RepairUtf8Mojibake(mojibake);

        Assert.Contains("\u251C\u2500\u2500", repaired);
        Assert.DoesNotContain("\u00E2", repaired);
    }

    [Fact]
    public void Changes_repairs_mojibake_on_deleted_side()
    {
        var oldMd = "```\nGrayMoon.Desktop.exe\n\u00E2\u201D\u0153\u00E2\u201D\u20AC\u00E2\u201D\u20AC starts App\n```\n";
        var newMd = "Desktop responsibilities:\n\n- starts App\n";
        var result = _sut.Render(oldMd, newMd, MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.NotNull(result.Html);
        Assert.DoesNotContain("\u00E2\u201D\u0153", result.Html);
        Assert.Contains("starts App", result.Html);
    }

    [Fact]
    public void Changes_with_mermaid_and_code_fence_does_not_throw_overlapping_blocks()
    {
        const string oldMd = "```mermaid\nflowchart LR\n  A --> B\n```\n\n```\n\u251C\u2500\u2500 item\n```\n";
        const string newMd = "```mermaid\nflowchart LR\n  A --> C\n```\n\n```\n\u251C\u2500\u2500 item\n\u2514\u2500\u2500 other\n```\n";

        var result = _sut.Render(oldMd, newMd, MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.Html);
        Assert.Contains("mermaid", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains('\u251C', result.Html);
        Assert.Contains("<del", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<ins", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("class=\"mermaid\"", result.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void Changes_marks_removed_text_with_del_diff_class()
    {
        var result = _sut.Render("Hello old world", "Hello new world", MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.NotNull(result.Html);
        Assert.Contains("diffmod", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<del", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("old", result.Html);
    }

    [Fact]
    public void Changes_marks_replaced_pre_block_with_del_wrapper()
    {
        var result = _sut.Render("```\nold line\n```\n", "```\nnew line\n```\n", MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success);
        Assert.NotNull(result.Html);
        Assert.Contains("<del", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("old line", result.Html);
        Assert.Contains("<ins", result.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("new line", result.Html);
    }

    private const string ReplacedListBefore =
        "## Phase 0 outcome (11 December 2026)\n\n"
        + "Phase 0 is done at the baseline commit. Artifacts: `phase-0/README.md` (index and exit gate), five inventories, `adr-mcp-boundary.md`, `threat-model.md`, `proposed-tools.md`, `compatibility-matrix.md`, the spike source, and `McpBaselineCharacterizationTests` in `GrayMoon.App.Tests`. Baseline: solution builds; Common 487, Worker 1,327 (2 skipped) and App 6,254 tests pass.\n\n"
        + "Changes to the phases below, each traced to a finding (ADR decision in brackets):\n\n"
        + "- **Phase 1 grows.** The per-context lock has no production caller, so making it real for the UI comes first [D2]. Add: facades that lock inside must accept an operation the coordinator holds [D1]; mutations with no lock today (branch routes, path-scope stage and unstage, delete branch, PR title and close, version files, CI actions, Remove Feature admission) come under admission; cancel gets an owner check and a refused start stops returning an abortable handle [D4]; operation origin becomes an explicit property [D5]; results are published process-wide instead of from the starting circuit [D6].\n"
        + "- **Phase 2.3:** the Update-and-Push fallback approval is an in-memory id (one per context, 30 minutes, lost on restart); move it onto the shared approval record.\n"
        + "- **Phase 3.1:** GrayMoon validates Origin for `/mcp` itself (the SDK does not); `/mcp` is mapped in Desktop mode only in the first version (owner decision); protocol floor is 2025-06-18.\n\n"
        + "## Next section\n\nThe closing paragraph stays as it was.\n";

    private const string ReplacedListAfter =
        "## Scope and build order\n\n"
        + "Phase 0 is done at the baseline commit and is not repeated. Its sections above are kept as the record of what was asked; the results are in `phase-0/` (start at `README.md`): five inventories, `adr-mcp-boundary.md` (decisions D1 to D18), `threat-model.md`, `proposed-tools.md`, `compatibility-matrix.md`, the spike source, and `McpBaselineCharacterizationTests` in `GrayMoon.App.Tests`. Each of those tests names the phase that replaces the behaviour it pins and is inverted there, not deleted. Baseline after the Worker ref-name fix: Common 487, Worker 1,351 (2 skipped), App 6,254 tests pass.\n\n"
        + "This version is local only: Desktop mode, loopback, paired bearer token. Design section 13 lists what is not built (Docker and LAN access, OAuth, the Tasks extension, guarding existing REST routes).\n\n"
        + "## Next section\n\nThe closing paragraph stays as it was.\n";

    [Fact]
    public void Changes_keeps_bold_inside_the_deleted_list_items_it_came_from()
    {
        var result = _sut.Render(ReplacedListBefore, ReplacedListAfter, MarkdownProsePreviewMode.Changes);

        Assert.True(result.Success, result.ErrorMessage);
        var body = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(result.Html!).Body!;

        // A bold element that was left open is reopened by the parser around every block that follows it.
        foreach (var strong in body.QuerySelectorAll("strong"))
            Assert.Empty(strong.QuerySelectorAll("li, p, ul, h2, strong"));
        var closing = body.QuerySelectorAll("p").Last();
        Assert.Contains("closing paragraph", closing.TextContent);
        Assert.Null(closing.Closest("strong"));

        // The three labels are the only bold text of either document.
        Assert.Equal(
            ["Phase 1 grows.", "Phase 2.3:", "Phase 3.1:"],
            body.QuerySelectorAll("strong").Select(s => s.TextContent.Trim()).ToArray());
    }

    [Fact]
    public void Changes_does_not_mix_an_inserted_paragraph_into_a_deleted_list_item()
    {
        var result = _sut.Render(ReplacedListBefore, ReplacedListAfter, MarkdownProsePreviewMode.Changes);

        var body = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(result.Html!).Body!;
        foreach (var item in body.QuerySelectorAll("li"))
            Assert.Empty(item.QuerySelectorAll("ins"));
    }
}
