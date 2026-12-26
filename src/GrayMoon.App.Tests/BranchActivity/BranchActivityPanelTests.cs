using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The details, the outline, the symbols and the search results of Branch Activity: honest words for every state, and text from Git only as text.</summary>
public sealed class BranchActivityPanelTests
{
    private static readonly WorkspaceFeatureContextId Context = new(5);
    private static readonly BranchActivityTimelineStatus Live = new() { State = BranchActivityPlaybackState.Live, StepCount = 3, AtStart = false, AtEnd = true };
    private static readonly BranchActivityTimelineStatus Earlier = new() { State = BranchActivityPlaybackState.Paused, StepCount = 3, AtStart = false, AtEnd = false };
    private static readonly BranchActivityCommit Moment = new() { Position = 2, RepositoryId = 1, Repository = "api", Sha = "0123456789", Subject = "<img src=x>", Author = "Claude", When = "today", FileCount = 2 };
    private static readonly BranchActivitySelection File = new() { Kind = BranchActivityNodeKind.File, RepositoryId = 1, Repository = "api", RepositoryName = "api", Path = "src/a.cs", Title = "src/a.cs", Net = 2, Sign = 1, ChangeCount = 4, Sha = "abcdef0123" };
    private static readonly BranchActivityRepositoryInfo Info = new() { RepositoryId = 1, Name = "api", State = "Ready", Coverage = "Complete", CommitsShown = 2, CommitCount = 3 };
    private static readonly CodeSymbol Symbol = new() { Name = "Run", Kind = "method", Path = "api/src/a.cs", Line = 7 };

    private static async Task<string> InspectAsync(MapFixture fixture, BranchActivityReport report, BranchActivityMonitoring? monitoring = null, EventCallback<int> refresh = default)
    {
        await fixture.Page.RenderAsync<BranchActivityInspector>(new()
        {
            ["Report"] = report, ["Script"] = fixture.Script, ["ContextId"] = Context, ["Monitoring"] = monitoring, ["OnRefresh"] = refresh,
        });
        return await fixture.Page.HtmlAsync();
    }

    private static BranchActivityReport Report(BranchActivityRepositoryInfo about, BranchActivityTimelineStatus? playback = null) => new()
    {
        Phase = BranchActivityPhase.Open, StepCount = 3, RepositoryCount = 1, Playback = playback ?? Live, IsAtNow = playback is null, Moment = Moment,
        Selection = new() { Kind = BranchActivityNodeKind.Repository, RepositoryId = 1, Repository = about.Name, RepositoryName = about.Name, Title = about.Name, About = about, CanOpen = true },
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
        // "Review" is beside the switches of the panel.
        Assert.DoesNotContain("Review", html);
    }

