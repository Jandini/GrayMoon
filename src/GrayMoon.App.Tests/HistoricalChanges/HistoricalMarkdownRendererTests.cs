using System.Text;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using static GrayMoon.App.Tests.HistoricalChanges.FakeHistory;

namespace GrayMoon.App.Tests.HistoricalChanges;

/// <summary>Every image and link of a historical preview belongs to one side: its commit and its path.</summary>
public sealed class HistoricalMarkdownRendererTests
{
    private static readonly byte[] OldPng = [.. Png, 1];
    private static readonly byte[] NewPng = [.. Png, 2];

    private static string Uri(byte[] png) => $"data:image/png;base64,{Convert.ToBase64String(png)}";

    private static async Task<string> RenderAsync(
        FakeHistory history, GitRevisionFileChange change, string before, string after, MarkdownProsePreviewMode mode = MarkdownProsePreviewMode.Changes, HistoricalMarkdownRenderer? renderer = null)
    {
        renderer ??= new HistoricalMarkdownRenderer(history, new MarkdownProseDiffService());
        var document = new GitDiffDocument
        {
            Path = change.Path, Comparison = GitDiffComparison.Revision, State = GitDiffContentState.Normal, OriginalContent = before, ModifiedContent = after,
        };
        var result = await renderer.RenderAsync(Moment(), new HistoricalFile(ApiRange, change), document, mode, CancellationToken.None);
        Assert.True(result.Success, result.ErrorMessage);
        return result.Html!;
    }

    [Fact]
    public async Task An_image_replaced_under_the_same_name_shows_the_old_one_as_deleted_and_the_new_one_as_inserted()
    {
        var history = new FakeHistory().Put(Parent, "docs/a.png", OldPng).Put(Commit, "docs/a.png", NewPng);

        var html = await RenderAsync(history, Change("docs/x.md"), "See ![pic](a.png) here", "See ![pic](a.png) here");

        Assert.Matches($"<del[^>]*><img src=\"{System.Text.RegularExpressions.Regex.Escape(Uri(OldPng))}\"", html);
        Assert.Matches($"<ins[^>]*><img src=\"{System.Text.RegularExpressions.Regex.Escape(Uri(NewPng))}\"", html);
    }

    [Fact]
    public async Task An_image_that_did_not_change_is_no_difference()
    {
        var history = new FakeHistory().Put(Parent, "a.png", Png).Put(Commit, "a.png", Png);

        var html = await RenderAsync(history, Change("x.md"), "![pic](a.png)", "![pic](a.png)");

        Assert.Contains(Uri(Png), html);
        Assert.DoesNotContain("<ins", html);
        Assert.DoesNotContain("<del", html);
    }

    [Fact]
    public async Task The_old_side_of_a_renamed_document_reads_beside_its_old_path()
    {
        var history = new FakeHistory().Put(Parent, "old/a.png", OldPng).Put(Commit, "new/a.png", NewPng);

        await RenderAsync(history, Change("new/x.md", GitChangeKind.Renamed, from: "old/x.md"), "![p](a.png)", "![p](a.png)");

        Assert.Equal(
            [new HistoricalSide(ApiId, Parent, "old/a.png", HistoricalSideKind.Before), new HistoricalSide(ApiId, Commit, "new/a.png", HistoricalSideKind.After)],
            history.FileReads.OrderByDescending(r => r.Kind == HistoricalSideKind.Before));
    }

    [Fact]
    public async Task A_deleted_document_shows_the_images_it_had()
    {
        var history = new FakeHistory().Put(Parent, "a.png", OldPng);

        var html = await RenderAsync(history, Change("x.md", GitChangeKind.Deleted), "![p](a.png)", "");

        Assert.Contains(Uri(OldPng), html);
        Assert.Contains("markdown-diff-all-del", html);
        Assert.All(history.FileReads, r => Assert.Equal(Parent, r.Sha));
    }

