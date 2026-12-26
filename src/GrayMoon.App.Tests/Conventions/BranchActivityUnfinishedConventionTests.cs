using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Branch Activity is delivered finished (branch-activity, BA-29): no note of work left, no method that only throws, and no control that can never be
/// used or does nothing. The comments are read too, because the notes are there.
/// </summary>
public sealed class BranchActivityUnfinishedConventionTests
{
    private static readonly (string Pattern, RegexOptions Options, string What)[] Forbidden =
    [
        (@"\b(?:TODO|FIXME|HACK|XXX)\b", RegexOptions.None, "a note of work that is left"),
        (@"\bNotImplementedException\b|\bthrow new NotSupportedException\b", RegexOptions.None, "a method that only throws"),
        (@"\bnot (?:yet )?implemented\b|\bnot available yet\b|\bcoming soon\b", RegexOptions.IgnoreCase, "a text about something that is missing"),
        (@"^\s*#if\s+false\b|\bif\s*\(\s*false\s*\)", RegexOptions.Multiline, "code that is switched off"),
        (@"@on\w+\s*=\s*[""'](?:@\()?\s*(?:async\s*)?\(\s*\w*\s*\)\s*=>\s*\{\s*\}", RegexOptions.None, "a control that does nothing"),
    ];

    // The scripts find the buttons they listen to by data-activity (activity-host.js) and data-activity-timeline (BranchActivityTimeline.razor.js).
    private static readonly Regex Control = new(@"<(?:button|input|select|textarea)\b(?:[^>""]|""[^""]*"")*>", RegexOptions.Compiled);
    private static readonly Regex AlwaysDisabled = new(@"\s(?:aria-)?disabled(?:\s*=\s*[""'](?:true|disabled|@\(?true\)?)[""']|(?=[\s/>]))", RegexOptions.Compiled);

    private static List<string> Violations(string path, string text)
    {
        var found = Forbidden.SelectMany(f => Regex.Matches(text, f.Pattern, f.Options).Select(m => (m.Index, Text: $"{m.Value.Trim()}: {f.What}")));
        if (path.EndsWith(".razor", StringComparison.Ordinal))
        {
            var controls = Control.Matches(text);
            found = found
                .Concat(controls.Where(c => AlwaysDisabled.IsMatch(c.Value)).Select(c => (c.Index, Text: $"{c.Value}: a control that is always disabled")))
                .Concat(controls.Where(c => c.Value.StartsWith("<button", StringComparison.Ordinal) && !Regex.IsMatch(c.Value, @"@on\w+|@attributes|\bdata-activity(?:-timeline)?="))
                    .Select(c => (c.Index, Text: $"{c.Value}: a button that nothing listens to")));
        }

        return found.Select(v => $"{path}({ConventionSource.LineOf(text, v.Index)}): {v.Text}").ToList();
    }

    [Fact]
    public void Branch_Activity_has_nothing_unfinished()
    {
        var files = BranchActivitySource.Files();
        var violations = files.SelectMany(f => Violations(f.Path, f.Text)).ToList();
        Assert.True(violations.Count == 0, "Finish this, or take it out:\n" + string.Join('\n', violations));
        Assert.True(files.Where(f => f.Path.EndsWith(".razor", StringComparison.Ordinal)).Sum(f => Control.Count(f.Text)) > 20, "The scan found almost no controls; it is broken.");
    }

    [Theory]
    [InlineData("// TODO: the other view")]
    [InlineData("/* FIXME */")]
    [InlineData("<!-- HACK for the first demo -->")]
    [InlineData("public Task OpenAsync() => throw new NotImplementedException();")]
    [InlineData("<p>Coming soon</p>")]
    [InlineData("#if false\nReal();\n#endif")]
    [InlineData("<button type=\"button\" disabled @onclick=\"OpenAsync\">Open</button>")]
    [InlineData("<button type=\"button\" @onclick=\"OpenAsync\" disabled=\"true\">Open</button>")]
    [InlineData("<button type=\"button\" aria-disabled=\"true\" @onclick=\"OpenAsync\">Open</button>")]
    [InlineData("<button type=\"button\" @onclick=\"() => { }\">Open</button>")]
    [InlineData("<button type=\"button\" class=\"btn\">Open</button>")]
    [InlineData("<button type=\"button\" data-look=\"plain\">Open</button>")]
    public void The_scan_finds_what_is_unfinished(string planted) => Assert.NotEmpty(Violations("planted.razor", planted));

    [Theory]
    [InlineData("<button type=\"button\" title=\"@(IsOpen ? \"Close\" : \"Open\")\" disabled=\"@(_offset == 0)\" @onclick=\"() => OpenAsync(1)\">Open</button>")]
    [InlineData("<button type=\"button\" aria-disabled=\"@(IsBusy ? \"true\" : null)\" @onclick=\"OpenAsync\">Open</button>")]
    [InlineData("catch (Exception ex) when (ex is IOException or NotSupportedException)")]
    [InlineData(".btn[aria-disabled=\"true\"] { opacity: .5; }")]
    public void The_scan_allows_a_control_that_can_be_used(string fine) => Assert.Empty(Violations("planted.razor", fine));
}
