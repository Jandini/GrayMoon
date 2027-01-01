using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.Conventions;
using Jint;

namespace GrayMoon.App.Tests.Documents;

/// <summary>
/// Issue 566: a fenced code block that names a language is syntax highlighted in the Git Changes markdown preview.
/// The browser does it with the highlight.js files vendored under <c>wwwroot/highlight</c>. These tests run those
/// files (the same core and language files, registered the way <c>MarkdownDiffViewer.razor.js</c> registers them)
/// and hold the language set, the aliases and the "never guess" rule; they also hold the server to keeping the
/// language class the browser reads.
/// </summary>
public sealed class MarkdownPreviewHighlightTests
{
    private static readonly string HighlightDirectory = Path.Combine(ConventionSource.AppDirectory, "wwwroot", "highlight");

    private static readonly string ViewerScript = File.ReadAllText(Path.Combine(
        ConventionSource.AppDirectory, "Components", "GitChanges", "MarkdownDiffViewer.razor.js"));

    private static readonly Engine Script = LoadHighlight();
    private static readonly Lock ScriptGate = new();

    private static Engine LoadHighlight()
    {
        var engine = new Engine();
        engine.Execute("var window = globalThis;");
        engine.Execute(File.ReadAllText(Path.Combine(HighlightDirectory, "highlight.min.js")));
        engine.Execute("window.hljs = hljs;");
        foreach (var language in ExtraLanguages())
        {
            engine.Execute(File.ReadAllText(Path.Combine(HighlightDirectory, "languages", language + ".min.js")));
        }

        // The aliases the viewer adds, read from the viewer so the two cannot drift apart.
        engine.Execute("var gmAliases = " + ConstantLiteral("HIGHLIGHT_EXTRA_ALIASES") + ";");
        engine.Execute("""
            for (var name in gmAliases) { hljs.registerAliases(gmAliases[name], { languageName: name }); }
            function gmKnows(language) { return !!hljs.getLanguage(language); }
            function gmHighlight(language, code) { return hljs.highlight(code, { language: language, ignoreIllegals: true }).value; }
            function gmText(html) {
                return html.replace(/<[^>]+>/g, '').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#x27;/g, "'").replace(/&amp;/g, '&');
            }
            """);
        return engine;
    }

    /// <summary>The text of <c>const NAME = ...;</c> in the viewer script (one line).</summary>
    private static string ConstantLiteral(string name)
    {
        var prefix = "const " + name + " = ";
        var line = ViewerScript.Split('\n').Single(l => l.StartsWith(prefix, StringComparison.Ordinal));
        return line[prefix.Length..].TrimEnd('\r', ' ', ';');
    }

    private static string[] ExtraLanguages() =>
        ConstantLiteral("HIGHLIGHT_EXTRA_LANGUAGES").Trim('[', ']')
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(name => name.Trim('\''))
            .ToArray();

    private static bool Knows(string language)
    {
        lock (ScriptGate)
        {
            return Script.Invoke("gmKnows", language).AsBoolean();
        }
    }

    private static string Highlight(string language, string code)
    {
        lock (ScriptGate)
        {
            return Script.Invoke("gmHighlight", language, code).AsString();
        }
    }

    private static string TextOf(string html)
    {
        lock (ScriptGate)
        {
            return Script.Invoke("gmText", html).AsString();
        }
    }

    [Fact]
    public void The_extra_language_files_the_viewer_loads_are_vendored()
    {
        Assert.Equal(["powershell", "fsharp", "dockerfile", "dos"], ExtraLanguages());
        foreach (var language in ExtraLanguages())
        {
            Assert.True(File.Exists(Path.Combine(HighlightDirectory, "languages", language + ".min.js")), language);
        }
        Assert.True(File.Exists(Path.Combine(HighlightDirectory, "LICENSE")));
    }

