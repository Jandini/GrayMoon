using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Jint;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The details, the outline and the search results of Branch Activity: honest words for every state, and text from Git only as text.</summary>
public sealed class BranchActivityPanelTests
{
    private static readonly WorkspaceFeatureContextId Context = new(5);
    private static readonly BranchActivityTimelineStatus Live = new() { State = BranchActivityPlaybackState.Live, StepCount = 3, AtStart = false, AtEnd = true };
    private static readonly BranchActivityTimelineStatus Earlier = new() { State = BranchActivityPlaybackState.Paused, StepCount = 3, AtStart = false, AtEnd = false };
    private static readonly BranchActivityCommit Moment = new() { Position = 2, RepositoryId = 1, Repository = "api", Sha = "0123456789", Subject = "<img src=x>", Author = "Claude", When = "today", FileCount = 2 };
    private static readonly BranchActivitySelection File = new() { Kind = BranchActivityNodeKind.File, RepositoryId = 1, Repository = "api", Path = "src/a.cs", Title = "src/a.cs", Net = 2, Sign = 1, ChangeCount = 4 };
    private static readonly BranchActivityRepositoryInfo Info = new() { RepositoryId = 1, Name = "api", State = "Ready", Coverage = "Complete", CommitsShown = 2, CommitCount = 3 };
    private static readonly CodeSymbol Symbol = new() { Name = "Run", Kind = "method", Path = "api/src/a.cs", Line = 7 };

    private static async Task<string> InspectAsync(MapFixture fixture, BranchActivityReport report, BranchActivityMonitoring? monitoring = null, EventCallback<int> refresh = default)
    {
        await fixture.Page.RenderAsync<BranchActivityInspector>(new()
        {
            ["Report"] = report, ["Script"] = fixture.Script, ["Monitoring"] = monitoring, ["OnRefresh"] = refresh,
        });
        return await fixture.Page.HtmlAsync();
    }

    private static BranchActivityReport Report(BranchActivityRepositoryInfo about, BranchActivityTimelineStatus? playback = null) => new()
    {
        Phase = BranchActivityPhase.Open, StepCount = 3, RepositoryCount = 1, Playback = playback ?? Live, IsNow = playback is null, Moment = Moment,
        Selection = new() { Kind = BranchActivityNodeKind.Repository, RepositoryId = 1, Repository = about.Name, Title = about.Name, About = about },
    };

    [Fact]
    public async Task A_commit_has_its_git_author_and_nothing_is_said_about_who_that_is()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("files", _ => new BranchActivityPart<BranchActivityFile>(1, [new("src/b.cs", "src/b.cs", 4, 2, "src/old.cs")]));

        var html = await InspectAsync(fixture, new() { StepCount = 3, Moment = Moment });