    [Fact]
    public void Text_from_git_is_never_markup()
    {
        // The renderer of the tests decodes the HTML, so the rule is held where it can be broken.
        var offenders = Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity"))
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
        Assert.Matches("git-changes-tree__status--conflict\" role=\"img\" aria-label=\"Conflict\"[^>]*>!</span>", html);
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
            StepCount = 3, OutlineVersion = version, Playback = Live, IsAtNow = true,
            Selection = new() { Kind = BranchActivityNodeKind.Folder, RepositoryId = 1, Repository = "api", RepositoryName = "api", Path = "src", Title = "src", Uncommitted = uncommitted },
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
        BranchActivityReport About(string version, BranchActivityUncommittedOverview uncommitted) => new() { StepCount = 3, OutlineVersion = version, Playback = Live, IsAtNow = true, RepositoryCount = 2, Overview = new() { Uncommitted = uncommitted } };
        var html = await InspectAsync(fixture, About("1", new(2003, [new(1, "api", 2000)], [new(2, "web", 3)])));
        Assert.Contains("There is no list of these files: too many, or an unknown status.", html);
        Assert.DoesNotContain("being read", html);
        await ShowAsync(fixture, About("2", new(2005, [new(1, "api", 2000)], [new(2, "web", 3)])));
        Assert.Contains("The files are being read.", await fixture.Page.HtmlAsync());

        await using var unknown = await MapFixture.CreateAsync();
        unknown.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(0, []));
        html = await InspectAsync(unknown, new() { StepCount = 3, OutlineVersion = "1", Playback = Live, IsAtNow = true, Selection = new() { Kind = BranchActivityNodeKind.Repository, RepositoryId = 1, Repository = "api", RepositoryName = "api", Title = "api", Uncommitted = new(3, "Unknown") } });
        Assert.Contains("There is no list of these files.", html);
        Assert.DoesNotContain("being read", html);
    }

    [Fact]
    public async Task A_file_that_is_not_on_the_map_says_why_also_to_a_screen_reader()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("uncommitted", _ => new BranchActivityPart<BranchActivityUncommittedFile>(1, [NewFile with { IsOnMap = false }]));
        var html = await InspectAsync(fixture, new() { StepCount = 3, OutlineVersion = "1", Playback = Live, IsAtNow = true, RepositoryCount = 1, Overview = new() { Uncommitted = new(1, [], []) } });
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
        html = await InspectAsync(paused, new() { StepCount = 3, Playback = Live with { State = BranchActivityPlaybackState.Paused, IsPlaying = false, AtEnd = true }, Selection = File with { IsThere = false, IsShownInLive = true } });
        Assert.Contains("Uncommitted. Shown in Live.", html);
        Assert.DoesNotContain("was not there", html);
    }

    [Fact]
    public async Task A_file_says_what_is_not_committed_in_it()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var html = await InspectAsync(fixture, new() { StepCount = 3, Playback = Live, IsAtNow = true, Selection = File with { Net = 0, Sign = 0, UncommittedFile = NewFile } });
        Assert.Matches("<dt>Not committed</dt>\\s*<dd><span class=\"git-changes-tree__status--added\"[^>]*>A</span>dded</dd>", html);

        await using var renamed = await MapFixture.CreateAsync();
        html = await InspectAsync(renamed, new() { StepCount = 3, Playback = Live, IsAtNow = true, Selection = File with { UncommittedFile = NewFile with { Kind = "R", From = "src/old.cs", IsStaged = true, IsChanged = false } } });
        Assert.Matches("<dt>Not committed</dt>\\s*<dd><span class=\"git-changes-tree__status--renamed\"[^>]*>R</span>enamed, staged", html);
        Assert.Matches("from <span class=\"file-path\"[^>]*>.*?old\\.cs", html);
    }

    [Fact]
    public async Task The_outline_shows_what_is_not_committed_as_the_map_does()
    {
        await using var fixture = await MapFixture.CreateAsync();
        List<BranchActivityOutlineRow> rows =
        [
            Rows[0] with { Uncommitted = new(52, "Known") },
            Rows[1] with { Uncommitted = new(51, "Known", null, 50) },
            Rows[2] with { Uncommitted = new(1, "Unknown", "M") },
            new() { RepositoryId = 1, Path = "n.cs", Name = "n.cs", Kind = BranchActivityNodeKind.File, Depth = 1, Uncommitted = new(1, "Known", "A") },
            new() { RepositoryId = 2, Name = "web", Kind = BranchActivityNodeKind.Repository, State = "Ready", Uncommitted = new(0, "Unknown") },
            new() { RepositoryId = 3, Name = "lib", Kind = BranchActivityNodeKind.Repository, State = "Ready", Uncommitted = new(2000, "TooMany") },
        ];
        fixture.Browser.Answer("outline", _ => new BranchActivityPart<BranchActivityOutlineRow>(rows.Count, rows));
        await fixture.Page.RenderAsync<BranchActivityOutline>(new() { ["Script"] = fixture.Script, ["Version"] = "1" });
        var html = await fixture.Page.HtmlAsync();

        Assert.Matches("branch-activity-outline__detail\">2 files</span>\\s*<span class=\"branch-activity-uncommitted\" role=\"img\" aria-label=\"52 uncommitted files\" title=\"52 uncommitted files\"[^>]*>52</span>", html);
        Assert.Matches("branch-activity-outline__detail\">50 not listed</span>\\s*<span class=\"branch-activity-uncommitted\"", html);
        // The committed letter and the uncommitted one are both there, and both say what they are.
        Assert.Matches("aria-label=\"Modified, renamed\"[^>]*>R</span>\\s*<span class=\"branch-activity-uncommitted branch-activity-uncommitted--unknown\" role=\"img\" aria-label=\"Not committed: modified, the status is unknown at the moment\"[^>]*>M</span>", html);
        // A file without a commit has no empty letter.
        Assert.Matches("<bdi>n\\.cs</bdi></span>\\s*<span class=\"branch-activity-uncommitted\" role=\"img\" aria-label=\"Not committed: added\"[^>]*>A</span>", html);
        Assert.Matches("<bdi>web</bdi></span>\\s*<span class=\"branch-activity-outline__detail\">Status unknown</span>\\s*</div>", html);
        Assert.Matches("aria-label=\"2,000 uncommitted files, too many to list\"[^>]*>2,000</span>", html);
    }

    [Fact]
    public async Task A_failed_repository_offers_refresh_and_untouched_files_need_the_worker()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var refreshed = new List<int>();
        fixture.Browser.Answer("openFolder", _ => "Not now.");
        await InspectAsync(fixture, Report(Info with { State = "Failed" }), refresh: EventCallback.Factory.Create<int>(refreshed, refreshed.Add));
        await fixture.ClickAsync("Refresh");
        Assert.Equal([1], refreshed);

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await fixture.Page.ClickAsync("Show untouched files");
        Assert.Equal(0, fixture.Browser.Count("openFolder"));
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        await fixture.Page.ClickAsync("Show untouched files");
        Assert.Contains("Not now.", await fixture.Page.HtmlAsync());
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
        Assert.Equal(["A 1", "D 1,200", "A+D 3"], totals.Select(m => Regex.Replace(Regex.Replace(m.Groups[3].Value, "<[^>]*>", ""), "\\s+", " ").Trim()));
        Assert.Matches("git-changes-tree__status git-changes-tree__status--deleted\"[^>]*>D</span> 1,200", html);
        Assert.Matches("git-changes-tree__status branch-activity-letter--quiet branch-activity-letter--both\"[^>]*><span class=\"git-changes-tree__status--added\"[^>]*>A</span><span class=\"branch-activity-letter__plus\"[^>]*>\\+</span><span class=\"git-changes-tree__status--deleted\"[^>]*>D</span></span> 3", html);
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
    public async Task Merged_commits_are_read_on_request_and_can_be_reviewed()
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

        // The script waits with the playback and adds the comparison, as for every other commit.
        await fixture.ClickAsync("One Eve, 2 files s1");
        Assert.Equal("review(1, \"s1\")", fixture.Browser.Commands[^1]);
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
        return fixture.OnPageAsync(() => inspector.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Report"] = report, ["Script"] = fixture.Script, ["ContextId"] = Context })));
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
        Assert.Equal(kinds.Select(k => $"{GitChangeStatusPresentation.Letter(k, false)} git-changes-tree__status--{GitChangeStatusPresentation.CssClass(k, false)}").Append("= branch-activity-letter--quiet").Append("A+D branch-activity-letter--quiet branch-activity-letter--both"), legend);
        // The map has another sign for it, and the legend says that the two are the same.
        Assert.Contains("Added and removed again, \u00D7 on the map</li>", Regex.Replace(html, "<!--.*?-->", ""));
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
        Assert.Matches("branch-activity-panel__item\"[^>]*>\\s*<i class=\"bi bi-file-earmark\" aria-hidden=\"true\"></i>(?:(?!</button>)[\\s\\S])*a\\.cs(?:(?!</button>)[\\s\\S])*git-changes-tree__status--deleted\" role=\"img\" aria-label=\"Deleted\" title=\"Deleted\"[^>]*>D</span>\\s*</button>", html);
        Assert.Matches("branch-activity-panel__detail(?:(?!</button>)[\\s\\S])*git-changes-tree__status--modified\" role=\"img\" aria-label=\"Modified\" title=\"Modified\"[^>]*>M</span>\\s*</button>", html);
        Assert.DoesNotMatch(">\\s*(Deleted|Modified)\\s*</span>", html);
        // There the word stands, and its first letter has the color.
        Assert.Matches("<dt>Now</dt>\\s*<dd>\\s*<span class=\"git-changes-tree__status--added\"[^>]*>A</span>dded", html);
        Assert.Equal(2, Regex.Count(html, "git-changes-tree__status[^>]*role=\"img\""));
        Assert.Contains("the letters say what that commit did", html);
    }

    // The symbols follow the moment.

    private const string FollowText = "The symbols follow when the map stays at one moment.";

    private static readonly BranchActivityTimelineStatus Moving = Earlier with { State = BranchActivityPlaybackState.Playing, IsPlaying = true };

    private static async Task<MapFixture> OpenSymbolsAsync(BranchActivityReport report)
    {
        var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.File = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.VerifiedForCommit, [Symbol]);
        await InspectAsync(fixture, report);
        await fixture.Page.ClickAsync("Symbols");
        return fixture;
    }

    [Fact]
    public async Task While_it_plays_no_symbols_are_asked_for_and_once_when_it_rests()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info, Earlier) with { Selection = File });
        Assert.Single(fixture.Symbols.Asked);

        foreach (var sha in new[] { "b1", "b2", "b3" })
        {
            await ShowAsync(fixture, Report(Info, Moving) with { Selection = File with { Sha = sha } });
            await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        }

        Assert.Single(fixture.Symbols.Asked);
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains(FollowText, html);
        Assert.DoesNotContain(">Run<", html);

        await ShowAsync(fixture, Report(Info, Earlier) with { Selection = File with { Sha = "b3" } });
        await fixture.PassAsync(BranchActivitySymbols.SettleTime - TimeSpan.FromMilliseconds(1));
        Assert.Single(fixture.Symbols.Asked);
        await fixture.PassAsync(TimeSpan.FromMilliseconds(1));
        Assert.Null(fixture.Clock.NextTimerDelay); // nothing else is on its way
        Assert.Equal("file api src/a.cs b3", Assert.Single(fixture.Symbols.Asked.Skip(1)));
        Assert.Contains("Verified for b3", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task Symbols_opened_while_it_plays_wait_too_and_live_at_the_end_is_rest()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info, Moving) with { Selection = File });
        Assert.Empty(fixture.Symbols.Asked);
        Assert.Contains(FollowText, await fixture.Page.HtmlAsync());

        await ShowAsync(fixture, Report(Info, Live with { IsPlaying = true }) with { Selection = File, IsAtNow = true });
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Single(fixture.Symbols.Asked);
    }

    [Fact]
    public async Task A_short_rest_asks_nothing_when_it_plays_on()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info, Earlier) with { Selection = File });
        var next = File with { Sha = "b1" };
        var resting = ShowAsync(fixture, Report(Info, Earlier) with { Selection = next });
        await ShowAsync(fixture, Report(Info, Moving) with { Selection = next });
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Single(fixture.Symbols.Asked);
        Assert.Contains(FollowText, await fixture.Page.HtmlAsync());

        await ShowAsync(fixture, Report(Info, Earlier) with { Selection = next });
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Equal(2, fixture.Symbols.Asked.Count);
        await resting;
    }

    [Fact]
    public async Task Without_a_worker_symbols_that_follow_wait_calmly_and_a_click_is_refused()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;

        await ShowAsync(fixture, Report(Info) with { Selection = File with { Sha = "b1" } });
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Equal((1, 0), (fixture.Symbols.Asked.Count, fixture.Notice.Attention));
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("The symbols are not read now.", html);
        Assert.DoesNotContain("Worker", html);

        await fixture.Page.ClickAsync("Symbols"); // closing needs nobody
        Assert.Equal(0, fixture.Notice.Attention);
        await fixture.Page.ClickAsync("Symbols");
        Assert.Equal((1, 1), (fixture.Symbols.Asked.Count, fixture.Notice.Attention));
        Assert.DoesNotContain("The symbols are not read now.", await fixture.Page.HtmlAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_worker_that_leaves_during_a_question_leaves_nothing_stuck(bool isDuringTheWait)
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        var answer = fixture.Symbols.File;
        fixture.Symbols.Held = new TaskCompletionSource();
        fixture.Symbols.File = new(CodeSymbolAvailability.WorkerUnavailable);
        var asking = ShowAsync(fixture, Report(Info) with { Selection = File with { Sha = "b1" } });
        if (isDuringTheWait)
            fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Equal(isDuringTheWait ? 1 : 2, fixture.Symbols.Asked.Count);
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        fixture.Symbols.Held.SetResult();
        await asking;
        await fixture.UntilAsync(() => fixture.Page.HtmlAsync().Result.Contains("The symbols are not read now.", StringComparison.Ordinal));
        Assert.Equal(0, fixture.Notice.Attention);

        fixture.Symbols.File = answer;
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        fixture.Notice.Close(); // any change of the notice
        await fixture.UntilAsync(() => fixture.Page.HtmlAsync().Result.Contains("Verified for b1", StringComparison.Ordinal));
        Assert.Equal(isDuringTheWait ? 2 : 3, fixture.Symbols.Asked.Count);
    }

    [Fact]
    public async Task A_worker_that_is_back_before_the_question_ends_is_asked_again_once()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        fixture.Symbols.Held = new TaskCompletionSource();
        fixture.Symbols.File = new(CodeSymbolAvailability.WorkerUnavailable);
        var asking = ShowAsync(fixture, Report(Info) with { Selection = File with { Sha = "b1" } });
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        fixture.Notice.Close(); // away and back
        await fixture.OnPageAsync(() => Task.CompletedTask);
        Assert.Equal(2, fixture.Symbols.Asked.Count);
        fixture.Symbols.Held.SetResult();
        await asking;
        await fixture.UntilAsync(() => fixture.Symbols.Asked.Count == 3);
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Equal(3, fixture.Symbols.Asked.Count);
    }

    [Fact]
    public async Task A_click_whose_question_loses_the_worker_can_be_made_again()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Other = new(CodeSymbolAvailability.WorkerUnavailable);
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context });
        await fixture.Page.ClickAsync("Find symbols in the current code");
        fixture.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol]);
        await fixture.Page.ClickAsync("Find symbols in the current code");
        Assert.Contains("Current code: 1 symbol", await fixture.Page.HtmlAsync());

        await using var uses = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        uses.Symbols.Other = new(CodeSymbolAvailability.WorkerUnavailable);
        await uses.ClickAsync("Run method, line 7");
        Assert.Equal("callers Run", uses.Symbols.Asked[^1]);
        Assert.DoesNotContain("Used by", await uses.Page.HtmlAsync());
    }

    [Fact]
    public async Task While_the_scrubber_is_held_no_symbols_are_asked_for()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        // Live, and the thumb over an earlier moment.
        await ShowAsync(fixture, Report(Info, Live with { IsPlaying = true }) with { Selection = File with { Sha = "b1" } });
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Single(fixture.Symbols.Asked);
        // Nothing plays here, and it is no missing answer either.
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains(FollowText, html);
        Assert.DoesNotMatch("playback|Try again", html[html.IndexOf("aria-label=\"Selection\"", StringComparison.Ordinal)..html.IndexOf("Commits up to this moment", StringComparison.Ordinal)]);
    }

    [Theory]
    [InlineData(CodeSymbolAvailability.Failed)] // an answer that says so
    [InlineData(CodeSymbolAvailability.WorkerUnavailable)] // no answer: it still waits
    public async Task Symbols_that_were_not_read_can_be_asked_for_again_when_there_is_a_worker(CodeSymbolAvailability first)
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.File = new(first);
        await InspectAsync(fixture, Report(Info) with { Selection = File });
        await fixture.Page.ClickAsync("Symbols");
        fixture.Symbols.File = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.VerifiedForCommit, [Symbol]);

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await fixture.Page.ClickAsync("Try again");
        Assert.Equal((1, 1), (fixture.Symbols.Asked.Count, fixture.Notice.Attention));

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        await fixture.Page.ClickAsync("Try again");
        Assert.Equal((2, 1), (fixture.Symbols.Asked.Count, fixture.Notice.Attention));
        Assert.Contains("Verified for abcdef0", await fixture.Page.HtmlAsync());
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
    public async Task Symbols_that_waited_for_the_worker_are_read_when_it_is_back()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await ShowAsync(fixture, Report(Info) with { Selection = File with { Sha = "b1" } });
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        fixture.Notice.Close(); // any change of the notice

        await fixture.UntilAsync(() => fixture.Symbols.Asked.Count == 2);
        var symbols = Assert.Single(fixture.Components.Created.OfType<BranchActivitySymbols>());
        await fixture.OnPageAsync(() => { symbols.Dispose(); return Task.CompletedTask; });
        Assert.Equal(0, SubscribersOf(fixture.Notice, symbols));
    }

    private static int SubscribersOf(GrayMoon.App.Services.Ui.WorkerNoticeService notice, object subscriber) =>
        (typeof(GrayMoon.App.Services.Ui.WorkerNoticeService).GetField("Changed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(notice) as Action)?.GetInvocationList().Count(d => d.Target == subscriber) ?? 0;

    [Fact]
    public async Task Questions_about_symbols_that_a_person_asks_are_refused_without_a_worker()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await fixture.ClickAsync("Run method, line 7");
        Assert.Equal((1, 1), (fixture.Symbols.Asked.Count, fixture.Notice.Attention));

        await using var search = await MapFixture.CreateAsync();
        await search.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = search.Script, ["ContextId"] = Context });
        search.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await search.ClickAsync("Find symbols in the current code");
        Assert.Equal((0, 1), (search.Symbols.Asked.Count, search.Notice.Attention));
        Assert.Contains("Find symbols in the current code", await search.Page.HtmlAsync());
    }

    [Fact]
    public async Task The_status_of_the_symbols_is_short()
    {
        await using var fixture = await OpenSymbolsAsync(Report(Info) with { Selection = File });
        var html = await fixture.Page.HtmlAsync();
        Assert.DoesNotContain("aria-live", html);
        Assert.Matches("role=\"status\"[^>]*>Verified for abcdef0, 1 symbol</p>", html);
    }

    [Fact]
    public async Task Code_is_current_only_at_the_newest_commit()
    {
        // Live, but still on the way: what is in the folders is not what the map shows.
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.File = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.NotVerified, [Symbol]);
        await InspectAsync(fixture, Report(Info, Live) with { Selection = File, IsAtNow = false });
        await fixture.Page.ClickAsync("Symbols");
        Assert.DoesNotContain(">Run<", await fixture.Page.HtmlAsync());
        await ShowAsync(fixture, Report(Info, Live) with { Selection = File, IsAtNow = true });
        Assert.Contains(">Run<", await fixture.Page.HtmlAsync());
    }

    [Theory]
    [InlineData(CodeSymbolAvailability.Disabled)]
    [InlineData(CodeSymbolAvailability.WorkerUnavailable)]
    [InlineData(CodeSymbolAvailability.NotInstalled)]
    [InlineData(CodeSymbolAvailability.NotIndexed)]
    [InlineData(CodeSymbolAvailability.Indexing)]
    [InlineData(CodeSymbolAvailability.UnsupportedVersion)]
    [InlineData(CodeSymbolAvailability.InvalidQuery)]
    [InlineData(CodeSymbolAvailability.NotInIndex)]
    [InlineData(CodeSymbolAvailability.Failed)]
    [InlineData(CodeSymbolAvailability.Busy)]
    public async Task Without_symbols_the_file_is_still_there_and_nothing_looks_like_an_error(CodeSymbolAvailability availability)
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.File = new(availability);
        await InspectAsync(fixture, Report(Info) with { Selection = File });
        Assert.Empty(fixture.Symbols.Asked);

        await fixture.Page.ClickAsync("Symbols");
        var html = await fixture.Page.HtmlAsync();

        Assert.Equal(["file api src/a.cs abcdef0123"], fixture.Symbols.Asked);
        Assert.Contains("Modified, renamed", Regex.Replace(html, "<[^>]*>", ""));
        Assert.DoesNotContain("gm-callout", html);
        Assert.DoesNotMatch("Current code|Verified|Worker", html);
        Assert.Equal(availability is CodeSymbolAvailability.Busy or CodeSymbolAvailability.Indexing or CodeSymbolAvailability.WorkerUnavailable or CodeSymbolAvailability.Failed, html.Contains("Try again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task At_an_earlier_moment_only_verified_symbols_are_facts_and_the_rest_needs_a_click()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.File = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.NotVerified, [Symbol]);
        await InspectAsync(fixture, Report(Info, Earlier) with { Selection = File });
        await fixture.Page.ClickAsync("Symbols");
        var html = await fixture.Page.HtmlAsync();
        Assert.DoesNotContain(">Run<", html);
        Assert.DoesNotContain("Current code", html);

        await fixture.Page.ClickAsync("Show current symbols");
        html = await fixture.Page.HtmlAsync();
        Assert.Contains(">Run<", html);
        Assert.Contains("Current code", html);
        Assert.DoesNotContain("Verified", html);
    }

    [Fact]
    public async Task Verified_symbols_name_the_commit_but_who_uses_them_is_only_known_for_now()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.File = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.VerifiedForCommit, [Symbol]);
        fixture.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol with { Name = "Main" }]);
        await InspectAsync(fixture, Report(Info, Earlier) with { Selection = File });
        await fixture.Page.ClickAsync("Symbols");
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("Verified for abcdef0", html);
        Assert.Matches("branch-activity-panel__item\"[^>]*disabled", html);

        await fixture.Page.ClickAsync("Show uses in the current code");
        await fixture.ClickAsync("Run method, line 7");
        html = await fixture.Page.HtmlAsync();
        Assert.Equal(["callers Run", "callees Run"], fixture.Symbols.Asked.Skip(1));
        Assert.Matches("Current code[\\s\\S]*Used by[\\s\\S]*Main[\\s\\S]*Uses[\\s\\S]*Main", html);
    }

    [Fact]
    public async Task Another_file_ends_the_question_before_it()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Held = new TaskCompletionSource();
        await fixture.Page.RenderAsync<BranchActivitySymbols>(Parameters("a.cs"));
        var asking = fixture.Page.ClickAsync("Symbols");
        var component = Assert.Single(fixture.Components.Created.OfType<BranchActivitySymbols>());
        Assert.Single(fixture.Symbols.Asked);

        var next = fixture.OnPageAsync(() => component.SetParametersAsync(ParameterView.FromDictionary(Parameters("b.cs"))));
        await asking;
        Assert.Equal(1, fixture.Symbols.Cancelled);
        await fixture.PassAsync(BranchActivitySymbols.SettleTime);
        Assert.Equal(2, fixture.Symbols.Asked.Count);
        await fixture.OnPageAsync(() => { component.Dispose(); return Task.CompletedTask; });
        await next;
        Assert.Equal(2, fixture.Symbols.Cancelled);

        static Dictionary<string, object?> Parameters(string path) => new() { ["ContextId"] = Context, ["RepositoryName"] = "api", ["Path"] = path, ["IsLive"] = true };
    }

    [Fact]
    public async Task Symbols_of_the_search_are_current_code_and_one_without_commits_says_so()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol], IsTruncated: true);
        fixture.Browser.Answer("selectFile", _ => false);
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context });
        Assert.Empty(fixture.Symbols.Asked);

        await fixture.Page.ClickAsync("Find symbols in the current code");
        Assert.Contains("Current code: 1 symbol, there are more", await fixture.Page.HtmlAsync());
        await fixture.Page.ClickWhereAsync(attributes => attributes.GetValueOrDefault("class") as string == "branch-activity-panel__item");
        Assert.Contains("No commit of these branches changed this file.", await fixture.Page.HtmlAsync());
    }

    [Theory]
    [InlineData(CodeSymbolAvailability.Busy, true)]
    [InlineData(CodeSymbolAvailability.Indexing, true)]
    [InlineData(CodeSymbolAvailability.Failed, true)]
    [InlineData(CodeSymbolAvailability.NotIndexed, false)] // asking again changes nothing
    public async Task Symbols_of_the_search_can_be_asked_for_again_without_another_text(CodeSymbolAvailability first, bool canAskAgain)
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Other = new(first);
        var found = new BranchActivitySearch("run", 1, 0, [new("file", "src/run.cs", "api", null)]);
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = found, ["Script"] = fixture.Script, ["ContextId"] = Context });
        await fixture.Page.ClickAsync("Find symbols in the current code");
        var html = await fixture.Page.HtmlAsync();
        Assert.Equal(canAskAgain, html.Contains("Try again", StringComparison.Ordinal));
        if (!canAskAgain)
            return;
        Assert.Matches("<button[^>]*onmousedown[^>]*>Try again", html); // a click leaves the focus in the search box
        fixture.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol]);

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
        found.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol]);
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

        await using var uses = await MapFixture.CreateAsync();
        uses.Symbols.File = uses.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol]);
        await InspectAsync(uses, new() { StepCount = 3, Selection = File, IsAtNow = true });
        await uses.Page.ClickAsync("Symbols");
        await uses.ClickAsync("Run method, line 7");
        var used = await uses.Page.HtmlAsync();
        Assert.Equal(2, Regex.Count(FilePathTests.Unscoped(used), Regex.Escape(Parts("api/src/", "a.cs"))));
        Assert.Equal(2, Regex.Count(used, "branch-activity-panel__kind\">line 7</span>"));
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
        var second = new CodeSymbolResult(answer, CodeSymbolFreshness.Current, Enumerable.Repeat(Symbol, count).ToList());
        await using var fixture = await MapFixture.CreateAsync();
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(new() { ["Search"] = new BranchActivitySearch("run", 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context });
        var search = Assert.Single(fixture.Components.Created.OfType<BranchActivitySearchResults>());
        fixture.Symbols.Other = new(CodeSymbolAvailability.Failed);
        Assert.Equal("", await PressAsync(fixture, search, "Find symbols in the current code", hasFocus));
        fixture.Symbols.Other = second;
        Assert.Equal(expected, await PressAsync(fixture, search, "Try again", hasFocus, async () =>
        {
            Assert.Matches("<button(?![^>]* disabled)[^>]*aria-disabled=\"true\"[^>]*>Searching the code", await fixture.Page.HtmlAsync());
            await fixture.Page.ClickAsync("Searching the code...");
            Assert.Equal((2, 0), (fixture.Symbols.Asked.Count, fixture.Symbols.Cancelled));
        }));
        Assert.Equal(answer is CodeSymbolAvailability.Failed, (await fixture.Page.HtmlAsync()).Contains("Try again", StringComparison.Ordinal));

        await using var file = await MapFixture.CreateAsync();
        file.Symbols.File = new(CodeSymbolAvailability.Failed);
        await InspectAsync(file, Report(Info) with { Selection = File });
        await file.Page.ClickAsync("Symbols");
        var symbols = Assert.Single(file.Components.Created.OfType<BranchActivitySymbols>());
        file.Symbols.File = second;
        Assert.Equal(expected, await PressAsync(file, symbols, "Try again", hasFocus, async () =>
        {
            var html = await file.Page.HtmlAsync();
            Assert.Equal(hasFocus, Regex.IsMatch(html, "<button(?![^>]* disabled)[^>]*aria-disabled=\"true\"[^>]*>Try again"));
            if (hasFocus)
                await file.Page.ClickAsync("Try again");
            Assert.Equal((2, 0), (file.Symbols.Asked.Count, file.Symbols.Cancelled));
        }));
        Assert.Equal(answer is CodeSymbolAvailability.Failed, (await file.Page.HtmlAsync()).Contains("Try again", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CodeSymbolFreshness.NotVerified, "Show current symbols")]
    [InlineData(CodeSymbolFreshness.VerifiedForCommit, "Show uses in the current code")]
    public async Task The_focus_goes_from_a_button_that_shows_current_code_to_the_first_symbol(CodeSymbolFreshness freshness, string button)
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.File = new(CodeSymbolAvailability.Ok, freshness, [Symbol]);
        await InspectAsync(fixture, Report(Info, Earlier) with { Selection = File });
        await fixture.Page.ClickAsync("Symbols");
        var symbols = Assert.Single(fixture.Components.Created.OfType<BranchActivitySymbols>());
        Assert.Equal("symbol 0", await PressAsync(fixture, symbols, button, hasFocus: true));
        Assert.DoesNotContain(button, await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task A_browser_that_is_gone_when_the_focus_goes_on_is_no_error()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol]);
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
        fixture.Symbols.Other = new(CodeSymbolAvailability.Failed);
        Dictionary<string, object?> Parameters(string text) => new() { ["Search"] = new BranchActivitySearch(text, 0, -1, []), ["Script"] = fixture.Script, ["ContextId"] = Context };
        await fixture.Page.RenderAsync<BranchActivitySearchResults>(Parameters("run"));
        await fixture.Page.ClickAsync("Find symbols in the current code");
        fixture.Symbols.Other = new(CodeSymbolAvailability.Ok, CodeSymbolFreshness.Current, [Symbol]);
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

    private static readonly List<BranchActivityOutlineRow> Rows =
    [
        new() { RepositoryId = 1, Name = "api", Kind = BranchActivityNodeKind.Repository, CanExpand = true, IsExpanded = true, TouchedCount = 2, State = "Ready" },
        new() { RepositoryId = 1, Path = "src", Name = "src", Kind = BranchActivityNodeKind.Folder, Depth = 1, CanExpand = true, TouchedCount = 1 },
        new() { RepositoryId = 1, Path = "a.cs", Name = "a.cs", Kind = BranchActivityNodeKind.File, Depth = 1, Net = 2, Sign = 1, IsSelected = true },
        .. Enumerable.Range(2, 197).Select(i => new BranchActivityOutlineRow { RepositoryId = i, Name = "r" + i, Kind = BranchActivityNodeKind.Repository, State = "Failed" }),
    ];

    private static async Task<BranchActivityOutline> ListAsync(MapFixture fixture)
    {
        fixture.Browser.Answer("outline", args => new BranchActivityPart<BranchActivityOutlineRow>(Rows.Count, Rows.Skip((int)args[0]!).Take((int)args[1]!).ToList()));
        fixture.Browser.Answer("commits", _ => new BranchActivityPart<BranchActivityCommit>(1, [Moment with { IsCurrent = true }]));
        await fixture.Page.RenderAsync<BranchActivityOutline>(new() { ["Script"] = fixture.Script, ["Version"] = "1" });
        return Assert.Single(fixture.Components.Created.OfType<BranchActivityOutline>());
    }

    [Fact]
    public async Task The_outline_is_a_tree_and_a_list_of_commits_with_all_rows_in_pages()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("role=\"tree\"", html);
        Assert.Equal(100, Regex.Count(html, "role=\"treeitem\""));
        Assert.Matches("aria-level=\"2\"[^>]*aria-selected=\"true\"", html);
        Assert.Matches("aria-level=\"1\"[^>]*aria-expanded=\"true\"", html);
        Assert.Contains("1 - 100 of 200", html);
        Assert.Matches("<i class=\"bi bi-git\" aria-hidden=\"true\"></i></span>\\s*<span class=\"git-changes-tree__label\"[^>]*><bdi>api<", html);
        Assert.DoesNotContain("bi-box", html);
        Assert.Contains("Could not be read", html);
        // A file: the icon, the name, and the letter at the right edge, with its word for a screen reader. A repository has the number of its files there.
        Assert.Matches("<i class=\"bi bi-file-earmark\" aria-hidden=\"true\"></i></span>\\s*<span class=\"git-changes-tree__label\"[^>]*><bdi>a\\.cs</bdi></span>\\s*<span class=\"git-changes-tree__status git-changes-tree__status--renamed\" role=\"img\" aria-label=\"Modified, renamed\" title=\"Modified, renamed\"[^>]*>R</span>\\s*</div>", html);
        Assert.Matches("<bdi>api</bdi></span>\\s*<span class=\"branch-activity-outline__detail\">2 files</span>", html);

        await fixture.Page.ClickLabelledAsync("Rows after these");
        Assert.Contains("101 - 200 of 200", await fixture.Page.HtmlAsync());

        Task ShowAsync(string version) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["ShowsCommits"] = true })));
        await ShowAsync("1");
        html = await fixture.Page.HtmlAsync();
        Assert.Matches("role=\"option\"[^>]*aria-selected=\"true\"[^>]*aria-posinset=\"1\"", html);
        // A commit after this moment has a word, not only a paler color.
        Assert.DoesNotContain("Later", html);
        // The hashes stand at the end of the row, in one column.
        Assert.Matches("<span class=\"branch-activity-outline__detail\"><bdi>api</bdi></span>\\s*<code class=\"branch-activity-panel__sha\">0123456</code>\\s*</div>", html);
        fixture.Browser.Answer("commits", _ => new BranchActivityPart<BranchActivityCommit>(1, [Moment with { IsAhead = true }]));
        await ShowAsync("2");
        html = await fixture.Page.HtmlAsync();
        Assert.Matches("branch-activity-outline__commit--ahead\"[^>]*>\\s*<span class=\"visually-hidden\">Later,</span>", html);
        Assert.Single(Regex.Matches(html, "Later"));
    }

    [Fact]
    public async Task A_key_while_the_outline_turns_a_page_finds_a_row_that_is_there()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        TaskCompletionSource? held = null;
        var some = Rows.Take(103).ToList();
        fixture.Browser.Answer("outline", args => new BranchActivityPart<BranchActivityOutlineRow>(some.Count, some.Skip((int)args[0]!).Take((int)args[1]!).ToList()));
        fixture.Browser.Wait = name => name == "outline" && held is not null ? held.Task : Task.CompletedTask;
        async Task PressAsync(string key)
        {
            await fixture.OnPageAsync(() => outline.OnKeyAsync(new KeyboardEventArgs { Key = key }));
            await RenderAsync();
        }
        Task RenderAsync() => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = "1" })));
        await PressAsync("End");
        await PressAsync("Home");
        await PressAsync("End");
        Assert.Contains("101 - 103 of 103", await fixture.Page.HtmlAsync());

        // Back to the end of the first page, whose rows are not there yet: row 99 of three.
        held = new TaskCompletionSource();
        await PressAsync("ArrowUp");
        await PressAsync("ArrowUp");
        var turning = PressAsync("ArrowUp");
        fixture.Browser.Forget();
        await PressAsync("Enter");
        await PressAsync("ArrowRight");
        await PressAsync("ArrowLeft");
        await RenderAsync();
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("visit(99, \"\")", fixture.Browser.Commands);
        Assert.Contains("id=\"" + Regex.Match(html, "aria-activedescendant=\"([^\"]*)\"").Groups[1].Value + "\"", html);

        // Another key goes on from where it is going.
        var going = PressAsync("ArrowUp");
        held.SetResult();
        await Task.WhenAll(turning, going);
        html = await fixture.Page.HtmlAsync();
        Assert.Contains("1 - 100 of 103", html);
        Assert.Matches("aria-activedescendant=\"[^\"]*-98\"", html);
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

        // Row 150 is what the shown commit changed.
        fixture.Browser.Answer("outline", args => new BranchActivityPart<BranchActivityOutlineRow>(Rows.Count, Rows.Select((row, i) => row with { IsCurrent = i == 150 }).Skip((int)args[0]!).Take((int)args[1]!).ToList()));
        await FollowAsync("2", new(1, 150, false));
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("101 - 200 of 200", html);
        var id = Regex.Match(html, "id=\"([^\"]*-50)\"").Groups[1].Value;
        Assert.Contains($"revealFollowed(\"{id}\")", fixture.Browser.Commands);
        // The row of the keyboard is on the other page. Nothing takes its place, so a screen reader says nothing.
        Assert.Equal("", Active(html));

        // The same goal again is no movement, and one of the other list is not for this one.
        fixture.Browser.Forget();
        await FollowAsync("3", new(1, 150, false));
        await FollowAsync("3", new(2, 3, true));
        Assert.DoesNotContain(fixture.Browser.Commands, c => c.StartsWith("revealFollowed", StringComparison.Ordinal));
        Assert.Contains("101 - 200 of 200", await fixture.Page.HtmlAsync());

        // The first key goes on from where the list is.
        await PressAsync("ArrowDown");
        Assert.Equal("50", Active(await fixture.Page.HtmlAsync()));
        // A row keeps the mark of the keyboard when others come before it.
        fixture.Browser.Answer("outline", args => new BranchActivityPart<BranchActivityOutlineRow>(Rows.Count - 1, Rows.Skip(1).Skip((int)args[0]!).Take((int)args[1]!).ToList()));
        await FollowAsync("4", new(3, 149, false));
        Assert.Equal("49", Active(await fixture.Page.HtmlAsync()));
    }

    /// <summary>Following left the row of the keyboard behind, and the row that Home goes to is still being read: no row is there for a key that acts on one.</summary>
    [Theory]
    [InlineData("Enter")]
    [InlineData(" ")]
    [InlineData("ArrowRight")]
    [InlineData("ArrowLeft")]
    public async Task A_key_before_the_first_row_after_following_is_read_does_nothing(string key)
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        TaskCompletionSource? held = null;
        fixture.Browser.Wait = name => name == "outline" && held is not null ? held.Task : Task.CompletedTask;
        Task PressAsync(string pressed) => fixture.OnPageAsync(async () => { await outline.OnKeyAsync(new KeyboardEventArgs { Key = pressed }); await outline.SetParametersAsync(ParameterView.Empty); });
        await PressAsync("ArrowDown");
        await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = "2", ["Follow"] = new BranchActivityFollow(1, 150, false) })));
        Assert.DoesNotContain("aria-activedescendant", await fixture.Page.HtmlAsync());

        held = new TaskCompletionSource();
        var going = PressAsync("Home");
        fixture.Browser.Forget();
        await PressAsync(key);
        Assert.DoesNotContain(fixture.Browser.Commands, c => c.StartsWith("visit", StringComparison.Ordinal) || c.StartsWith("toggleOutline", StringComparison.Ordinal));

        held.SetResult();
        await going;
        Assert.Matches("aria-activedescendant=\"[^\"]*-0\"", await fixture.Page.HtmlAsync());
    }

    /// <summary>Enter in the search selects a file on another page of the list: the keys go on from there, not from where they were.</summary>
    [Fact]
    public async Task The_keyboard_starts_at_what_was_selected_elsewhere()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        Task FollowAsync(string version, BranchActivityFollow? follow) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Follow"] = follow })));
        Task PressAsync(string key) => fixture.OnPageAsync(async () => { await outline.OnKeyAsync(new KeyboardEventArgs { Key = key }); await outline.SetParametersAsync(ParameterView.Empty); });
        static string Active(string html) => Regex.Match(html, "aria-activedescendant=\"[^\"]*-(\\d+)\"").Groups[1].Value;
        await PressAsync("ArrowDown");

        await FollowAsync("2", new(1, 150, false, IsSelection: true));
        Assert.Equal("50", Active(await fixture.Page.HtmlAsync()));
        await PressAsync("ArrowDown");
        Assert.Equal("51", Active(await fixture.Page.HtmlAsync()));

        // Also on the page where the row of the keyboard is.
        await FollowAsync("3", new(2, 110, false, IsSelection: true));
        Assert.Equal("10", Active(await fixture.Page.HtmlAsync()));
        fixture.Browser.Forget();
        await PressAsync("Enter");
        Assert.Contains("visit(109, \"\")", fixture.Browser.Commands);
    }

    /// <summary>A selection on another page that is still being read, and then the work goes on: the keyboard is not taken to a row that nobody chose.</summary>
    [Fact]
    public async Task Following_that_overtakes_a_selection_does_not_move_the_keyboard()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        Task FollowAsync(string version, BranchActivityFollow? follow) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["Follow"] = follow })));
        await fixture.OnPageAsync(() => outline.OnKeyAsync(new KeyboardEventArgs { Key = "ArrowDown" }));

        var held = new TaskCompletionSource();
        fixture.Browser.Wait = name => name == "outline" ? held.Task : Task.CompletedTask;
        var first = FollowAsync("2", new(1, 150, false, IsSelection: true));
        var second = FollowAsync("3", new(2, 160, false));
        held.SetResult();
        await Task.WhenAll(first, second);
        await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.Empty));

        // The row of the keyboard is on the page before, so none is marked here.
        Assert.DoesNotMatch("aria-activedescendant=\"[^\"]+\"", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task The_outline_says_that_it_shows_only_what_was_searched_for()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        Assert.DoesNotContain("role=\"status\"", await fixture.Page.HtmlAsync());
        async Task<string> SearchAsync(string version, bool commits, BranchActivitySearch? search)
        {
            await fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Script"] = fixture.Script, ["Version"] = version, ["ShowsCommits"] = commits, ["Search"] = search })));
            return await fixture.Page.HtmlAsync();
        }

        Assert.Matches("role=\"status\"[^>]*>Only what matches: 1,250 files</p>", await SearchAsync("2", false, new("view", 9, -1, [], 1250, 1)));
        Assert.Matches("role=\"status\"[^>]*>Only what matches: 1 commit</p>", await SearchAsync("2", true, new("view", 9, -1, [], 1250, 1)));
        fixture.Browser.Answer("outline", _ => new BranchActivityPart<BranchActivityOutlineRow>(0, []));
        var html = await SearchAsync("3", false, new("x", 0, -1, []));
        Assert.Matches("role=\"status\"[^>]*>Nothing matches\\.</p>", html);
        Assert.DoesNotContain("Nothing to list yet", html);
        Assert.DoesNotContain("role=\"status\"", await SearchAsync("4", false, null));
    }

    [Fact]
    public async Task Nothing_matches_is_said_only_after_the_list_was_read()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var outline = await ListAsync(fixture);
        fixture.Browser.Answer("outline", _ => new BranchActivityPart<BranchActivityOutlineRow>(0, []));
        Task ShowAsync(string version, bool commits, string text = "x") => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?>
            { ["Script"] = fixture.Script, ["Version"] = version, ["ShowsCommits"] = commits, ["Search"] = new BranchActivitySearch(text, 1, -1, [], 0, 1) })));
        await ShowAsync("2", false);
        Assert.Contains("Nothing matches.", await fixture.Page.HtmlAsync());

        var answer = new TaskCompletionSource();
        fixture.Browser.Wait = name => name == "commits" ? answer.Task : Task.CompletedTask;
        var shown = ShowAsync("3", true);
        Assert.DoesNotContain("Nothing matches.", await fixture.Page.HtmlAsync());
        answer.SetResult();
        await shown;
        Assert.Contains("Only what matches: 1 commit", await fixture.Page.HtmlAsync());

        // The rows of another text say nothing about this one.
        fixture.Browser.Wait = null;
        await ShowAsync("4", false);
        Assert.Contains("Nothing matches.", await fixture.Page.HtmlAsync());
        answer = new TaskCompletionSource();
        fixture.Browser.Wait = name => name == "outline" ? answer.Task : Task.CompletedTask;
        shown = ShowAsync("5", false, "y");
        Assert.DoesNotContain("Nothing matches.", await fixture.Page.HtmlAsync());
        answer.SetResult();
        await shown;
        Assert.Contains("Nothing matches.", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task Another_text_begins_at_the_first_row_and_without_one_the_list_is_where_it_was()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var many = Enumerable.Range(0, 250).Select(i => new BranchActivityOutlineRow { RepositoryId = 1, Path = "f" + i, Name = "f" + i, Kind = BranchActivityNodeKind.File, Depth = 1 }).ToList();
        fixture.Browser.Answer("outline", args => new BranchActivityPart<BranchActivityOutlineRow>(many.Count, many.Skip((int)args[0]!).Take((int)args[1]!).ToList()));
        await fixture.Page.RenderAsync<BranchActivityOutline>(new() { ["Script"] = fixture.Script, ["Version"] = "1" });
        var outline = Assert.Single(fixture.Components.Created.OfType<BranchActivityOutline>());
        await fixture.OnPageAsync(() => outline.OnKeyAsync(new() { Key = "End" }));
        Task ShowAsync(string version, string? text, BranchActivityFollow? follow = null) => fixture.OnPageAsync(() => outline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?>
            { ["Script"] = fixture.Script, ["Version"] = version, ["Search"] = text is null ? null : new BranchActivitySearch(text, 250, -1, [], 250), ["Follow"] = follow })));
        string LastRead() => fixture.Browser.Commands.Last(c => c.StartsWith("outline(", StringComparison.Ordinal));
        Assert.Equal("outline(200, 100)", LastRead());

        await ShowAsync("2", "f");
        Assert.Equal("outline(0, 100)", LastRead());
        await fixture.OnPageAsync(() => outline.OnKeyAsync(new() { Key = "End" }));
        await ShowAsync("3", "f1");
        Assert.Equal("outline(0, 100)", LastRead());
        await ShowAsync("4", null);
        Assert.Equal("outline(200, 100)", LastRead());
        Assert.Matches("branch-activity-outline__active[^>]*>(?:(?!role=\"treeitem\").)*<bdi>f249</bdi>", (await fixture.Page.HtmlAsync()).ReplaceLineEndings(" "));

        // A goal that comes with the text wins.
        await ShowAsync("5", "f", new(7, 120, false, true));
        Assert.Equal("outline(100, 100)", LastRead());
    }

    /// <summary>The empty place of an arrow belongs to the row: a click on it selects the file.</summary>
    [Fact]
    public async Task Only_an_arrow_keeps_the_click_from_the_row()
    {
        await using var fixture = await MapFixture.CreateAsync();
        await ListAsync(fixture);

        var arrows = Regex.Matches((await fixture.Page.HtmlAsync()).ReplaceLineEndings(" "), "<span class=\"git-changes-tree__toggle\"([^>]*)>\\s*(<i )?");

        Assert.Contains(arrows, a => a.Groups[2].Success);
        Assert.Contains(arrows, a => !a.Groups[2].Success);
        Assert.All(arrows, a => Assert.Equal(a.Groups[2].Success, a.Groups[1].Value.Contains("stopPropagation", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task What_the_shown_commit_changed_is_marked_in_the_outline()
    {
        await using var fixture = await MapFixture.CreateAsync();
        fixture.Browser.Answer("outline", _ => new BranchActivityPart<BranchActivityOutlineRow>(2, [Rows[1], Rows[2] with { IsCurrent = true, IsSelected = false }]));
        await fixture.Page.RenderAsync<BranchActivityOutline>(new() { ["Script"] = fixture.Script, ["Version"] = "1", ["Follow"] = new BranchActivityFollow(7, 1, false) });

        var html = await fixture.Page.HtmlAsync();

        Assert.Single(Regex.Matches(html, "git-changes-tree__row--current"));
        Assert.Matches("git-changes-tree__row--current[^>]*>(?:(?!role=\"treeitem\").)*a\\.cs", html.ReplaceLineEndings(" "));
        // What was followed before this list came is not a movement now; the script says where to go.
        Assert.DoesNotContain(fixture.Browser.Commands, c => c.StartsWith("revealFollowed", StringComparison.Ordinal));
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
            return active + " " + string.Join(" ", fixture.Browser.Commands.Where(c => !c.StartsWith("reveal", StringComparison.Ordinal) && !c.StartsWith("outline", StringComparison.Ordinal)));
        }

        Assert.Equal("1 ", await PressAsync("ArrowDown"));
        Assert.Equal("1 toggleOutline(1, \"src\")", await PressAsync("ArrowRight"));
        Assert.Equal("0 ", await PressAsync("ArrowLeft"));
        Assert.Equal("0 toggleOutline(1, \"\")", await PressAsync("ArrowLeft"));
        Assert.Equal("1 ", await PressAsync("ArrowRight"));
        Assert.Equal("1 visit(1, \"src\")", await PressAsync("Enter"));
        Assert.Equal("99 ", await PressAsync("End"));
        Assert.Contains("101 - 200", await fixture.Page.HtmlAsync());
        Assert.Equal("0 ", await PressAsync("Home"));
        Assert.Contains("1 - 100", await fixture.Page.HtmlAsync());
        Assert.Equal("10 ", await PressAsync("PageDown"));
        Assert.Equal("0 ", await PressAsync("PageUp"));
        Assert.Equal("0 ", await PressAsync("ArrowUp"));
    }
}