    // The issue's list: the highlight.js common languages, plus PowerShell, F#, Dockerfile and Batch.
    [Theory]
    [InlineData("csharp")]
    [InlineData("bash")]
    [InlineData("c")]
    [InlineData("cpp")]
    [InlineData("css")]
    [InlineData("diff")]
    [InlineData("go")]
    [InlineData("graphql")]
    [InlineData("xml")]
    [InlineData("ini")]
    [InlineData("java")]
    [InlineData("javascript")]
    [InlineData("json")]
    [InlineData("kotlin")]
    [InlineData("less")]
    [InlineData("lua")]
    [InlineData("makefile")]
    [InlineData("markdown")]
    [InlineData("objectivec")]
    [InlineData("perl")]
    [InlineData("php")]
    [InlineData("plaintext")]
    [InlineData("python")]
    [InlineData("r")]
    [InlineData("ruby")]
    [InlineData("rust")]
    [InlineData("scss")]
    [InlineData("shell")]
    [InlineData("sql")]
    [InlineData("swift")]
    [InlineData("typescript")]
    [InlineData("vbnet")]
    [InlineData("wasm")]
    [InlineData("yaml")]
    [InlineData("powershell")]
    [InlineData("fsharp")]
    [InlineData("dockerfile")]
    [InlineData("dos")]
    public void Every_language_of_the_set_is_available(string language)
    {
        Assert.True(Knows(language));
    }

    [Theory]
    [InlineData("cs")]
    [InlineData("c#")]
    [InlineData("CSharp")]
    [InlineData("sh")]
    [InlineData("zsh")]
    [InlineData("c++")]
    [InlineData("h")]
    [InlineData("patch")]
    [InlineData("golang")]
    [InlineData("gql")]
    [InlineData("html")]
    [InlineData("svg")]
    [InlineData("toml")]
    [InlineData("js")]
    [InlineData("jsx")]
    [InlineData("kt")]
    [InlineData("mk")]
    [InlineData("md")]
    [InlineData("objc")]
    [InlineData("pl")]
    [InlineData("text")]
    [InlineData("txt")]
    [InlineData("py")]
    [InlineData("rb")]
    [InlineData("rs")]
    [InlineData("console")]
    [InlineData("ts")]
    [InlineData("tsx")]
    [InlineData("vb")]
    [InlineData("yml")]
    [InlineData("ps1")]
    [InlineData("pwsh")]
    [InlineData("fs")]
    [InlineData("f#")]
    [InlineData("docker")]
    [InlineData("bat")]
    [InlineData("cmd")]
    [InlineData("batch")]
    public void The_usual_aliases_are_accepted(string alias)
    {
        Assert.True(Knows(alias));
    }

    [Theory]
    [InlineData("")]
    [InlineData("mermaid")]
    [InlineData("brainfuck")]
    [InlineData("not-a-language")]
    public void A_language_outside_the_set_is_not_known(string language)
    {
        Assert.False(Knows(language));
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("cs")]
    [InlineData("c#")]
    public void CSharp_is_colored_under_each_of_its_names(string language)
    {
        const string code = "public sealed class Greeter\n{\n    // says hello\n    public string Hello(int count) => \"hi\" + count + 42;\n}";

        var html = Highlight(language, code);

        Assert.Contains("<span class=\"hljs-keyword\">public</span>", html);
        Assert.Contains("<span class=\"hljs-keyword\">class</span>", html);
        Assert.Contains("<span class=\"hljs-comment\">// says hello</span>", html);
        Assert.Contains("<span class=\"hljs-string\">&quot;hi&quot;</span>", html);
        Assert.Contains("<span class=\"hljs-number\">42</span>", html);
    }

    [Theory]
    [InlineData("powershell", "Get-ChildItem -Path $env:TEMP | Where-Object { $_.Length -gt 10 } # big files")]
    [InlineData("fsharp", "let add x y = x + y // sum\nprintfn \"%d\" (add 1 2)")]
    [InlineData("dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:10.0\nRUN echo \"hi\"\n# done")]
    [InlineData("batch", "@echo off\nREM build\nset NAME=value\nif exist out.txt del out.txt")]
    [InlineData("json", "{ \"name\": \"GrayMoon\", \"count\": 3, \"on\": true }")]
    [InlineData("yaml", "name: build\non:\n  push:\n    branches: [main] # default")]
    [InlineData("sql", "SELECT Id, Name FROM Workspaces WHERE Id = 1 -- one")]
    [InlineData("typescript", "export const sum = (a: number, b: number): number => a + b; // add")]
    [InlineData("python", "def greet(name: str) -> str:\n    return f\"hi {name}\"  # greet")]
    [InlineData("bash", "#!/usr/bin/env bash\nfor f in *.md; do echo \"$f\"; done")]
    [InlineData("xml", "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- c --><PropertyGroup /></Project>")]
    [InlineData("diff", "--- a/file\n+++ b/file\n@@ -1 +1 @@\n-old\n+new")]
    public void Highlighting_adds_token_classes_and_never_changes_the_text(string language, string code)
    {
        var html = Highlight(language, code);

        Assert.Contains("<span class=\"hljs-", html);
        // Copy and Find read the text of the block, so it must be exactly the fence content.
        Assert.Equal(code, TextOf(html));
        // The sanitizer drops style on the server and the colors are classes; the highlighter must not need style either.
        Assert.DoesNotContain("style=", html);
    }