    [Fact]
    public async Task An_image_that_is_not_in_the_commit_is_missing()
    {
        // That it is not read from the checkout either is a matter of structure: HistoricalChangesIsolationConventionTests.
        var html = await RenderAsync(new FakeHistory(), Change("x.md"), "", "![The plan](img/plan.png)", MarkdownProsePreviewMode.After);

        Assert.DoesNotContain("<img", html);
        Assert.Contains($"The plan: The file is not in commit {Commit[..7]}: img/plan.png", html);
    }

    [Theory]
    [InlineData("../../x.png", "outside the repository")]
    [InlineData("//example.com/x.png", "a remote image that is not part of the commit")]
    [InlineData("ftp://example.com/x.png", "not a file of the repository")]
    [InlineData("https://example.com/x.png", "a remote image that is not part of the commit")]
    public async Task No_image_is_left_for_the_browser_to_load(string address, string reason)
    {
        var html = await RenderAsync(new FakeHistory(), Change("docs/x.md"), "", $"![p]({address})", MarkdownProsePreviewMode.After);

        Assert.DoesNotContain("<img", html);
        Assert.Contains(reason, html);
    }

    [Fact]
    public async Task Without_a_Worker_an_image_is_not_read_yet_and_the_document_does_not_say_why()
    {
        var history = new FakeHistory { NoFiles = new(HistoricalOutcome.WorkerUnavailable, Error: "The Worker is not connected.") };

        var html = await RenderAsync(history, Change("x.md"), "", "![p](a.png)", MarkdownProsePreviewMode.After);

        Assert.Contains("p: The image was not read yet.", html);
        Assert.DoesNotContain("not connected", html);
    }

    /// <summary>Whatever the steps before left in the HTML: the last step lets no address through that the browser would load.</summary>
    [Theory]
    [InlineData("<img src=\"https://elsewhere.example/a.png\">")]
    [InlineData("<img src=\"//elsewhere.example/a.png\">")]
    [InlineData("<img src=\"a.png\">")]
    [InlineData("<img src=\"data:image/png;base64,AAAA\">")]
    [InlineData("<p style=\"background:url(https://elsewhere.example/a.png)\">x</p>")]
    [InlineData("<p style=\"width:url(https://elsewhere.example/a.png);text-align:url(https://elsewhere.example/a.png)\">x</p>")]
    [InlineData("<img srcset=\"https://elsewhere.example/a.png 1x\">")]
    [InlineData("<picture><source srcset=\"https://elsewhere.example/a.png\"><img></picture>")]
    [InlineData("<video poster=\"https://elsewhere.example/a.png\"><source src=\"https://elsewhere.example/a.mp4\"></video>")]
    [InlineData("<table background=\"https://elsewhere.example/a.png\"><tr><td background=\"https://elsewhere.example/a.png\">x</td></tr></table>")]
    [InlineData("<link rel=\"stylesheet\" href=\"https://elsewhere.example/a.css\"><style>@import 'https://elsewhere.example/a.css';</style>")]
    [InlineData("<svg><image href=\"https://elsewhere.example/a.png\"/><use href=\"https://elsewhere.example/a.svg#x\"/></svg>")]
    public void The_last_step_lets_no_address_through_that_would_be_loaded(string html)
    {
        var renderer = new HistoricalMarkdownRenderer(new FakeHistory(), new MarkdownProseDiffService());

        var finished = renderer.Finish(html + "<a href=\"https://elsewhere.example/page\">link</a>", []).Html!;

        Assert.EndsWith("<a href=\"https://elsewhere.example/page\">link</a>", finished);
        // The link is the only place with an address.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(finished, "elsewhere|src|a\\.png|data:"));
    }