        Assert.Matches("<dt>Git author</dt>\\s*<dd><bdi>Claude</bdi></dd>", html);
        Assert.DoesNotMatch("(?i)\\bagent|\\bAI\\b", html);
        Assert.Contains("2 files", html);
        Assert.Matches("<span class=\"branch-activity-panel__below\">from <span class=\"file-path\"[^>]*>.*?old\\.cs</bdi></span></span>\\s*</span>\\s*<span class=\"git-changes-tree__status git-changes-tree__status--renamed\"[^>]*aria-label=\"Renamed\"", html);
        Assert.DoesNotContain("Review", html);
    }

    /// <summary>As the icon in the list: it opens the file, and that of the open file leads to the map. The name only says which file is meant.</summary>
    [Fact]
    public async Task The_icon_of_a_file_changes_between_the_map_and_the_file()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("files", _ => new BranchActivityPart<BranchActivityFile>(2, [new("src/a.cs", "src/a.cs", 2, 2, null), new("src/b.cs", "src/b.cs", 2, 2, null)]));
        var clicks = new List<BranchActivityFileClick>();

        foreach (var open in new (int, string)?[] { null, (1, "src/a.cs") })
        {
            await fixture.Page.RenderAsync<BranchActivityInspector>(new()
            {
                ["Report"] = new BranchActivityReport { StepCount = 3, Moment = Moment }, ["Script"] = fixture.Script, ["OpenFile"] = open,
                ["OnFile"] = EventCallback.Factory.Create<BranchActivityFileClick>(new object(), clicks.Add),
            });
            Assert.Contains("aria-label=\"Open: src/b.cs\"", await fixture.Page.HtmlAsync());
            await fixture.Page.ClickLabelledAsync(open is null ? "Open: src/a.cs" : "Show on the map: src/a.cs");
        }

        fixture.Browser.Answer("files", _ => new BranchActivityPart<BranchActivityFile>(1, [new("src/a.cs", "src/a.cs", 2, 2, null)]));
        await fixture.Page.RenderAsync<BranchActivityInspector>(new()
        {
            ["Report"] = new BranchActivityReport { StepCount = 3, Moment = Moment with { Sha = "other" } }, ["Script"] = fixture.Script,
            ["OnFile"] = EventCallback.Factory.Create<BranchActivityFileClick>(new object(), clicks.Add),
        });
        await fixture.Page.ClickWhereAsync(a => a.GetValueOrDefault("class") as string == "branch-activity-panel__item");
        Assert.Equal([new(1, "src/a.cs", true), new(1, "src/a.cs", true), new(1, "src/a.cs", false)], clicks);
        Assert.Empty(fixture.Browser.Commands.Where(c => c.StartsWith("select", StringComparison.Ordinal))); // the page decides what a click does
    }

    [Fact]
    public async Task The_details_say_when_a_map_is_too_large_to_remember()
    {
        await using var fixture = await MapFixture.CreateAsync();
        Assert.Contains("After a reload, the files of 2 repositories can be at other places.", await InspectAsync(fixture, new() { StepCount = 3, ForgottenPlaces = 2 }));
        Assert.DoesNotContain("too large to remember", await InspectAsync(fixture, new() { StepCount = 3 }));
    }

    /// <summary>The report has the newest commit at Now too, and Now is no commit.</summary>
    [Fact]
    public async Task Before_the_first_commit_the_details_are_of_the_start()
    {
        await using var fixture = await MapFixture.CreateAsync();
        Assert.Contains("Git author", await InspectAsync(fixture, new() { StepCount = 3, Moment = Moment }));
        var html = await InspectAsync(fixture, new() { StepCount = 3 });
        Assert.Matches("<h3[^>]*>Start of the branch</h3>", html);
        Assert.DoesNotContain("Git author", html);
    }

    [Fact]
    public void Text_from_git_is_never_markup()
    {
        // The renderer of the tests decodes the HTML, so the rule is held where it can be broken.
        var offenders = Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity")).Concat(Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components", "Changes")))
            .Where(f => Regex.IsMatch(System.IO.File.ReadAllText(f), "MarkupString|AddMarkupContent|innerHTML|insertAdjacentHTML|outerHTML")).Select(Path.GetFileName);
        Assert.Empty(offenders);
        Assert.DoesNotMatch("innerHTML|insertAdjacentHTML|outerHTML|document\\.write", System.IO.File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-host.js")));
    }

    public static TheoryData<BranchActivityRepositoryInfo, BranchActivityMonitoring, string[]> Repositories => new()
    {
        { Info with { Coverage = "Shallow", Reason = "The clone has 50 commits." }, BranchActivityMonitoring.Active, ["Shallow clone", "The clone has 50 commits."] },
        { Info with { Coverage = "InParent" }, BranchActivityMonitoring.Active, ["in the parent branch already"] },
        { Info with { Coverage = "ParentMissing" }, BranchActivityMonitoring.Active, ["parent branch was not found"] },
        { Info with { Coverage = "Detached" }, BranchActivityMonitoring.Active, ["No branch is checked out"] },
        { Info with { Coverage = "Unavailable", Reason = "Branch Activity needs Git 2.31 or newer" }, BranchActivityMonitoring.Active, ["Not available on this computer", "needs Git 2.31"] },
        { Info with { State = "Failed", Error = "Access denied." }, BranchActivityMonitoring.Active, ["Could not be read", "Access denied.", "Refresh"] },
        { Info with { State = "Stale" }, BranchActivityMonitoring.Paused, ["As it was last read", "creating or removing these folders"] },
        { Info with { State = "Stale" }, BranchActivityMonitoring.WorkerAway, ["As it was last read", "read again when"] },
        { Info with { State = "Missing", Coverage = null }, BranchActivityMonitoring.Active, ["Not read yet"] },
        { Info with { Policy = "ParentBranch", ParentRef = "origin/main", IsParentDetected = true }, BranchActivityMonitoring.Active, ["Since origin/main, the default branch", "2 of 3"] },
        { Info with { State = "Brand new", Coverage = "Unheard of" }, BranchActivityMonitoring.Active, ["Brand new", "Unheard of"] },
    };

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task A_repository_says_how_much_of_it_is_known_and_why(BranchActivityRepositoryInfo about, BranchActivityMonitoring monitoring, string[] texts)
    {
        await using var fixture = await MapFixture.CreateAsync();
        var html = await InspectAsync(fixture, Report(about), monitoring);
        Assert.All(texts, text => Assert.Contains(text, html, StringComparison.Ordinal));
    }

    /// <summary>The coverage is the one of an earlier version, or of an earlier read.</summary>
    [Fact]
    public async Task A_failed_read_is_not_said_to_be_unavailable_too()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var html = await InspectAsync(fixture, Report(Info with { State = "Failed", Coverage = "Unavailable", Error = "Git cannot open this repository." }), BranchActivityMonitoring.Active);
        Assert.Contains("Could not be read", html);
        Assert.Contains("Git cannot open this repository.", html);
        Assert.DoesNotContain("Not available on this computer", html);
    }

    [Fact]
    public async Task Every_value_of_the_history_has_words()
    {
        foreach (var coverage in Enum.GetNames<GitHistoryCoverage>())
            Assert.NotEqual(coverage, BranchActivityText.Coverage(coverage));
        foreach (var state in new[] { "Missing", "Loading", "Ready", "Stale", "Deferred", "Failed" })
            Assert.NotEqual(state, BranchActivityText.State(state));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Edits_are_mentioned_only_now_and_an_unknown_number_is_said()
    {
        await using var now = await MapFixture.CreateAsync();
        Assert.Matches("Not committed</dt>\\s*<dd><bdi>3 files", await InspectAsync(now, Report(Info with { IsLive = true, PendingCount = 3 })));
        await using var unknown = await MapFixture.CreateAsync();
        Assert.Matches("Not committed</dt>\\s*<dd><bdi>Status unknown", await InspectAsync(unknown, Report(Info with { IsLive = true })));
        await using var earlier = await MapFixture.CreateAsync();
        Assert.DoesNotContain("Not committed", await InspectAsync(earlier, Report(Info with { PendingCount = 3 }, Earlier)));
    }

    // Files that are not committed.

    private static readonly BranchActivityUncommittedFile NewFile = new(1, "api", "src/new.cs", "src/new.cs", "A", null, false, true, false, true);

    [Fact]
    public async Task The_overview_lists_what_is_not_committed_in_all_repositories()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(3,
        [
            NewFile,
            new(1, "api", "src/b.cs", "src/b.cs", "R", "src/old.cs", true, true, false, true),
            new(2, "web", "c.ts", "c.ts", "M", null, false, true, true, false),
        ]));
        BranchActivityReport About(BranchActivityUncommittedOverview? uncommitted) => new() { RepositoryCount = 4, OutlineVersion = "1", Overview = new() { Uncommitted = uncommitted } };
        var html = await InspectAsync(fixture, About(new(2003, [new(3, "lib", 2000)], [new(4, "tools", null)])));

        Assert.Equal("uncommitted(0, 0, 50, \"\")", Assert.Single(fixture.Browser.Commands));
        Assert.Matches("</i>\\s*2,003 uncommitted files\\s*</summary>", html);
        // The file, its repository, the letter with its word; what is staged is said, and a rename says from where.
        Assert.Matches("new\\.cs</bdi></span>\\s*</span>\\s*<span class=\"branch-activity-panel__detail\"><bdi>api</bdi></span>\\s*<span class=\"git-changes-tree__status git-changes-tree__status--added\" role=\"img\" aria-label=\"Added\"", html);
        Assert.Matches("from <span class=\"file-path\"[^>]*>.*?old\\.cs</bdi></span>", html);
        Assert.Contains("Staged in part", html);
        Assert.Matches("git-changes-tree__status--conflict\" role=\"img\" aria-label=\"Conflict\"[^>]*>U</span>", html);
        // What the map does not hold cannot be pressed.
        Assert.Matches("<div class=\"branch-activity-panel__entry\"[^>]*>(?:(?!</div>).)*c\\.ts", Regex.Replace(html, "\\s+", " "));
        Assert.Contains("1 repository has too many to list", html);
        Assert.Contains("1 repository with an unknown status", html);
        Assert.Contains("<bdi>tools</bdi>", html);

        fixture.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(1, [NewFile]));
        await ShowAsync(fixture, About(new(1, [], [])) with { OutlineVersion = "2" });
        await fixture.Page.ClickWhereAsync(attributes => attributes.GetValueOrDefault("class") as string == "branch-activity-panel__item");
        Assert.Equal("select(1, \"src/new.cs\")", fixture.Browser.Commands[^1]);

        // At an earlier moment, and when there is nothing: no word about it.
        await ShowAsync(fixture, About(null));
        Assert.DoesNotMatch("uncommitted|unknown status", await fixture.Page.HtmlAsync());
        await ShowAsync(fixture, About(new(0, [], [])));
        Assert.DoesNotMatch("uncommitted|unknown status", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task A_folder_lists_its_uncommitted_files_and_another_version_reads_them_again()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(1, [NewFile]));
        BranchActivityReport About(string version, BranchActivityUncommitted? uncommitted) => new()
        {
            StepCount = 3, OutlineVersion = version, Playback = Live, IsNow = true,
            Selection = new() { Kind = BranchActivityNodeKind.Folder, RepositoryId = 1, Repository = "api", Path = "src", Title = "src", Uncommitted = uncommitted },
        };
        var html = await InspectAsync(fixture, About("1", new(1, "Known")));
        Assert.Contains("uncommitted(1, 0, 50, \"src\")", fixture.Browser.Commands);
        Assert.Matches("</i>\\s*1 uncommitted file\\s*</summary>", html);
        Assert.DoesNotContain("status is unknown", html);

        await ShowAsync(fixture, About("2", new(1, "Unknown")));
        Assert.Equal(2, fixture.Browser.Count("uncommitted"));
        Assert.Contains("The status is unknown at the moment. This was the last one.", await fixture.Page.HtmlAsync());
        await ShowAsync(fixture, About("3", new(2000, "TooMany")));
        Assert.Contains("2,000 uncommitted files, too many to list them here.", await fixture.Page.HtmlAsync());
        await ShowAsync(fixture, About("4", null));
        Assert.DoesNotContain("uncommitted file", await fixture.Page.HtmlAsync());
        // Nothing here changes the work of the person.
        Assert.DoesNotMatch("(?i)\\b(un)?stage\\b|discard", html);
    }

    [Fact]
    public async Task Without_a_list_of_the_files_it_does_not_say_that_they_are_being_read()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(0, []));
        BranchActivityReport About(string version, BranchActivityUncommittedOverview uncommitted) => new() { StepCount = 3, OutlineVersion = version, Playback = Live, IsNow = true, RepositoryCount = 2, Overview = new() { Uncommitted = uncommitted } };
        var html = await InspectAsync(fixture, About("1", new(2003, [new(1, "api", 2000)], [new(2, "web", 3)])));
        Assert.Contains("There is no list of these files: too many, or an unknown status.", html);
        Assert.DoesNotContain("being read", html);
        await ShowAsync(fixture, About("2", new(2005, [new(1, "api", 2000)], [new(2, "web", 3)])));
        Assert.Contains("The files are being read.", await fixture.Page.HtmlAsync());

        await using var unknown = await MapFixture.CreateAsync();
        unknown.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(0, []));
        html = await InspectAsync(unknown, new() { StepCount = 3, OutlineVersion = "1", Playback = Live, IsNow = true, Selection = new() { Kind = BranchActivityNodeKind.Repository, RepositoryId = 1, Repository = "api", Title = "api", Uncommitted = new(3, "Unknown") } });
        Assert.Contains("There is no list of these files.", html);
        Assert.DoesNotContain("being read", html);
    }

    [Fact]
    public async Task A_file_that_is_not_on_the_map_says_why_also_to_a_screen_reader()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(1, [NewFile with { IsOnMap = false }]));
        var html = await InspectAsync(fixture, new() { StepCount = 3, OutlineVersion = "1", Playback = Live, IsNow = true, RepositoryCount = 1, Overview = new() { Uncommitted = new(1, [], []) } });
        Assert.Matches("<span class=\"visually-hidden\"[^>]*>There are more new files in this folder than the map shows</span>", html);
    }

    [Fact]
    public async Task A_file_that_was_not_there_says_only_that()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var html = await InspectAsync(fixture, new() { StepCount = 3, Playback = Live with { AtEnd = false }, Selection = File with { IsThere = false } });
        Assert.Contains("This file was not there at this moment.", html);
        Assert.DoesNotContain("Commits up to this moment", html);
        Assert.Contains("Clear the selection", html);
        Assert.DoesNotMatch("role=\"status\"[^>]*>This file", html); // it would be read aloud again and again

        await using var paused = await MapFixture.CreateAsync();
        html = await InspectAsync(paused, new() { StepCount = 3, Playback = Live with { State = BranchActivityPlaybackState.Paused, IsPlaying = false, AtEnd = true }, Selection = File with { IsThere = false, IsShownAtNow = true } });
        Assert.Contains("Uncommitted. Shown at Now.", html);
        Assert.DoesNotContain("was not there", html);
    }

    [Fact]
    public async Task A_file_says_what_is_not_committed_in_it()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var html = await InspectAsync(fixture, new() { StepCount = 3, Playback = Live, IsNow = true, Selection = File with { Net = 0, Sign = 0, UncommittedFile = NewFile } });
        Assert.Matches("<dt>Not committed</dt>\\s*<dd><span class=\"git-changes-tree__status--added\"[^>]*>A</span>dded</dd>", html);

        await using var renamed = await MapFixture.CreateAsync();
        html = await InspectAsync(renamed, new() { StepCount = 3, Playback = Live, IsNow = true, Selection = File with { UncommittedFile = NewFile with { Kind = "R", From = "src/old.cs", IsStaged = true, IsChanged = false } } });
        Assert.Matches("<dt>Not committed</dt>\\s*<dd><span class=\"git-changes-tree__status--renamed\"[^>]*>R</span>enamed, staged", html);
        Assert.Matches("from <span class=\"file-path\"[^>]*>.*?old\\.cs", html);
    }

    [Fact]
    public async Task A_failed_repository_offers_refresh()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var refreshed = new List<int>();
        await InspectAsync(fixture, Report(Info with { State = "Failed" }), refresh: EventCallback.Factory.Create<int>(refreshed, refreshed.Add));
        await fixture.ClickAsync("Refresh");
        Assert.Equal([1], refreshed);
    }

    /// <summary>The map has what the branch touched, and nothing brings anything else.</summary>
    [Theory]
    [InlineData(BranchActivityNodeKind.Repository, "", false, "")]
    [InlineData(BranchActivityNodeKind.Folder, "src", false, "")]
    [InlineData(BranchActivityNodeKind.Folder, "src", true, "Release position")]
    public async Task The_details_offer_only_to_let_a_moved_place_go(BranchActivityNodeKind kind, string path, bool isPinned, string expected)
    {
        await using var fixture = await MapFixture.CreateAsync();
        var html = await InspectAsync(fixture, Report(Info) with { Selection = new() { Kind = kind, RepositoryId = 1, Repository = "api", Path = path, Title = "x", IsPinned = isPinned, About = path == "" ? Info : null } });
        var actions = Regex.Matches(html, "<button[^>]*btn-outline-secondary[^>]*>([^<]*)</button>").Select(m => m.Groups[1].Value.Trim());
        Assert.Equal(expected, string.Join(", ", actions));
        Assert.Equal(isPinned, html.Contains("branch-activity-panel__actions", StringComparison.Ordinal));
        Assert.DoesNotContain("untouched", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_overview_names_what_the_map_cannot_say()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var html = await InspectAsync(fixture, new()
        {
            StepCount = 3, RepositoryCount = 4, Moment = Moment,
            Overview = new() { Totals = [0, 1, 0, 1200, 0, 3], Notes = [Info with { Coverage = "Shallow" }], Unnamed = [new(3, "tiny")], Overlaps = [["left", "right"]] },
        });

        Assert.Contains("Shallow clone", html);
        Assert.Contains("<bdi>tiny</bdi>", html);
        Assert.Contains("<bdi>left</bdi> and <bdi>right</bdi> cover each other", html);
        // The legend and the numbers have a shape and a word for every state, not only a color.
        for (var net = 1; net < BranchActivityText.Nets.Count; net++)
            Assert.Matches($"aria-hidden=\"true\" title=\"{BranchActivityText.Nets[net]}\"", html); // the legend
        // The totals: the letter of the lists, then the number. The words are read once, and a pointer sees them. A state without files is left out.
        var totals = Regex.Matches(html, "<span class=\"branch-activity-panel__total\" role=\"img\" aria-label=\"([^\"]+)\" title=\"([^\"]+)\"[^>]*>(.*?\\d)</span>", RegexOptions.Singleline);
        Assert.Equal(["1 added", "1,200 deleted", "3 added and removed again"], totals.Select(m => m.Groups[1].Value));
        Assert.All(totals, m => Assert.Equal(m.Groups[1].Value, m.Groups[2].Value));
        Assert.Equal(["A 1", "D 1,200", "X 3"], totals.Select(m => Regex.Replace(Regex.Replace(m.Groups[3].Value, "<[^>]*>", ""), "\\s+", " ").Trim()));
        Assert.Matches("git-changes-tree__status git-changes-tree__status--deleted\"[^>]*>D</span> 1,200", html);
        Assert.Matches("git-changes-tree__status branch-activity-letter--quiet\"[^>]*>X</span> 3", html);
    }

    [Fact]
    public async Task Repositories_without_commits_are_one_closed_line_that_opens_to_their_names()
    {
        await using var fixture = await MapFixture.CreateAsync();
        BranchActivityReport About(params BranchActivityQuietRepository[] quiet) => new() { RepositoryCount = 32, Overview = new() { Notes = [Info with { Coverage = "Shallow" }], WithoutCommits = quiet } };
        var html = await InspectAsync(fixture, About(new(7, "seven", null), new(8, "eight", 0), new(9, "nine", 3)));
        Assert.Matches("<details class=\"branch-activity-panel__more\"><summary[^>]*><i class=\"bi bi-chevron-right [^>]*aria-hidden=\"true\"></i>\\s*3 repositories without commits\\s*</summary>", Regex.Replace(html, ">\\s+<", "><"));
        Assert.Contains("<bdi>seven</bdi>", html);
        Assert.Matches("<bdi>nine</bdi></span>\\s*<span class=\"branch-activity-panel__kind\">3 uncommitted</span>", html);
        Assert.Single(Regex.Matches(html, "uncommitted")); // nothing about none, and nothing about what is not known
        // The note about the shallow clone is the only one with facts.
        Assert.Single(Regex.Matches(html, "<dt>History</dt>"));
        await fixture.ClickAsync("seven");
        Assert.Equal("select(7, \"\")", fixture.Browser.Commands[^1]);

        await ShowAsync(fixture, About(new BranchActivityQuietRepository(7, "seven", null)));
        Assert.Contains("1 repository without commits", await fixture.Page.HtmlAsync());
        await ShowAsync(fixture, About());
        Assert.DoesNotContain("without commits", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task Merged_commits_are_read_on_request_and_one_of_them_can_be_listed()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("sideCommits", args => (bool)args[2]!
            ? new BranchActivitySideCommits("", false, [new("s1", "One", "Eve", "", 2, false, false), new("s2", "Two", "Eve", "", 0, false, true)])
            : new BranchActivitySideCommits("GrayMoon did not answer.", true, []));
        await InspectAsync(fixture, new() { StepCount = 3, Moment = Moment with { IsMerge = true, SideCount = 2 } });

        Assert.Equal(0, fixture.Browser.Count("sideCommits"));
        await fixture.Page.ClickAsync("2 merged commits");
        Assert.Contains("GrayMoon did not answer.", await fixture.Page.HtmlAsync());
        await fixture.Page.ClickAsync("Try again");
        var html = await fixture.Page.HtmlAsync();
        Assert.Matches("title=\"This clone does not have what it changed\"[^>]*disabled", html);
        Assert.Contains("2 files", html);

        // Its files are in the list of the page then, and the map stays at the merge.
        Assert.Matches("title=\"List the files of this commit\"[^>]*aria-pressed=\"false\"", html);
        await fixture.ClickAsync("One Eve, 2 files s1");
        Assert.Equal("showSideCommit(1, \"s1\")", fixture.Browser.Commands[^1]);
        await ShowAsync(fixture, new() { StepCount = 3, Moment = Moment with { IsMerge = true, SideCount = 2 }, Stop = new(false, false, false, new() { RepositoryId = 1, Sha = "s1" }) });
        html = await fixture.Page.HtmlAsync();
        Assert.Matches("branch-activity-panel__item--current\"[^>]*title=\"Back to the files of the merge\"[^>]*aria-pressed=\"true\"", html);
        Assert.Single(Regex.Matches(html, "aria-pressed=\"true\""));
    }

    [Fact]
    public async Task Merged_commits_belong_to_one_repository_and_one_commit()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("sideCommits", _ => new BranchActivitySideCommits("", false, [new("s1", "One", "Eve", "", 2, false, false)]));
        var merge = Moment with { IsMerge = true, SideCount = 1 };
        await InspectAsync(fixture, new() { StepCount = 3, Moment = merge });
        await fixture.Page.ClickAsync("1 merged commit");
        Assert.Contains("<bdi>One</bdi>", await fixture.Page.HtmlAsync());

        // Two repositories can have the same commit.
        await ShowAsync(fixture, new() { StepCount = 3, Moment = merge with { RepositoryId = 2, Repository = "web" } });
        Assert.DoesNotContain("<bdi>One</bdi>", await fixture.Page.HtmlAsync());
    }

    /// <summary>The next report, for the inspector that is there.</summary>
    private static Task ShowAsync(MapFixture fixture, BranchActivityReport report)
    {
        var inspector = Assert.Single(fixture.Components.Created.OfType<BranchActivityInspector>());
        return fixture.OnPageAsync(() => inspector.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Report"] = report, ["Script"] = fixture.Script })));
    }

    /// <summary>The letters before each text, in order, with the class of their color.</summary>
    private static List<string> Letters(string html, string after) => Regex.Matches(html[html.IndexOf(after, StringComparison.Ordinal)..], "<span class=\"git-changes-tree__status ([^\"]+)\" [^>]*>((?:[^<]|<span[^>]*>[AD+]</span>)+)</span>").Select(m => Regex.Replace(m.Groups[2].Value, "<[^>]*>", "") + " " + m.Groups[1].Value).ToList();

    /// <summary>In the details the state is a word, and its first letter has the color that the letter alone has in the lists.</summary>
    [Theory]
    [InlineData(1, 0, "[added:A]dded")]
    [InlineData(2, 0, "[modified:M]odified")]
    [InlineData(3, 0, "[deleted:D]eleted")]
    [InlineData(2, 1, "[modified:M]odified, [renamed:r]enamed")]
    [InlineData(1, 2, "[added:A]dded, [modified:c]opied")]
    [InlineData(2, 3, "[modified:M]odified, [modified:t]ype changed")]
    [InlineData(4, 0, "[none:S]ame as at the start again")]
    [InlineData(5, 0, "[none:A]dded and removed again")]
    public async Task The_word_of_a_state_begins_with_the_color_of_its_letter(int net, int origin, string expected)
    {
        await using var fixture = await MapFixture.CreateAsync();
        await fixture.Page.RenderAsync<BranchActivityWord>(new() { ["Net"] = net, ["Origin"] = origin });
        var html = Regex.Replace(await fixture.Page.HtmlAsync(), "<!--.*?-->", "");
        var word = Regex.Replace(html, "<span(?: class=\"(?:git-changes-tree__status--)?([^\"]*)\")?[^>]*>([^<]*)</span>", m => $"[{(m.Groups[1].Length > 0 ? m.Groups[1].Value : "none")}:{m.Groups[2].Value}]");

        Assert.Equal(expected, Regex.Replace(word, "\\s+", " ").Trim());
    }

    [Fact]
    public async Task Every_kind_of_change_has_the_letter_and_color_of_the_Changes_tree_in_the_legend_and_in_the_lists()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("history", _ => new BranchActivityPart<BranchActivityCommit>(0, []));
        // What one commit did: all of ActivityEventKind.
        fixture.Browser.Answer("files", _ => new BranchActivityPart<BranchActivityFile>(6, [.. Enumerable.Range(1, 6).Select(kind => new BranchActivityFile($"src/{kind}.cs", $"src/{kind}.cs", kind, 1, null))]));
        var html = await InspectAsync(fixture, new() { StepCount = 3, Moment = Moment });

        // The tree of Changes has the first six. No letter of Git is used for what only a story has.
        GitChangeKind[] kinds = [GitChangeKind.Added, GitChangeKind.Modified, GitChangeKind.Deleted, GitChangeKind.Renamed, GitChangeKind.Copied, GitChangeKind.TypeChanged];
        var legend = Letters(html, "Letters of files");
        Assert.Equal(kinds.Select(k => $"{GitChangeStatusPresentation.Letter(k, false)} git-changes-tree__status--{GitChangeStatusPresentation.CssClass(k, false)}").Append("= branch-activity-letter--quiet").Append("X branch-activity-letter--quiet"), legend);
        Assert.Contains("Added and removed again</li>", Regex.Replace(html, "<!--.*?-->", ""));
        Assert.Equal("M git-changes-tree__status--modified", legend[1]);
        foreach (var word in (string[])["Renamed", "Copied", "Type changed"]) Assert.Matches($"aria-hidden=\"true\" title=\"{word}\"[\\s\\S]*{word}</li>", html);
        Assert.Equal(legend.Take(6), Letters(html, "in this commit").Take(6));

        // What a file is since the start of the branch. How it came there is said while it is there and another one.
        foreach (var (net, sign, letter) in ((int, int, int)[])[(1, 0, 0), (2, 0, 1), (1, 1, 3), (2, 1, 3), (1, 2, 4), (2, 3, 5), (3, 1, 2), (4, 1, 6), (5, 2, 7)])
        {
            await ShowAsync(fixture, new() { StepCount = 3, Selection = File with { Net = net, Sign = sign } });
            var now = Regex.Match(await fixture.Page.HtmlAsync(), "<dt>Now</dt>\\s*<dd>\\s*(.*?)\\s*</dd>", RegexOptions.Singleline).Groups[1].Value;
            Assert.Equal(BranchActivityText.Change(net, sign), Regex.Replace(now, "<[^>]*>", ""));
            var color = legend[letter].Split(' ')[1];
            if (letter < 6)
                Assert.Contains($"class=\"{color}\"", now);
            else
                Assert.DoesNotContain("git-changes-tree__status", now[..Math.Min(now.Length, 40)]);
        }
    }

    [Fact]
    public async Task In_the_lists_the_letter_is_the_last_thing_and_its_word_is_read_once()
    {
        await using var fixture = await MapFixture.CreateAsync();
        // Deleted by this commit, and added since the start of the branch: both sides are there and say different things.
        fixture.Browser.Answer("files", _ => new BranchActivityPart<BranchActivityFile>(1, [new("src/a.cs", "src/a.cs", 3, 5, null)]));
        fixture.Browser.Answer("history", _ => new BranchActivityPart<BranchActivityCommit>(1, [Moment with { Kind = 2, Net = 1 }]));
        var html = await InspectAsync(fixture, new() { StepCount = 3, Moment = Moment, Selection = File with { Net = 1, Sign = 0 } });

        // As in the tree of Changes: the icon, the name, and the letter at the right edge.
        Assert.Matches("<i class=\"bi bi-file-earmark\" aria-hidden=\"true\"></i></button>\\s*<button[^>]*branch-activity-panel__item\"[^>]*>(?:(?!</button>)[\\s\\S])*a\\.cs(?:(?!</button>)[\\s\\S])*git-changes-tree__status--deleted\" role=\"img\" aria-label=\"Deleted\" title=\"Deleted\"[^>]*>D</span>\\s*</button>", html);
        Assert.Matches("branch-activity-panel__detail(?:(?!</button>)[\\s\\S])*git-changes-tree__status--modified\" role=\"img\" aria-label=\"Modified\" title=\"Modified\"[^>]*>M</span>\\s*</button>", html);
        Assert.DoesNotMatch(">\\s*(Deleted|Modified)\\s*</span>", html);
        // There the word stands, and its first letter has the color.
        Assert.Matches("<dt>Now</dt>\\s*<dd>\\s*<span class=\"git-changes-tree__status--added\"[^>]*>A</span>dded", html);
        Assert.Equal(2, Regex.Count(html, "git-changes-tree__status[^>]*role=\"img\""));
        Assert.Contains("the letters say what that commit did", html);
    }

    /// <summary>The map shows no symbols, so its panel asks the Worker for none.</summary>
    [Fact]
    public async Task The_panel_of_a_file_offers_no_symbols()
    {
        await using var fixture = await MapFixture.CreateAsync();
        foreach (var report in new[] { Report(Info), Report(Info, Earlier) })
        {
            var html = await InspectAsync(fixture, report with { Selection = File });
            Assert.Contains("Commits up to this moment", html);
            Assert.DoesNotMatch("(?i)symbol|used by|current code", html);
        }

        Assert.Empty(fixture.Symbols.Asked);
    }

    // The search for symbols by name.

    [Fact]
    public async Task A_click_whose_question_loses_the_worker_can_be_made_again()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Answer = new(CodeSymbolAvailability.WorkerUnavailable);
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context });
        await fixture.Page.ClickAsync("Find symbols in the current code");
        fixture.Symbols.Answer = new(CodeSymbolAvailability.Ok, [Symbol]);
        await fixture.Page.ClickAsync("Find symbols in the current code");
        Assert.Contains("Current code: 1 symbol", await fixture.Page.HtmlAsync());
    }

    /// <summary>What waits for the Worker is read in the event of the tracker: it must be able to answer by then.</summary>
    [Fact]
    public void When_the_tracker_says_that_the_worker_is_back_it_can_be_asked()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        var bridge = new WorkerBridge(null!, tracker, null!, Microsoft.Extensions.Options.Options.Create(new WorkerBridgeOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerBridge>.Instance);
        using var notice = new GrayMoon.App.Services.Ui.WorkerNoticeService(tracker, bridge);
        var reasons = new List<string?>();
        notice.Changed += () => reasons.Add(notice.UnavailableReason);

        tracker.OnWorkerConnected("one");
        Assert.Equal([null], reasons);
        tracker.OnWorkerDisconnected("one");
        Assert.NotNull(reasons[^1]);
        tracker.OnWorkerConnected("two");
        tracker.ReportWorkerSemVer("two", "1.0.0"); // another version cannot be asked
        Assert.NotNull(reasons[^1]);
        tracker.ReportWorkerSemVer("two", "2.0.0");
        Assert.Null(reasons[^1]);
    }

    [Fact]
    public async Task A_search_for_symbols_is_refused_without_a_worker()
    {
        await using var search = await MapFixture.CreateAsync();
        await search.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = search.Script, ["ContextId"] = Context });
        search.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await search.ClickAsync("Find symbols in the current code");
        Assert.Equal((0, 1), (search.Symbols.Asked.Count, search.Notice.Attention));
        Assert.Contains("Find symbols in the current code", await search.Page.HtmlAsync());
    }

    [Fact]
    public async Task Symbols_of_the_search_are_current_code_and_one_without_commits_says_so()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Answer = new(CodeSymbolAvailability.Ok, [Symbol], IsTruncated: true);
        fixture.Browser.Answer("selectFile", _ => false);
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context });
        Assert.Empty(fixture.Symbols.Asked);

        await fixture.Page.ClickAsync("Find symbols in the current code");
        Assert.Contains("Current code: 1 symbol, there are more", await fixture.Page.HtmlAsync());
        await fixture.Page.ClickWhereAsync(attributes => attributes.GetValueOrDefault("class") as string == "branch-activity-panel__item");
        Assert.Contains("No commit of these branches changed this file.", await fixture.Page.HtmlAsync());
    }

    [Theory]
    [InlineData(CodeSymbolAvailability.Busy, true, "CodeGraph is answering other questions.")]
    [InlineData(CodeSymbolAvailability.Indexing, true, "The code index is being built.")]
    [InlineData(CodeSymbolAvailability.Failed, true, "The code index cannot be read now.")]
    [InlineData(CodeSymbolAvailability.NotIndexed, false, "There is no code index here.")] // asking again changes nothing
    [InlineData(CodeSymbolAvailability.NotInstalled, false, "There is no code index here.")]
    [InlineData(CodeSymbolAvailability.Disabled, false, "There is no code index here.")]
    [InlineData(CodeSymbolAvailability.UnsupportedVersion, false, "This version of CodeGraph is not supported.")]
    [InlineData(CodeSymbolAvailability.InvalidQuery, false, "The code index cannot be asked for this text.")]
    public async Task Symbols_of_the_search_can_be_asked_for_again_without_another_text(CodeSymbolAvailability first, bool canAskAgain, string status)
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Answer = new(first);
        var found = new BranchActivitySearch("run", 1, 0, [new("file", "src/run.cs", "api", null)]);
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = found, ["Script"] = fixture.Script, ["ContextId"] = Context });
        await fixture.Page.ClickAsync("Find symbols in the current code");
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains(status + "</p>", html);
        Assert.Equal(canAskAgain, html.Contains("Try again", StringComparison.Ordinal));
        if (!canAskAgain)
            return;
        Assert.Matches("<button[^>]*onmousedown[^>]*>Try again", html); // a click leaves the focus in the search box
        fixture.Symbols.Answer = new(CodeSymbolAvailability.Ok, [Symbol]);

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await fixture.Page.ClickAsync("Try again");
        Assert.Equal((1, 1), (fixture.Symbols.Asked.Count, fixture.Notice.Attention));
        Assert.Contains("Try again", await fixture.Page.HtmlAsync());

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        await fixture.Page.ClickAsync("Try again");
        html = await fixture.Page.HtmlAsync();
        Assert.Equal((2, 1), (fixture.Symbols.Asked.Count, fixture.Notice.Attention));
        Assert.Contains("Current code: 1 symbol", html);
        Assert.Contains("title=\"src/run.cs\"", html);
        Assert.DoesNotContain("Try again", html);
    }

    private static string Parts(string folder, string name) => FilePathTests.Parts(folder, name);

    [Fact]
    public async Task In_every_list_a_path_shows_its_file_and_a_change_its_type()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("files", _ => new BranchActivityPart<BranchActivityFile>(1, [new("src/new/b.cs", "src/new/b.cs", 4, 2, "src/old/a.cs")]));
        fixture.Browser.Answer("history", _ => new BranchActivityPart<BranchActivityCommit>(1, [Moment with { Kind = 4, Net = 2, From = "src/older/a.cs" }]));
        var details = FilePathTests.Unscoped(await InspectAsync(fixture, new() { StepCount = 3, Moment = Moment, Selection = File }));
        Assert.Contains(Parts("src/new/", "b.cs"), details);
        Assert.Contains("from <span class=\"file-path\" " + Parts("src/old/", "a.cs"), details);
        Assert.Contains("from <span class=\"file-path\" " + Parts("src/older/", "a.cs"), details);
        Assert.Equal(2, Regex.Count(details, "role=\"img\" aria-label=\"Renamed\" title=\"Renamed\"[^>]*>R</span>"));

        await using var found = await MapFixture.CreateAsync();
        found.Symbols.Answer = new(CodeSymbolAvailability.Ok, [Symbol]);
        BranchActivitySearchItem[] items = [new("repository", "a/b", "a/b", null), new("folder", "src/api", "web", null), new("file", "src/api/run.cs", "web", null), new("commit", "Fix a/b", "web", "0123456789")];
        await found.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 4, 0, items), ["Script"] = found.Script, ["ContextId"] = Context });
        await found.Page.ClickAsync("Find symbols in the current code");
        var results = FilePathTests.Unscoped(await found.Page.HtmlAsync());
        Assert.Contains(Parts("src/", "api"), results);
        Assert.Contains(Parts("src/api/", "run.cs"), results);
        Assert.Contains(Parts("api/src/", "a.cs"), results);
        // The name of a repository and a subject are no paths.
        Assert.Contains("<bdi>a/b</bdi>", results);
        Assert.Contains("<bdi>Fix a/b</bdi>", results);
    }

    /// <summary>Does what a person does who has the focus on the button, or not, and says where the focus went.</summary>
    private static async Task<string> PressAsync(MapFixture fixture, IComponent owner, string text, bool hasFocus, Func<Task>? duringTheAnswer = null)
    {
        if (hasFocus)
            await fixture.OnPageAsync(() => { fixture.Components.Created.OfType<BranchActivityPassingButton>().Last(b => b.IsNeeded && b.Text == text).OnFocusChanged(true); return Task.CompletedTask; });
        fixture.Browser.Forget();
        var held = fixture.Symbols.Held = duringTheAnswer is null ? null : new TaskCompletionSource();
        var pressing = fixture.Page.ClickAsync(text);
        if (duringTheAnswer is not null)
            await duringTheAnswer();
        held?.SetResult();
        await pressing;
        await fixture.OnPageAsync(() => Task.CompletedTask);

        var calls = fixture.Browser.Calls.Where(c => c.Name.EndsWith("domWrapper.focus", StringComparison.Ordinal)).ToList();
        if (calls.Count == 0)
            return "";
        var id = Assert.IsType<ElementReference>(Assert.Single(calls).Args[0]).Id;
        object Field(string name) => owner.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(owner)!;
        return id == ((ElementReference)Field("_status")).Id ? "text" : "symbol " + ((Dictionary<int, ElementReference>)Field("_rows")).Single(r => r.Value.Id == id).Key;
    }

    /// <summary>A button that goes takes the focus with it, and then the next Enter is a key of the map and leaves it.</summary>
    [Theory]
    [InlineData(CodeSymbolAvailability.Ok, 2, true, "symbol 0")]
    [InlineData(CodeSymbolAvailability.Ok, 0, true, "text")]
    [InlineData(CodeSymbolAvailability.NotIndexed, 0, true, "text")]
    [InlineData(CodeSymbolAvailability.Failed, 0, true, "")] // it stays, and has the focus
    [InlineData(CodeSymbolAvailability.Ok, 2, false, "")] // the mouse, or the search box
    public async Task The_focus_goes_from_a_button_that_asked_for_symbols_to_what_came(CodeSymbolAvailability answer, int count, bool hasFocus, string expected)
    {
        var second = new CodeSymbolResult(answer, Enumerable.Repeat(Symbol, count).ToList());
        await using var fixture = await MapFixture.CreateAsync();
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context });
        var search = Assert.Single(fixture.Components.Created.OfType<BranchActivitySearchResults>());
        fixture.Symbols.Answer = new(CodeSymbolAvailability.Failed);
        Assert.Equal("", await PressAsync(fixture, search, "Find symbols in the current code", hasFocus));
        fixture.Symbols.Answer = second;
        Assert.Equal(expected, await PressAsync(fixture, search, "Try again", hasFocus, async () =>
        {
            Assert.Matches("<button(?![^>]* disabled)[^>]*aria-disabled=\"true\"[^>]*>Searching the code", await fixture.Page.HtmlAsync());
            await fixture.Page.ClickAsync("Searching the code...");
            Assert.Equal((2, 0), (fixture.Symbols.Asked.Count, fixture.Symbols.Cancelled));
        }));
        Assert.Equal(answer is CodeSymbolAvailability.Failed, (await fixture.Page.HtmlAsync()).Contains("Try again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_browser_that_is_gone_when_the_focus_goes_on_is_no_error()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Answer = new(CodeSymbolAvailability.Ok, [Symbol]);
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context });
        var search = Assert.Single(fixture.Components.Created.OfType<BranchActivitySearchResults>());
        fixture.Browser.Failures["Blazor._internal.domWrapper.focus"] = new Microsoft.JSInterop.JSDisconnectedException("gone");
        Assert.Equal("symbol 0", await PressAsync(fixture, search, "Find symbols in the current code", hasFocus: true));
        Assert.Contains("Current code: 1 symbol", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task A_late_answer_for_an_older_text_is_not_shown_after_trying_again()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Answer = new(CodeSymbolAvailability.Failed);
        Dictionary<string, object?> Parameters(string text) => new() { ["Search"] = new BranchActivitySearch(text, 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context };
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(Parameters("run"));
        await fixture.Page.ClickAsync("Find symbols in the current code");
        fixture.Symbols.Answer = new(CodeSymbolAvailability.Ok, [Symbol]);
        var late = fixture.Symbols.Held = new TaskCompletionSource();
        fixture.Symbols.IgnoresCancellation = true; // the answer was on its way already
        var asking = fixture.Page.ClickAsync("Try again");
        var results = Assert.Single(fixture.Components.Created.OfType<BranchActivitySearchResults>());
        await fixture.OnPageAsync(() => results.SetParametersAsync(ParameterView.FromDictionary(Parameters("stop"))));
        fixture.Symbols.Held = null;

        late.SetResult();
        await asking;
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("Find symbols in the current code", html);
        Assert.DoesNotContain("Current code: ", html);

        await fixture.Page.ClickAsync("Find symbols in the current code");
        Assert.Equal(["search run", "search run", "search stop"], fixture.Symbols.Asked);
        Assert.Contains("Current code: 1 symbol", await fixture.Page.HtmlAsync());
    }

    // The outline.

    private static readonly List<BranchActivityCommit> Rows = [.. Enumerable.Range(0, 200).Select(i => Moment with { Sha = "c" + i, Subject = "commit " + i, IsCurrent = i == 2 })];

    private static BranchActivityPart<BranchActivityCommit> PartOf(IReadOnlyList<BranchActivityCommit> rows, object?[] args) => new(rows.Count, rows.Skip((int)args[0]!).Take((int)args[1]!).ToList());

    private static async Task<BranchActivityOutline> ListAsync(MapFixture fixture, List<BranchActivityCommit>? rows = null)
    {
        fixture.Browser.Answer("commits", args => PartOf(rows ?? Rows, args));
        await fixture.Page.RenderAsync<BranchActivityOutline>(new() { ["Script"] = fixture.Script, ["Version"] = "1" });
        return Assert.Single(fixture.Components.Created.OfType<BranchActivityOutline>());
    }

    [Fact]
    public async Task The_outline_is_a_list_of_commits()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture, [Moment with { IsCurrent = true }]);
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("role=\"listbox\"", html);
        Assert.DoesNotContain("role=\"tree", html);
        Assert.Matches("role=\"option\"[^>]*aria-selected=\"true\"[^>]*aria-posinset=\"1\"", html);
        // A commit after this moment has a word, not only a paler color.
        Assert.DoesNotContain("Later", html);
        // The hashes stand at the end of the row, in one column.
        Assert.Matches("<span class=\"branch-activity-outline__detail\"><bdi>api</bdi></span>\\s*<code class=\"branch-activity-panel__sha\">0123456</code>\\s*</div>", html);
        fixture.Browser.Answer("commits", _ => new BranchActivityPart<BranchActivityCommit>(1, [Moment with { IsAhead = true }]));
        await GiveAsync(fixture, outline, "2");
        html = await fixture.Page.HtmlAsync();
        Assert.Matches("branch-activity-outline__commit--ahead\"[^>]*>\\s*<span class=\"visually-hidden\">Later,</span>", html);
        Assert.Single(Regex.Matches(html, "Later"));
    }

    [Fact]
    public async Task A_key_while_other_rows_are_read_finds_a_row_that_is_there()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        TaskCompletionSource? held = null;
        fixture.Browser.Wait = name => name == "commits" && held is not null ? held.Task : Task.CompletedTask;
        async Task PressAsync(string key)
        {
            await fixture.OnPageAsync(() => outline.OnKeyAsync(new KeyboardEventArgs { Key = key }));
            await RenderAsync();
        }
        Task RenderAsync() => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = "1" })));
        await PressAsync("End");
        await PressAsync("Home");
        await PressAsync("End");

        // Back to the start, whose rows are not there yet.
        held = new TaskCompletionSource();
        var turning = PressAsync("Home");
        fixture.Browser.Forget();
        await PressAsync("Enter");
        await PressAsync("ArrowRight");
        await PressAsync("ArrowLeft");
        await RenderAsync();
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("goTo(1, \"c199\")", fixture.Browser.Commands);
        Assert.Contains("id=\"" + Regex.Match(html, "aria-activedescendant=\"([^\"]*)\"").Groups[1].Value + "\"", html);

        // Another key goes on from where it is going.
        var going = PressAsync("ArrowDown");
        held.SetResult();
        await Task.WhenAll(turning, going);
        await RenderAsync();
        html = await fixture.Page.HtmlAsync();
        Assert.Matches("aria-activedescendant=\"[^\"]*-1\"", html);
        Assert.Contains("aria-posinset=\"1\"", html);
    }

    [Fact]
    public async Task The_outline_goes_where_the_map_follows_and_the_keyboard_is_left_alone()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        Task FollowAsync(string version, BranchActivityFollow? follow) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Follow"] = follow })));
        Task PressAsync(string key) => fixture.OnPageAsync(async () => { await outline.OnKeyAsync(new KeyboardEventArgs { Key = key }); await outline.SetParametersAsync(ParameterView.Empty); });
        static string Active(string html) => Regex.Match(html, "aria-activedescendant=\"[^\"]*-(\\d+)\"").Groups[1].Value;
        Assert.Equal(["outlineShown()"], fixture.Browser.Commands.Where(c => c.StartsWith("outlineShown", StringComparison.Ordinal)));
        await PressAsync("ArrowDown");
        fixture.Browser.Forget();

        // Row 150 is the shown commit.
        fixture.Browser.Answer("commits", args => PartOf(Rows.Select((row, i) => row with { IsCurrent = i == 150 }).ToList(), args));
        await FollowAsync("2", new(1, 150, true));
        var html = await fixture.Page.HtmlAsync();
        var id = Regex.Match(html, "id=\"([^\"]*-150)\"").Groups[1].Value;
        Assert.Contains($"revealFollowed(\"{id}\")", fixture.Browser.Commands);
        // The row of the keyboard is not among those that are there now. Nothing takes its place, so a screen reader says nothing.
        Assert.Equal("", Active(html));

        // The same goal again is no movement, and one of a list of files is not for this one.
        fixture.Browser.Forget();
        await FollowAsync("3", new(1, 150, true));
        await FollowAsync("3", new(2, 3, false));
        Assert.DoesNotContain(fixture.Browser.Commands, c => c.StartsWith("revealFollowed", StringComparison.Ordinal));
        Assert.Contains($"id=\"{id}\"", await fixture.Page.HtmlAsync());

        // The first key goes on from where the list is.
        await PressAsync("ArrowDown");
        Assert.Equal("150", Active(await fixture.Page.HtmlAsync()));
        // A row keeps the mark of the keyboard when others come before it.
        fixture.Browser.Answer("commits", args => PartOf(Rows.Skip(1).ToList(), args));
        await FollowAsync("4", new(3, 149, true));
        Assert.Equal("149", Active(await fixture.Page.HtmlAsync()));
    }

    /// <summary>Following left the row of the keyboard behind, and the row that Home goes to is still being read: no row is there for a key that acts on one.</summary>
    [Theory]
    [InlineData("Enter")]
    [InlineData(" ")]
    public async Task A_key_before_the_first_row_after_following_is_read_does_nothing(string key)
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        TaskCompletionSource? held = null;
        fixture.Browser.Wait = name => name == "commits" && held is not null ? held.Task : Task.CompletedTask;
        Task PressAsync(string pressed) => fixture.OnPageAsync(async () => { await outline.OnKeyAsync(new KeyboardEventArgs { Key = pressed }); await outline.SetParametersAsync(ParameterView.Empty); });
        await PressAsync("ArrowDown");
        await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = "2", ["Follow"] = new BranchActivityFollow(1, 150, true) })));
        Assert.DoesNotContain("aria-activedescendant", await fixture.Page.HtmlAsync());

        held = new TaskCompletionSource();
        var going = PressAsync("Home");
        fixture.Browser.Forget();
        await PressAsync(key);
        Assert.DoesNotContain(fixture.Browser.Commands, c => c.StartsWith("goTo", StringComparison.Ordinal));

        held.SetResult();
        await going;
        Assert.Matches("aria-activedescendant=\"[^\"]*-0\"", await fixture.Page.HtmlAsync());
    }

    /// <summary>Enter in the search goes to a commit far away in the list: the keys go on from there, not from where they were.</summary>
    [Fact]
    public async Task The_keyboard_starts_at_what_was_selected_elsewhere()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        Task FollowAsync(string version, BranchActivityFollow? follow) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Follow"] = follow })));
        Task PressAsync(string key) => fixture.OnPageAsync(async () => { await outline.OnKeyAsync(new KeyboardEventArgs { Key = key }); await outline.SetParametersAsync(ParameterView.Empty); });
        static string Active(string html) => Regex.Match(html, "aria-activedescendant=\"[^\"]*-(\\d+)\"").Groups[1].Value;
        await PressAsync("ArrowDown");

        await FollowAsync("2", new(1, 150, true, IsSelection: true));
        Assert.Equal("150", Active(await fixture.Page.HtmlAsync()));
        await PressAsync("ArrowDown");
        Assert.Equal("151", Active(await fixture.Page.HtmlAsync()));

        // Also near the row of the keyboard.
        await FollowAsync("3", new(2, 110, true, IsSelection: true));
        Assert.Equal("110", Active(await fixture.Page.HtmlAsync()));
        fixture.Browser.Forget();
        await PressAsync("Enter");
        Assert.Contains("goTo(1, \"c110\")", fixture.Browser.Commands);
    }

    /// <summary>A selection far away that is still being read, and then the work goes on: the keyboard is not taken to a row that nobody chose.</summary>
    [Fact]
    public async Task Following_that_overtakes_a_selection_does_not_move_the_keyboard()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        Task FollowAsync(string version, BranchActivityFollow? follow) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Follow"] = follow })));
        await fixture.OnPageAsync(() => outline.OnKeyAsync(new KeyboardEventArgs { Key = "ArrowDown" }));

        var held = new TaskCompletionSource();
        fixture.Browser.Wait = name => name == "commits" ? held.Task : Task.CompletedTask;
        var first = FollowAsync("2", new(1, 150, true, IsSelection: true));
        var second = FollowAsync("3", new(2, 160, true));
        held.SetResult();
        await Task.WhenAll(first, second);
        await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.Empty));

        // The row of the keyboard is far above, so none is marked here.
        Assert.DoesNotMatch("aria-activedescendant=\"[^\"]+\"", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task The_outline_says_that_it_shows_only_what_was_searched_for()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        Assert.DoesNotContain("role=\"status\"", await fixture.Page.HtmlAsync());
        async Task<string> SearchAsync(string version, BranchActivitySearch? search)
        {
            await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Search"] = search })));
            return await fixture.Page.HtmlAsync();
        }

        Assert.Matches("role=\"status\"[^>]*>Only what matches: 1,250 commits</p>", await SearchAsync("2", new("view", 9, -1, [], 7, 1250)));
        fixture.Browser.Answer("commits", _ => BranchActivityPart<BranchActivityCommit>.Empty);
        var html = await SearchAsync("3", new("x", 0, -1, []));
        Assert.Matches("role=\"status\"[^>]*>Nothing matches\\.</p>", html);
        Assert.DoesNotContain("No commits on these branches yet", html);
        html = await SearchAsync("4", null);
        Assert.DoesNotContain("role=\"status\"", html);
        Assert.Contains("No commits on these branches yet.", html);
    }

    /// <summary>The rows of another text say nothing about this one.</summary>
    [Fact]
    public async Task Nothing_matches_is_said_only_after_the_list_was_read()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        fixture.Browser.Answer("commits", _ => BranchActivityPart<BranchActivityCommit>.Empty);
        Task ShowAsync(string version, string text) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?>
            { ["Script"] = fixture.Script, ["Version"] = version, ["Search"] = new BranchActivitySearch(text, 1, -1, [], 0, 1) })));
        await ShowAsync("2", "x");
        Assert.Contains("Nothing matches.", await fixture.Page.HtmlAsync());

        var answer = new TaskCompletionSource();
        fixture.Browser.Wait = name => name == "commits" ? answer.Task : Task.CompletedTask;
        var shown = ShowAsync("3", "y");
        Assert.DoesNotContain("Nothing matches.", await fixture.Page.HtmlAsync());
        answer.SetResult();
        await shown;
        Assert.Contains("Nothing matches.", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task Another_text_begins_at_the_first_row_and_without_one_the_list_is_where_it_was()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture, [.. Enumerable.Range(0, 250).Select(i => Moment with { Sha = "f" + i, Subject = "f" + i })]);
        await fixture.OnPageAsync(() => outline.OnKeyAsync(new() { Key = "End" }));
        Task ShowAsync(string version, string? text, BranchActivityFollow? follow = null) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?>
            { ["Script"] = fixture.Script, ["Version"] = version, ["Search"] = text is null ? null : new BranchActivitySearch(text, 250, -1, [], 0, 250), ["Follow"] = follow })));
        string LastRead() => fixture.Browser.Commands.Last(c => c.StartsWith("commits(", StringComparison.Ordinal));
        Assert.Equal("commits(130, 120)", LastRead());
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(5400, 520));

        await ShowAsync("2", "f");
        Assert.Equal("commits(0, 100)", LastRead());
        await fixture.OnPageAsync(() => outline.OnKeyAsync(new() { Key = "End" }));
        await ShowAsync("3", "f1");
        Assert.Equal("commits(0, 100)", LastRead());
        await ShowAsync("4", null);
        Assert.Matches("data-scroll-to=\"\\d+:5400\"", await fixture.Page.HtmlAsync());
        Assert.Matches("branch-activity-outline__active[^>]*>(?:(?!role=\"option\").)*<bdi>f249</bdi>", (await fixture.Page.HtmlAsync()).ReplaceLineEndings(" "));

        // A goal that comes with the text wins.
        await ShowAsync("5", "f", new(7, 120, true, true));
        Assert.Equal("commits(70, 100)", LastRead());
    }

    // One list, of which only a part is in the page.

    private static async Task<(BranchActivityOutline Outline, List<BranchActivityCommit> Commits)> LongAsync(MapFixture fixture, int count = 1000)
    {
        var commits = Enumerable.Range(0, count).Select(i => Moment with { Sha = "c" + i, Subject = "commit " + i, IsCurrent = false }).ToList();
        fixture.Browser.Answer("commits", args => new BranchActivityPart<BranchActivityCommit>(commits.Count, commits.Skip((int)args[0]!).Take((int)args[1]!).ToList()));
        await fixture.Page.RenderAsync<BranchActivityOutline>(new() { ["Script"] = fixture.Script, ["Version"] = "1" });
        var outline = Assert.Single(fixture.Components.Created.OfType<BranchActivityOutline>());
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(0, 520));
        return (outline, commits);
    }

    private static Task GiveAsync(MapFixture fixture, BranchActivityOutline outline, string version, BranchActivityFollow? follow = null) => fixture.OnPageAsync(() =>
        outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Follow"] = follow })));

    private static Task PressAsync(MapFixture fixture, BranchActivityOutline outline, string key) => fixture.OnPageAsync(async () =>
    {
        await outline.OnKeyAsync(new KeyboardEventArgs { Key = key });
        await outline.SetParametersAsync(ParameterView.Empty);
    });

    /// <summary>The places of the rows that are in the page, from 1 on, and the rows that the empty places before and after them stand for.</summary>
    private static async Task<(int First, int Last, int Before, int After, string Html)> PartAsync(MapFixture fixture)
    {
        var html = await fixture.Page.HtmlAsync();
        var places = Regex.Matches(html, "aria-posinset=\"(\\d+)\"").Select(m => int.Parse(m.Groups[1].Value)).ToList();
        Assert.Equal(Enumerable.Range(places[0], places.Count), places);
        var empty = Regex.Matches(html, "<div style=\"height:(\\d+)px\" aria-hidden=\"true\">").Select(m => int.Parse(m.Groups[1].Value) / 28).ToList();
        Assert.Equal(2, empty.Count);
        return (places[0], places[^1], empty[0], empty[1], html);
    }

    [Fact]
    public async Task The_outline_is_one_list_that_reads_its_rows_as_it_is_scrolled()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var (outline, _) = await LongAsync(fixture);
        var part = await PartAsync(fixture);
        Assert.Equal((1, 0, 1000), (part.First, part.Before, part.Last + part.After));
        Assert.InRange(part.Last, 21, 150);
        Assert.DoesNotContain("<button", part.Html);
        Assert.Contains("aria-setsize=\"1000\"", part.Html);

        // A little further, and all that is in view is there already.
        fixture.Browser.Forget();
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(28 * 10, 520));
        Assert.Empty(fixture.Browser.Commands);

        await fixture.OnPageAsync(() => outline.OnVirtualScroll(28 * 500, 520));
        Assert.Single(fixture.Browser.Commands);
        part = await PartAsync(fixture);
        Assert.InRange(part.First, 401, 481);
        Assert.InRange(part.Last, 541, 621);
        Assert.Equal((part.First - 1, 1000 - part.Last), (part.Before, part.After));
        // The list itself asked for nothing: where it stands is what the person chose.
        Assert.DoesNotContain("data-scroll-to", part.Html);

        // At the end, and from there to the start by the scrollbar.
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(28 * 980, 520));
        Assert.Equal((1000, 0), ((await PartAsync(fixture)).Last, (await PartAsync(fixture)).After));
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(0, 520));
        Assert.Equal(1, (await PartAsync(fixture)).First);
    }

    /// <summary>The browser keeps what is in view at its place when rows come above it. Here it has to stay in the page, with the mark of the keyboard.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(200)]
    public async Task New_commits_above_leave_what_is_in_view_where_it_is(int added)
    {
        await using var fixture = await MapFixture.CreateAsync();
        var (outline, commits) = await LongAsync(fixture);
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(28 * 500, 520));
        await PressAsync(fixture, outline, "ArrowDown"); // from the first row
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(28 * 500, 520));
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(28 * 500, 521));
        var before = (await PartAsync(fixture)).Html;
        var jump = Regex.Match(before, "data-scroll-to=\"[^\"]*\"").Value;

        commits.InsertRange(0, Enumerable.Range(0, added).Select(i => Moment with { Sha = "new" + i }));
        await GiveAsync(fixture, outline, "2");

        var part = await PartAsync(fixture);
        Assert.InRange(500 + added + 1, part.First, part.Last);
        Assert.InRange(520 + added + 1, part.First, part.Last);
        Assert.Equal(1000 + added, part.Last + part.After);
        Assert.Equal(jump, Regex.Match(part.Html, "data-scroll-to=\"[^\"]*\"").Value);
        // The marked row is the same commit, also while it is far away.
        await PressAsync(fixture, outline, "ArrowDown");
        Assert.Matches($"-{2 + added}\"[^>]*branch-activity-outline__active[^>]*>(?:(?!role=\"option\").)*<bdi>commit 2</bdi>", (await fixture.Page.HtmlAsync()).ReplaceLineEndings(" "));
    }

    /// <summary>A far row comes into view in the same render as its rows. A near one is scrolled to through rows that are there.</summary>
    [Fact]
    public async Task Following_shows_no_empty_place()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var (outline, _) = await LongAsync(fixture);
        await GiveAsync(fixture, outline, "2", new(1, 30, true));
        Assert.DoesNotContain("data-scroll-to", (await PartAsync(fixture)).Html);
        Assert.Contains(fixture.Browser.Commands, c => c.StartsWith("revealFollowed", StringComparison.Ordinal));

        var states = new List<string>();
        fixture.Page.OnDrawn = states.Add;
        await GiveAsync(fixture, outline, "3", new(2, 700, true));
        var part = await PartAsync(fixture);
        var top = int.Parse(Regex.Match(part.Html, "data-scroll-to=\"\\d+:(\\d+)\"").Groups[1].Value) / 28;
        Assert.InRange(top, part.First - 1, 700);
        Assert.InRange(top + 20, 700, part.Last - 1);
        // The rows and the place never change apart from each other.
        Assert.All(states, html => Assert.Equal(html.Contains("commit 700<", StringComparison.Ordinal), html.Contains("data-scroll-to", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_key_brings_the_marked_row_back_that_was_scrolled_away()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var (outline, _) = await LongAsync(fixture);
        await PressAsync(fixture, outline, "PageDown");
        await fixture.OnPageAsync(() => outline.OnVirtualScroll(28 * 800, 520));
        Assert.DoesNotContain("aria-activedescendant", (await PartAsync(fixture)).Html);

        fixture.Browser.Forget();
        await PressAsync(fixture, outline, "Enter");

        Assert.Contains("goTo(1, \"c10\")", fixture.Browser.Commands);
        Assert.Matches("aria-activedescendant=\"[^\"]*-10\"", (await PartAsync(fixture)).Html);
    }

    /// <summary>The place of the list is an attribute of it, so that the browser scrolls before it draws the rows of the same render.</summary>
    [Fact]
    public void The_script_scrolls_a_list_to_the_place_that_the_list_names()
    {
        var engine = new Engine();
        engine.Execute("""
            var window = globalThis, observers = [];
            function MutationObserver(heard) { this.observe = function (e, o) { this.on = e; this.what = o.attributeFilter.join(); observers.push(this); }; this.disconnect = function () { observers.splice(observers.indexOf(this), 1); }; this.heard = heard; }
            function requestAnimationFrame() { return 1; } function cancelAnimationFrame() {}
            var list = { scrollTop: 0, clientHeight: 500, to: null, addEventListener: function () {}, removeEventListener: function () {}, getAttribute: function (n) { return n === 'data-scroll-to' ? this.to : null; } };
            var net = { said: [], invokeMethodAsync: function (n, top, height) { this.said.push(top + '/' + height); return Promise.resolve(); } };
            """);
        engine.Execute(System.IO.File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "virtual-scroll.js")));
        engine.Execute("grayMoonVirtualScroll.attach(list, net, 0, 260); grayMoonVirtualScroll.attach(list, net, 0, 260);");
        Assert.Equal("260/500 1 data-scroll-to,data-scroll-shift,data-scroll-row", engine.Evaluate("net.said[0] + ' ' + observers.length + ' ' + observers[0].what").AsString());
        Assert.Equal(5200, engine.Evaluate("list.to = '3:5200', observers[0].heard([{ target: list }]), list.scrollTop").AsNumber());
        Assert.Equal(5200, engine.Evaluate("list.to = null, observers[0].heard([{ target: list }]), list.scrollTop").AsNumber());
        Assert.Equal(0, engine.Evaluate("grayMoonVirtualScroll.detach(list), observers.length").AsNumber());
    }

    /// <summary>Rows came above: the place goes along with them from wherever the person is by now, also when two renders are heard as one.</summary>
    [Fact]
    public void The_script_keeps_the_rows_in_view_and_says_which_rows_the_place_is_about()
    {
        var engine = new Engine();
        engine.Execute("""
            var window = globalThis, observers = [], frames = [];
            function MutationObserver(heard) { this.observe = function () { observers.push(this); }; this.disconnect = function () {}; this.heard = heard; }
            function requestAnimationFrame(f) { frames.push(f); return frames.length; } function cancelAnimationFrame(n) { frames[n - 1] = function () {}; }
            var has = { 'data-scroll-shift': '0' }, scrolled = null;
            var list = { scrollTop: 0, clientHeight: 520, addEventListener: function (n, f) { scrolled = f; }, removeEventListener: function () {}, getAttribute: function (n) { return n in has ? has[n] : null; } };
            var net = { said: [], invokeMethodAsync: function () { this.said.push(Array.prototype.slice.call(arguments, 1).join('/')); return { catch: function () { return { finally: function () {} }; } }; } };
            function hear() { observers[0].heard([{ target: list }]); }
            """);
        engine.Execute(System.IO.File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "virtual-scroll.js")));
        engine.Execute("grayMoonVirtualScroll.attach(list, net, 0, 0);");
        Assert.Equal("0/520/0", engine.Evaluate("net.said[0]").AsString());

        engine.Execute("list.scrollTop = 100; has['data-scroll-shift'] = '780'; hear();");
        Assert.Equal(880, engine.Evaluate("list.scrollTop").AsNumber());
        engine.Execute("has['data-scroll-shift'] = '806'; hear(); hear();");
        Assert.Equal(906, engine.Evaluate("list.scrollTop").AsNumber());

        // In the middle when it is out of view, and not at all when it is in view.
        engine.Execute("has['data-scroll-row'] = '1:5200:26'; hear();");
        Assert.Equal(5200 - (520 - 26) / 2, engine.Evaluate("list.scrollTop").AsNumber());
        engine.Execute("list.scrollTop = 5000; hear(); has['data-scroll-row'] = '2:5200:26'; hear();");
        Assert.Equal(5000, engine.Evaluate("list.scrollTop").AsNumber());
        // The same row at another place, because others came above it: it was shown already.
        engine.Execute("has['data-scroll-row'] = '2:9000:26'; hear();");
        Assert.Equal(5000, engine.Evaluate("list.scrollTop").AsNumber());
    }

    /// <summary>Rows above went, and the list is shorter than its place was. The browser is at the new end by then, and the rows in view are further up.</summary>
    [Fact]
    public void The_script_keeps_the_rows_in_view_when_the_list_gets_shorter_than_its_place()
    {
        var engine = new Engine();
        engine.Execute("""
            var window = globalThis, observer = null, scrolled = null, place = 0;
            function MutationObserver(heard) { this.observe = function () { observer = this; }; this.disconnect = function () {}; this.heard = heard; }
            function requestAnimationFrame() { return 1; } function cancelAnimationFrame() {}
            var has = { 'data-scroll-shift': '0' };
            var list = { scrollHeight: 30828, clientHeight: 520, addEventListener: function (n, f) { scrolled = f; }, removeEventListener: function () {}, getAttribute: function (n) { return n in has ? has[n] : null; } };
            function most() { return Math.max(0, list.scrollHeight - list.clientHeight); }
            Object.defineProperty(list, 'scrollTop', { get: function () { return Math.min(place, most()); }, set: function (v) { place = Math.max(0, Math.min(v, most())); } });
            var net = { invokeMethodAsync: function () { return { catch: function () { return { finally: function () {} }; } }; } };
            """);
        engine.Execute(System.IO.File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "virtual-scroll.js")));
        engine.Execute("grayMoonVirtualScroll.attach(list, net, 0, 0); list.scrollTop = 28000; scrolled({ currentTarget: list });");

        // 400 rows above, and 100 more: the list ends at 19,628.
        engine.Execute("list.scrollHeight = 19628; has['data-scroll-shift'] = '-11200'; observer.heard([{ target: list }]);");
        Assert.Equal(16800, engine.Evaluate("list.scrollTop").AsNumber());

        // The place of the script is known without a word of the browser, and the person can be further up than that.
        engine.Execute("list.scrollHeight = 14028; has['data-scroll-shift'] = '-16800'; observer.heard([{ target: list }]);");
        Assert.Equal(11200, engine.Evaluate("list.scrollTop").AsNumber());
        engine.Execute("list.scrollTop = 9000; list.scrollHeight = 11228; has['data-scroll-shift'] = '-19600'; observer.heard([{ target: list }]);");
        Assert.Equal(6200, engine.Evaluate("list.scrollTop").AsNumber());
    }

    /// <summary>A hidden list has no height and cannot be scrolled. What it was asked for waits, and it is told nothing meanwhile.</summary>
    [Fact]
    public void The_script_does_what_waited_when_a_hidden_list_is_shown_and_says_another_height()
    {
        var engine = new Engine();
        engine.Execute("""
            var window = globalThis, places = null, sizes = null, watched = 0, frames = [], scrolled = null, place = 0;
            function MutationObserver(heard) { this.observe = function () { places = heard; }; this.disconnect = function () {}; }
            function ResizeObserver(heard) { this.observe = function () { sizes = heard; watched++; }; this.disconnect = function () { watched--; }; }
            function requestAnimationFrame(f) { frames.push(f); return frames.length; } function cancelAnimationFrame(n) { frames[n - 1] = function () {}; }
            var has = { 'data-scroll-size': '', 'data-scroll-shift': '0' };
            var list = { isConnected: true, clientHeight: 0, addEventListener: function (n, f) { scrolled = f; }, removeEventListener: function () {}, getAttribute: function (n) { return n in has ? has[n] : null; } };
            Object.defineProperty(list, 'scrollTop', { get: function () { return place; }, set: function (v) { if (list.clientHeight) place = v; } });
            var net = { said: [], invokeMethodAsync: function () { this.said.push(Array.prototype.slice.call(arguments, 1).join('/')); return { catch: function () { return { finally: function (f) { f(); } }; } }; } };
            function hear() { places([{ target: list }]); }
            function size(h) { list.clientHeight = h; sizes([{ target: list }]); }
            function said() { frames.splice(0).forEach(function (f) { f(); }); return net.said.splice(0).join(); }
            """);
        engine.Execute(System.IO.File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "virtual-scroll.js")));
        string Said(string script) => engine.Evaluate(script + "; said()").AsString();

        // It began hidden, at a place.
        Assert.Equal("", Said("grayMoonVirtualScroll.attach(list, net, 0, 260)"));
        Assert.Equal("260/520/0", Said("size(520)"));
        Assert.Equal("", Said("size(520)"));
        Assert.Equal("260/1800/0", Said("size(1800)"));

        // Hidden: rows come above, and a row is asked for.
        Assert.Equal("", Said("size(0); scrolled({ currentTarget: list }); has['data-scroll-shift'] = '780'; hear()"));
        Assert.Equal("1040/520/780", Said("size(520)"));
        Assert.Equal("", Said("size(0); has['data-scroll-row'] = '1:5200:26'; hear()"));
        Assert.Equal("4953/520/780", Said("size(520)"));
        Assert.Equal("", Said("size(0); has['data-scroll-to'] = '1:26'; hear()"));
        Assert.Equal("26/520/780", Said("size(520)"));

        // It went away, and nobody says so.
        Assert.Equal(1, engine.Evaluate("watched").AsNumber());
        Assert.Equal("", Said("list.isConnected = false; size(0)"));
        Assert.Equal(0, engine.Evaluate("watched").AsNumber());
    }

    /// <summary>What an answer waits for is said with the rows that it was about.</summary>
    [Fact]
    public async Task A_place_that_waits_for_its_turn_is_said_with_its_own_rows()
    {
        var engine = new Engine();
        engine.Execute("""
            var window = globalThis, observer = null, frames = [], ended = null;
            function MutationObserver(heard) { this.observe = function () { observer = this; }; this.disconnect = function () {}; this.heard = heard; }
            function requestAnimationFrame(f) { frames.push(f); return frames.length; } function cancelAnimationFrame() {}
            var shift = '0', scrolled = null;
            var list = { scrollTop: 0, clientHeight: 520, addEventListener: function (n, f) { scrolled = f; }, getAttribute: function (n) { return n === 'data-scroll-shift' ? shift : null; } };
            var net = { said: [], invokeMethodAsync: function () { this.said.push(Array.prototype.slice.call(arguments, 1).join('/')); return { catch: function () { return { finally: function (f) { ended = f; } }; } }; } };
            """);
        engine.Execute(await System.IO.File.ReadAllTextAsync(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "virtual-scroll.js")));

        engine.Execute("grayMoonVirtualScroll.attach(list, net, 0, 0); list.scrollTop = 52; scrolled({ currentTarget: list }); frames[0](); shift = '780'; observer.heard([{ target: list }]); ended();");

        Assert.Equal("0/520/0,52/520/0", engine.Evaluate("net.said.join()").AsString());
        Assert.Equal(832, engine.Evaluate("list.scrollTop").AsNumber());
    }

    [Fact]
    public void One_answer_of_the_script_has_as_many_rows_as_the_page_asks_for() =>
        Assert.Contains($"MOST_ROWS = {BranchActivityOutline.MostRows};", System.IO.File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-host.js")));

    /// <summary>With a search the number changes with every commit that arrives. A screen reader hears it once for a text.</summary>
    [Fact]
    public async Task What_a_search_found_is_said_once_and_not_with_every_commit()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        async Task<string> FindAsync(string version, int commits, string text = "x")
        {
            await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Search"] = new BranchActivitySearch(text, 9, -1, [], 0, commits) })));
            return await fixture.Page.HtmlAsync();
        }

        Assert.Matches("role=\"status\"[^>]*>Only what matches: 2 commits</p>", await FindAsync("2", 2));
        var html = await FindAsync("3", 1);
        Assert.Matches("role=\"status\"[^>]*>Only what matches: 2 commits</p>", html);
        Assert.Matches("branch-activity-panel__quiet\"[^>]*>Only what matches: 1 commit</p>", html);
        Assert.Matches("role=\"status\"[^>]*>Only what matches: 1 commit</p>", await FindAsync("4", 1, "xy"));
    }

    /// <summary>What was followed before this list came is not a movement now; the script says where to go.</summary>
    [Fact]
    public async Task The_shown_commit_is_marked_and_an_old_goal_moves_nothing()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("commits", args => PartOf(Rows, args));
        await fixture.Page.RenderAsync<BranchActivityOutline>(new() { ["Script"] = fixture.Script, ["Version"] = "1", ["Follow"] = new BranchActivityFollow(7, 1, true) });

        var html = (await fixture.Page.HtmlAsync()).ReplaceLineEndings(" ");

        Assert.Single(Regex.Matches(html, "git-changes-tree__row--selected"));
        Assert.Matches("git-changes-tree__row--selected[^>]*>(?:(?!role=\"option\").)*<bdi>commit 2</bdi>", html);
        Assert.DoesNotContain(fixture.Browser.Commands, c => c.StartsWith("revealFollowed", StringComparison.Ordinal));
    }

    /// <summary>The page reads a merged commit after the person chose it, and that can fail. Until then the head says what the map knows, which is that commit and not its merge.</summary>
    [Fact]
    public async Task The_head_names_a_merged_commit_before_it_is_read()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var report = new BranchActivityReport { Moment = Moment with { Subject = "the merge" }, SideCommit = Moment with { Sha = "5ide5ide5ide", Subject = "the side", Author = "Eve", MergedBySha = Moment.Sha } };
        await fixture.Page.RenderAsync<GrayMoon.App.Components.Changes.ChangesCommitHead>(new() { ["Commit"] = report.Shown, ["Comparison"] = GrayMoon.Application.GitChanges.HistoricalComparison.BranchToHere });
        var html = await fixture.Page.HtmlAsync();

        Assert.Contains("<bdi>the side</bdi>", html);
        Assert.Contains("<bdi>Eve</bdi>, merged by 0123456", html);
        Assert.DoesNotContain("the merge", html);
        Assert.Contains("The Workspace was never in the state of this commit", html);
        Assert.Equal("the merge", (report with { SideCommit = null }).Shown!.Subject);
    }

    [Fact]
    public async Task The_outline_works_with_the_keyboard_alone()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        async Task<string> PressAsync(string key)
        {
            fixture.Browser.Forget();
            await fixture.OnPageAsync(() => outline.OnKeyAsync(new KeyboardEventArgs { Key = key }));
            await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = "1" })));
            var active = Regex.Match(await fixture.Page.HtmlAsync(), "aria-activedescendant=\"[^\"]*-(\\d+)\"").Groups[1].Value;
            return active + " " + string.Join(" ", fixture.Browser.Commands.Where(c => !c.StartsWith("reveal", StringComparison.Ordinal) && !c.StartsWith("commits", StringComparison.Ordinal)));
        }

        Assert.Equal("1 ", await PressAsync("ArrowDown"));
        Assert.Equal("1 ", await PressAsync("ArrowRight")); // nothing in this list opens
        Assert.Equal("1 ", await PressAsync("ArrowLeft"));
        Assert.Equal("1 goTo(1, \"c1\")", await PressAsync("Enter"));
        Assert.Equal("1 goTo(1, \"c1\")", await PressAsync(" "));
        Assert.Equal("199 ", await PressAsync("End"));
        Assert.Equal("0 ", await PressAsync("Home"));
        Assert.Equal("10 ", await PressAsync("PageDown"));
        Assert.Equal("0 ", await PressAsync("PageUp"));
        Assert.Equal("0 ", await PressAsync("ArrowUp"));
    }
}