    [Fact]
    public void Code_that_looks_like_markup_is_escaped_not_injected()
    {
        var html = Highlight("javascript", "const a = '<img src=x onerror=alert(1)>'; // </code><script>x()</script>");

        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("</code>", html);
    }

    [Fact]
    public void Plaintext_is_left_without_tokens()
    {
        Assert.Equal("public class A { }", Highlight("plaintext", "public class A { }"));
    }

    [Fact]
    public void The_viewer_never_guesses_a_language()
    {
        Assert.DoesNotContain("highlightAuto", ViewerScript);
        Assert.DoesNotContain("highlightAll", ViewerScript);
        Assert.DoesNotContain("highlightElement", ViewerScript);

        var highlight = ViewerFunction("highlightCodeIn");
        // Only a fence with a language class is a candidate, and only a language highlight.js knows is colored.
        Assert.Contains("const language = fenceLanguage(code);", highlight);
        Assert.Contains("if (language && ", highlight);
        Assert.Contains("!hljs.getLanguage(language)", highlight);
        Assert.Contains("hljs.highlight(code.textContent ?? '', { language, ignoreIllegals: true })", highlight);
        // Mermaid fences are diagrams.
        Assert.Contains("'pre:not(.mermaid) > code'", highlight);
    }

    [Fact]
    public void Every_new_document_is_highlighted_before_find_is_refreshed()
    {
        var setHtml = ViewerFunction("setHtml");
        var highlight = setHtml.IndexOf("highlightCodeIn(entry.el)", StringComparison.Ordinal);
        var find = setHtml.LastIndexOf("refreshFindAfterContent(entry);", StringComparison.Ordinal);

        Assert.True(highlight >= 0);
        Assert.True(find > highlight);
    }

    [Theory]
    [InlineData(MarkdownProsePreviewMode.Changes)]
    [InlineData(MarkdownProsePreviewMode.Before)]
    [InlineData(MarkdownProsePreviewMode.After)]
    public void The_server_keeps_the_language_class_in_every_preview_mode(MarkdownProsePreviewMode mode)
    {
        const string before = "# Title\n\n```csharp\nvar a = 1;\n```\n\n```c#\nvar c = 3;\n```\n\n```\nplain\n```\n";
        const string after = "# Title\n\n```csharp\nvar a = 2;\n```\n\n```c#\nvar c = 3;\n```\n\n```\nplain\n```\n";

        var result = new MarkdownProseDiffService().Render(before, after, mode);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("<pre><code class=\"language-csharp\">", result.Html);
        Assert.Contains("<pre><code class=\"language-c#\">", result.Html);
        // A fence without a language has no class, so the browser leaves it plain.
        Assert.Contains("<pre><code>plain", result.Html);
        // The highlighter runs in the browser; the server sends no token markup and no style.
        Assert.DoesNotContain("hljs", result.Html);
        Assert.DoesNotContain("style=", result.Html);
    }

    [Fact]
    public void A_mermaid_fence_is_still_a_diagram_not_a_code_block()
    {
        var result = new MarkdownProseDiffService().Render(null, "```mermaid\ngraph TD; A-->B;\n```\n", MarkdownProsePreviewMode.After);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("<pre class=\"mermaid\">", result.Html);
        Assert.DoesNotContain("language-mermaid", result.Html);
    }

    [Fact]
    public void Token_colors_are_classes_in_the_preview_stylesheet()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "git-changes.css"));

        foreach (var token in new[] { "keyword", "string", "number", "comment", "title", "type", "built_in", "attr", "variable", "meta", "literal", "addition", "deletion" })
        {
            Assert.Contains(".markdown-body .hljs-" + token, css);
        }
    }

    private static string ViewerFunction(string name)
    {
        var start = ViewerScript.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected function {name} in the preview script.");
        var end = ViewerScript.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
        var export = ViewerScript.IndexOf("\nexport ", start + 1, StringComparison.Ordinal);
        if (export >= 0 && (end < 0 || export < end))
            end = export;
        return end < 0 ? ViewerScript[start..] : ViewerScript[start..end];
    }
}