    /// <summary>The mark of a link is in the page for all to see. It does not give away how an image is named, and a name nobody gave is no image.</summary>
    [Fact]
    public async Task A_document_that_knows_the_mark_of_a_link_cannot_name_an_image()
    {
        var renderer = new HistoricalMarkdownRenderer(new FakeHistory(), new MarkdownProseDiffService());
        var html = await RenderAsync(new FakeHistory(), Change("x.md"), "[gone](gone.md) stays", "stays", renderer: renderer);
        var secret = System.Text.RegularExpressions.Regex.Match(html, "gm-before=([0-9a-f]+)").Groups[1].Value;
        var name = $"gm-image-{secret}-{new string('0', 64)}";

        var finished = renderer.Finish($"<img src=\"{name}\" alt=\"a\"><p>src=\"{name}\"</p>", new Dictionary<string, string> { [name + "1"] = Uri(Png) }).Html!;

        Assert.Equal($"<img alt=\"a\"><p>src=\"{name}\"</p>", finished);
    }

    [Theory]
    [InlineData(MarkdownProsePreviewMode.Changes)]
    [InlineData(MarkdownProsePreviewMode.Before)]
    [InlineData(MarkdownProsePreviewMode.After)]
    public async Task A_document_without_an_old_side_is_all_new_and_reads_only_its_own_commit(MarkdownProsePreviewMode mode)
    {
        var history = new FakeHistory().Put(Commit, "a.png", NewPng);

        var html = await RenderAsync(history, Change("x.md", GitChangeKind.Added), "", "![p](a.png)", mode);

        Assert.Equal(mode != MarkdownProsePreviewMode.Before, html.Contains(Uri(NewPng), StringComparison.Ordinal));
        Assert.Equal(mode == MarkdownProsePreviewMode.Changes, html.Contains("markdown-diff-all-ins", StringComparison.Ordinal));
        Assert.Equal(mode == MarkdownProsePreviewMode.Before, html.Length == 0);
        Assert.All(history.FileReads, r => Assert.Equal(Commit, r.Sha));
    }

    [Fact]
    public async Task An_image_kept_in_LFS_says_so()
    {
        var history = new FakeHistory().Put(Commit, "a.png", "version https://git-lfs.github.com/spec/v1\noid sha256:1\nsize 2\n");

        Assert.Contains("Git LFS", await RenderAsync(history, Change("x.md"), "", "![p](a.png)", MarkdownProsePreviewMode.After));
    }

