using System.Text.RegularExpressions;
using Jint;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What the browser does when the viewer opens, closes, or shows a large diagram.</summary>
public sealed class ViewerKeysAndLookTests
{
    /// <summary>K-1, step 2. The page hears the key last, at the window, so a diagram that stops it is the only thing that closes.</summary>
    [Theory]
    [InlineData("Escape", "closed used stopped")]
    [InlineData("a", "")]
    public void A_diagram_in_full_size_has_the_Escape_that_closes_it(string key, string expected)
    {
        var script = File.ReadAllText(Path.Combine(ChangesPageFixture.AppSource(), "Components", "GitChanges", "MarkdownDiffViewer.razor.js"));
        var handler = Regex.Match(script, "(?s)function onMermaidLightboxKeydown\\(e\\) \\{.*?\\r?\\n\\}").Value;
        Assert.NotEqual("", handler);
        var engine = new Engine().Execute("var did = []; function closeMermaidLightbox() { did.push('closed'); }" + handler);
        engine.SetValue("key", key);

        engine.Execute("onMermaidLightboxKeydown({ key: key, preventDefault: function () { did.push('used'); }, stopPropagation: function () { did.push('stopped'); } });");

        Assert.Equal(expected.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(), engine.Evaluate("did.join(' ')").AsString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Order());
        Assert.Contains("document.addEventListener('keydown', onMermaidLightboxKeydown, true);", script, StringComparison.Ordinal);
    }

    /// <summary>S-8. The viewer is shown and hidden in one step: nothing that holds the map or the file, and no button of the view, has a transition or an animation.</summary>
    [Fact]
    public void The_change_between_map_and_viewer_has_no_animation()
    {
        var app = ChangesPageFixture.AppSource();
        var css = string.Concat(new[] { "git-changes.css", "branch-activity.css" }.Select(f => File.ReadAllText(Path.Combine(app, "wwwroot", "css", f))));
        var rules = Regex.Matches(Regex.Replace(css, "(?s)/\\*.*?\\*/", ""), "([^{}]+)\\{([^{}]*)\\}")
            .Where(r => Regex.IsMatch(r.Groups[1].Value, "\\.changes-(stage|viewer)")).ToList();
        Assert.Contains(rules, r => r.Groups[1].Value.Trim() == ".changes-stage__file[hidden]" && r.Groups[2].Value.Contains("display: none", StringComparison.Ordinal));
        var scoped = File.ReadAllText(Path.Combine(app, "Components", "Changes", "ChangesViewer.razor.css"));

        Assert.DoesNotContain(rules, r => Regex.IsMatch(r.Groups[2].Value, "transition|animation"));
        Assert.DoesNotMatch("(transition|animation)[a-z-]*\\s*:", scoped);
    }
}