    [Fact]
    public async Task A_script_in_an_SVG_or_a_document_does_not_reach_the_page()
    {
        var history = new FakeHistory().Put(Commit, "a.svg", "<svg><script>alert(1)</script></svg>");

        var html = await RenderAsync(history, Change("x.md"), "", "![p](a.svg)\n\n<img src=\"a.svg\" onerror=\"alert(2)\">\n\n[x](javascript:alert(3))\n\n<script>alert(4)</script>");

        Assert.DoesNotContain("data:image/svg", html);
        Assert.DoesNotContain("onerror", html);
        Assert.DoesNotContain("javascript:", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public async Task An_image_with_an_encoded_name_is_found()
    {
        var history = new FakeHistory().Put(Commit, "my plan.png", Png);

        Assert.Contains(Uri(Png), await RenderAsync(history, Change("x.md"), "", "![p](my%20plan.png)", MarkdownProsePreviewMode.After));
    }

    [Fact]
    public async Task Images_above_the_limit_say_so()
    {
        var history = new FakeHistory();
        for (var i = 0; i < 30; i++)
            history.Put(Commit, $"{i}.png", [.. Png, (byte)i]);

        var html = await RenderAsync(history, Change("x.md"), "", string.Concat(Enumerable.Range(0, 30).Select(i => $"![p]({i}.png) ")), MarkdownProsePreviewMode.After);

        Assert.Equal(24, history.FileReads.Count);
        Assert.Equal(24, html.Split("<img").Length - 1);
        Assert.Equal(6, html.Split("Only the first 24 images are shown.").Length - 1);
    }

    [Fact]
    public async Task Only_a_deleted_link_belongs_to_the_side_before()
    {
        var history = new FakeHistory();
        var renderer = new HistoricalMarkdownRenderer(history, new MarkdownProseDiffService());
        var html = await RenderAsync(
            history, Change("x.md"),
            "Read [same](same.md) and [gone](gone.md#top) now.\n\n[moved](old.md)", "Read [same](same.md) and now.\n\n[moved](new.md)", renderer: renderer);

        var links = System.Text.RegularExpressions.Regex.Matches(html, "href=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToList();
        var before = links.Where(renderer.IsBeforeLink).Select(l => MarkdownLinkResolver.Resolve("x.md", l)).OrderBy(t => t.FilePath).ToList();
        Assert.Equal([("gone.md", "top"), ("old.md", null)], before.Select(t => (t.FilePath, t.Fragment)));
        Assert.Equal(["new.md", "same.md"], links.Where(l => !renderer.IsBeforeLink(l)).Order());
        // The mark of one view means nothing in another.
        Assert.DoesNotContain(links, new HistoricalMarkdownRenderer(history, new MarkdownProseDiffService()).IsBeforeLink);
    }

    [Theory]
    [InlineData("https://example.com/a.png?x=1&y=2", "https://example.com/a.png?x=1&amp;y=2")]
    [InlineData("//example.com/a.png", "//example.com/a.png")]
    public async Task A_remote_image_is_a_link_and_is_not_fetched(string address, string href)
    {
        var html = await RenderAsync(new FakeHistory(), Change("x.md"), "", $"![Build]({address})", MarkdownProsePreviewMode.After);

        Assert.DoesNotContain("<img", html);
        Assert.Contains($"<a href=\"{href}\"", html);
        Assert.Matches("class=\"markdown-img-fallback\"[^>]*>Build: a remote image that is not part of the commit", html);
    }

    [Fact]
    public async Task A_remote_image_in_a_link_stays_in_that_link()
    {
        var html = await RenderAsync(new FakeHistory(), Change("x.md"), "", "[![Build](https://example.com/a.png)](https://example.com/runs)", MarkdownProsePreviewMode.After);

        Assert.Equal(["https://example.com/runs"], System.Text.RegularExpressions.Regex.Matches(html, "href=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
        Assert.Contains("https://example.com/a.png", html);
    }

    /// <summary>What a diagram names is not looked at here: the viewer draws it where nothing can be loaded (diagram-frame.js).</summary>
    [Theory]
    [InlineData("flowchart LR\n  A@{ img: \"https://example.com/a.png\", w: 60 }")]
    [InlineData("flowchart LR\n  A --> B\n  click A \"https://example.com/a\"")]
    public async Task A_diagram_is_given_to_the_viewer_as_it_is_written(string diagram)
    {
        foreach (var mode in new[] { MarkdownProsePreviewMode.Changes, MarkdownProsePreviewMode.After })
        {
            var html = await RenderAsync(new FakeHistory(), Change("x.md"), "", $"```mermaid\n{diagram}\n```", mode);
            Assert.Contains($"<pre class=\"mermaid\">{diagram.Replace(">", "&gt;", StringComparison.Ordinal)}", html);
        }
    }

    [Fact]
    public async Task A_data_address_in_a_document_is_an_image_that_can_be_shown_or_nothing()
    {
        const string BadSvg = "data:image/svg+xml;base64,PHN2Zz48c2NyaXB0PmFsZXJ0KDEpPC9zY3JpcHQ+PC9zdmc+";
        var good = Uri(NewPng);

        var html = await RenderAsync(
            new FakeHistory(), Change("x.md"), "",
            $"![good]({good}) ![svg]({BadSvg}) ![page](data:text/html;base64,PGI+) ![text](data:image/png,abc)\n\n[link](data:text/html,x) <a href=\"data:image/png;base64,AA\">raw</a>",
            MarkdownProsePreviewMode.After);

        Assert.Equal([good], System.Text.RegularExpressions.Regex.Matches(html, "src=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
        Assert.DoesNotContain(BadSvg, html);
        Assert.DoesNotContain("href=\"data:", html);
        Assert.Equal(3, html.Split("markdown-img-fallback").Length - 1);
    }

    [Fact]
    public async Task An_SVG_of_the_commit_is_shown_when_it_is_safe()
    {
        var history = new FakeHistory().Put(Commit, "a.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><rect/></svg>");

        Assert.Contains("src=\"data:image/svg+xml;base64,", await RenderAsync(history, Change("x.md"), "", "![p](a.svg)", MarkdownProsePreviewMode.After));
    }

    [Fact]
    public async Task A_document_cannot_name_an_image_as_the_view_does()
    {
        var history = new FakeHistory().Put(Commit, "a.png", Png);
        var token = "gm-image-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Uri(Png))));

        var html = await RenderAsync(history, Change("x.md"), "", $"![p](a.png) src=\"{token}\"", MarkdownProsePreviewMode.After);

        Assert.Equal(2, html.Split(Uri(Png)).Length);
    }

    /// <summary>
    /// The known ways to make HTML that means one thing to the parser that cleans it and another to the one that shows it.
    /// The document on screen must be what the sanitizer wrote: cleaning it once more changes nothing.
    /// </summary>
    [Theory]
    [InlineData("<svg><style><img src=x onerror=alert(1)></style></svg>")]
    [InlineData("<svg></p><style><a id=\"</style><img src=1 onerror=alert(1)>\">")]
    [InlineData("<math><mtext><table><mglyph><style><!--</style><img title=\"--&gt;&lt;img src=1 onerror=alert(1)&gt;\"></style></mglyph></table></mtext></math>")]
    [InlineData("<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\"></noscript>")]
    [InlineData("<template><img src=x onerror=alert(1)><a href=\"javascript:alert(1)\">x</a></template>")]
    [InlineData("<a title=\"</a><img src=x onerror=alert(1)>\" href=\"x.md\"><img src=\"a.png\" alt=\"&quot;><script>alert(1)</script>\"></a>")]
    [InlineData("<img src='data:image/png\" onerror=\"alert(1);base64,AAAA'><img src='data:image/png;base64,AA\" onerror=\"alert(1)'>")]
    [InlineData("<table><td><img src=\"missing.png\" alt=\"<svg/onload=alert(1)>\" title=\"</span><script>\"></table>")]
    public async Task Nothing_is_added_after_the_document_was_cleaned(string html)
    {
        var history = new FakeHistory().Put(Parent, "a.png", OldPng).Put(Commit, "a.png", NewPng);
        foreach (var mode in Enum.GetValues<MarkdownProsePreviewMode>())
        {
            foreach (var (before, after) in new[] { (html, html), (html, "Text"), ("Text", html), (html, "") })
            {
                var shown = await RenderAsync(history, Change("x.md"), before, after, mode);
                Assert.Equal(shown, new Ganss.Xss.HtmlSanitizer(new Ganss.Xss.HtmlSanitizerOptions
                {
                    AllowedTags = Ganss.Xss.HtmlSanitizerDefaults.AllowedTags,
                    AllowedAttributes = new HashSet<string>(Ganss.Xss.HtmlSanitizerDefaults.AllowedAttributes) { "class", "id" },
                    AllowedSchemes = new HashSet<string> { "http", "https", "data" },
                    UriAttributes = Ganss.Xss.HtmlSanitizerDefaults.UriAttributes,
                }).Sanitize(shown));
                Assert.DoesNotMatch("<[^>]*\\son\\w+=", System.Text.RegularExpressions.Regex.Replace(shown, "\"[^\"]*\"", "\"\""));
                Assert.DoesNotContain("<script", shown);
            }
        }
    }
}
