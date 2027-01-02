using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Data;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;
using static GrayMoon.App.Tests.Changes.ChangesPageMutationTests;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// While there is a text in the search, a button that takes more than one file takes only those that the search found, and says how many. The person looked at
/// a list of four files and staged forty.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ChangesPageFoundFilesTests
{
    /// <summary>The search for "alpha" finds four of the changed files and one of the staged ones.</summary>
    private static readonly GitChangeEntry[] First =
        [Changed("src/alpha.cs"), Changed("src/b.cs"), Changed("src/deep/alpha2.cs"), Changed("zoo/alpha3.cs"), Staged("lib/alpha4.cs"), Staged("lib/c.cs")];

    private static readonly GitChangeEntry[] Second = [Changed("alpha5.cs"), Changed("x.txt")];

    public static readonly TheoryData<string, string, GitChangeOperationScope, string> Ways = new()
    {
        { "stage folder", "StageAsync", GitChangeOperationScope.Folder, "src/alpha.cs,src/deep/alpha2.cs" },
        { "stage repository", "StageAsync", GitChangeOperationScope.Folder, "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs" },
        { "stage all", "StageAsync", GitChangeOperationScope.Folder, "alpha5.cs|src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs" },
        { "unstage folder", "UnstageAsync", GitChangeOperationScope.Folder, "lib/alpha4.cs" },
        { "unstage repository", "UnstageAsync", GitChangeOperationScope.Folder, "lib/alpha4.cs" },
        { "unstage all", "UnstageAsync", GitChangeOperationScope.Folder, "lib/alpha4.cs" },
        { "discard folder", "DiscardAsync", GitChangeOperationScope.Folder, "src/alpha.cs,src/deep/alpha2.cs" },
        { "discard repository", "DiscardAsync", GitChangeOperationScope.Repository, "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs" },
        { "discard all", "DiscardAsync", GitChangeOperationScope.Repository, "alpha5.cs|src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs" },
    };

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task It_takes_only_the_found_files(string way, string method, GitChangeOperationScope scope, string expected)
    {
        await using var page = await OpenAsync();
        await SearchAsync(page);

        await TakeAsync(page, way, expected.Split('|').Length);

        AssertTaken(page, method, scope, expected);
    }

    /// <summary>In a large inventory the page has one file of the search, and the others are still to be scrolled to.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task It_takes_the_found_files_whose_rows_are_not_read_yet(string way, string method, GitChangeOperationScope scope, string expected)
    {
        await using var page = await OpenAsync(isLarge: true);
        await SearchAsync(page);
        // The next page does not come, so the rows are those of the first two files.
        page.Reads.Answers["SearchEntriesAsync"] = _ => throw new IOException("database is locked");

        await TakeAsync(page, way, expected.Split('|').Length);

        AssertTaken(page, method, scope, expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task It_takes_the_found_files_of_closed_folders(bool isLarge)
    {
        await using var page = await OpenAsync(isLarge, pageSize: 200);
        await SearchAsync(page);
        var row = page.WorkingRows.Single(r => r.Kind == GitChangesTreeRowKind.Repository && !r.IsStagedSection && r.WorkspaceRepositoryId == page.Ctx.WorkspaceRepositoryId);
        await page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(row));
        Assert.DoesNotContain(page.WorkingRows, r => r.FilePath == "src/alpha.cs");

        await TakeAsync(page, "stage repository", 1);

        AssertTaken(page, "StageAsync", GitChangeOperationScope.Folder, "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_buttons_say_how_many_found_files_they_take(bool isLarge)
    {
        await using var page = await OpenAsync(isLarge, pageSize: 200);

        await SearchAsync(page);
        var html = await page.Renderer.HtmlAsync();

        Assert.Equal(
            ["Unstage 1 found file", "Unstage 1 found file", "Unstage 1 found file"],
            TitlesOf(html, "Unstage").Where(t => t.Contains("found", StringComparison.Ordinal)));
        // The section, the repositories and the folders, as they stand below each other.
        Assert.Equal(
            ["Stage 4 found files", "Stage 3 found files", "Stage 2 found files", "Stage 1 found file", "Stage 1 found file", "Stage 1 found file"],
            TitlesOf(html, "Stage").Where(t => t.Contains("found", StringComparison.Ordinal)));
        Assert.Equal(
            ["Undo 4 found files", "Undo 3 found files", "Undo 2 found files", "Undo 1 found file", "Undo 1 found file", "Undo 1 found file"],
            TitlesOf(html, "Undo").Where(t => t.Contains("found", StringComparison.Ordinal)));
        Assert.Contains("aria-label=\"Stage 4 found files\"", html);
        Assert.DoesNotContain("Stage all items in Changed", html);

        await page.TypeInSearchAsync("");
        html = await page.WhenAsync(h => !h.Contains("found file", StringComparison.Ordinal) && h.Contains("Stage all items in Changed", StringComparison.Ordinal));
        Assert.Contains("Undo all changes in Changed", html);
    }

    /// <summary>The list shows the files of the text before, or all of them: a press would take what nobody sees.</summary>
    [Theory]
    [InlineData("stage all")]
    [InlineData("stage repository")]
    [InlineData("unstage all")]
    [InlineData("discard repository")]
    [InlineData("discard all")]
    public async Task Nothing_is_taken_while_the_search_runs(string way)
    {
        await using var page = await OpenAsync(isLarge: true);
        await SearchAsync(page);
        var held = page.Hold<GitChangesSearchPage>();
        page.Reads.Answers["SearchEntriesAsync"] = _ => held.Task;

        await page.TypeInSearchAsync("alpha2");
        // Also before the question is asked: the page waits for the next letter.
        Assert.Contains("title=\"Stage: the search is not complete\"", ButtonsOff(await page.Renderer.HtmlAsync()));
        await StartAsync(page, way);
        await page.UntilAsync(() => page.Reads.Named("SearchEntriesAsync").Any(a => (string)a[2]! == "alpha2"), "the search");
        Assert.Contains("title=\"Stage: the search is not complete\"", ButtonsOff(await page.Renderer.HtmlAsync()));
        await StartAsync(page, way);

        await page.WaitForEarlierJobsAsync();
        Assert.Empty(page.Mutations);
        Assert.DoesNotContain("modal-dialog", await page.Renderer.HtmlAsync());
    }

    /// <summary>The first letters: the list shows all files then, and a press must not take all of them.</summary>
    [Theory]
    [InlineData("stage all")]
    [InlineData("unstage all")]
    [InlineData("stage folder")]
    [InlineData("discard all")]
    public async Task Nothing_is_taken_while_the_first_search_runs(string way)
    {
        await using var page = await OpenAsync(isLarge: true, pageSize: 200);
        foreach (var kind in new[] { GitChangesTreeRowKind.Repository, GitChangesTreeRowKind.Folder })
            await page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.WorkingRows.First(r => r.Kind == kind && !r.IsStagedSection && r.WorkspaceRepositoryId == page.Ctx.WorkspaceRepositoryId)));
        var held = page.Hold<GitChangesSearchPage>();
        page.Reads.Answers["SearchEntriesAsync"] = _ => held.Task;
        await page.TypeInSearchAsync("alpha");
        await page.UntilAsync(() => page.Reads.Named("SearchEntriesAsync").Any(), "the search");

        await StartAsync(page, way);

        await page.WaitForEarlierJobsAsync();
        Assert.Empty(page.Mutations);
        var html = await page.Renderer.HtmlAsync();
        Assert.DoesNotContain("modal-dialog", html);
        Assert.Contains("title=\"Stage: the search is not complete\"", ButtonsOff(html));
        Assert.DoesNotContain("hidden by the search", html);
    }

    // ---- a scan or a commit comes in between

    /// <summary>The list has the files of before, and the repository those of now: nothing is taken and nothing is counted until the search is read again.</summary>
    [Theory]
    [InlineData("stage all")]
    [InlineData("stage repository")]
    [InlineData("discard all")]
    public async Task Nothing_is_taken_while_the_search_is_read_again_after_a_scan(string way)
    {
        await using var page = await OpenAsync(isLarge: true, pageSize: 200);
        await SearchAsync(page);
        var again = page.Hold();
        page.Reads.Answers["SearchEntriesAsync"] = args => ReadAgainAsync(args);

        await page.ScanAsync(files: [Changed("src/alpha.cs"), Changed("src/b.cs")]);
        await page.UntilAsync(() => page.Reads.Named("SearchEntriesAsync").Count == 2, "the search is read again");
        await page.OnPageAsync(() => page.Header.FilterQueryChanged.InvokeAsync("alpha")); // the page is drawn
        var html = await page.Renderer.HtmlAsync();
        Assert.Contains("title=\"Stage: the search is not complete\"", ButtonsOff(html));
        Assert.DoesNotContain("hidden by the search", html);
        await StartAsync(page, way);
        await page.WaitForEarlierJobsAsync();
        Assert.Empty(page.Mutations);

        again.SetResult();
        await page.WhenAsync(h => h.Contains("Stage 2 found files", StringComparison.Ordinal) && h.Contains("2 files are hidden by the search", StringComparison.Ordinal));
        await TakeAsync(page, "stage all", 2);
        AssertTaken(page, "StageAsync", GitChangeOperationScope.Folder, "alpha5.cs|src/alpha.cs");

        async Task<GitChangesSearchPage> ReadAgainAsync(object?[] args)
        {
            await again.Task;
            return await page.Get<WorkspaceGitChangesReadService>().SearchEntriesAsync(
                (int)args[0]!, (GrayMoon.Application.Features.WorkspaceFeatureContextId)args[1]!, (string?)args[2], (string?)args[3], (int)args[4]!, (CancellationToken)args[5]!);
        }
    }

    [Fact]
    public async Task When_the_search_cannot_be_read_again_after_a_scan_the_page_says_so_and_takes_nothing()
    {
        await using var page = await OpenAsync(isLarge: true, pageSize: 200);
        await SearchAsync(page);
        page.Reads.Answers["SearchEntriesAsync"] = _ => throw new IOException("database is locked");

        await page.ScanAsync(files: [Changed("src/alpha.cs"), Changed("src/b.cs")]);

        var html = await page.WhenAsync(h => h.Contains("The search failed", StringComparison.Ordinal));
        Assert.Contains("Try again", html);
        Assert.DoesNotContain("hidden by the search", html);
        await StartAsync(page, "stage all");
        await page.WaitForEarlierJobsAsync();
        Assert.Empty(page.Mutations);

        page.Reads.Answers.Remove("SearchEntriesAsync");
        await page.ScanAsync(files: [Changed("src/alpha.cs")]);
        await page.WhenAsync(h => h.Contains("Stage 2 found files", StringComparison.Ordinal));
    }

    /// <summary>The set is that of the click. The work begins later.</summary>
    [Theory]
    [InlineData(false, "stage folder", "src/alpha.cs,src/deep/alpha2.cs")]
    [InlineData(false, "stage repository", "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs")]
    [InlineData(true, "stage repository", "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs")]
    [InlineData(false, "stage all", "alpha5.cs|src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs")]
    [InlineData(true, "stage all", "alpha5.cs|src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs")]
    [InlineData(false, "unstage repository", "lib/alpha4.cs")]
    [InlineData(true, "unstage all", "lib/alpha4.cs")]
    public async Task Another_text_and_a_scan_between_the_press_and_the_work_change_nothing(bool isLarge, string way, string expected)
    {
        await using var page = await OpenAsync(isLarge, pageSize: 200);
        await SearchAsync(page);
        var happened = 0;
        page.WhenThePathIsRead(async () =>
        {
            if (Interlocked.Increment(ref happened) > 1)
                return;
            await page.TypeInSearchAsync("b.cs");
            await page.ScanAsync(files: [.. First, Changed("src/alpha-late.cs"), Staged("lib/alpha-late.cs")]);
        });

        await TakeAsync(page, way, expected.Split('|').Length);

        Assert.NotEqual(0, happened);
        AssertTaken(page, way.StartsWith("unstage", StringComparison.Ordinal) ? "UnstageAsync" : "StageAsync", GitChangeOperationScope.Folder, expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upper_and_lower_case_find_the_same(bool isLarge)
    {
        await using var page = await OpenAsync(isLarge);
        await SearchAsync(page, "ALPHA");

        await TakeAsync(page, "stage repository", 1);

        AssertTaken(page, "StageAsync", GitChangeOperationScope.Folder, "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs");
    }

    /// <summary>A part of it is staged: it is in both sections, and each button takes it for its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_in_both_sections_is_taken_in_each(bool isLarge)
    {
        GitChangeEntry both = new() { Path = "src/alpha.cs", IndexChange = GitChangeKind.Modified, WorktreeChange = GitChangeKind.Modified };
        await using var page = await OpenAsync(isLarge, files: [both, Changed("src/b.cs"), Staged("src/c.cs")]);
        await SearchAsync(page);
        Assert.Contains(">1 file is hidden by the search<", await page.Renderer.HtmlAsync());

        await TakeAsync(page, "stage repository", 1);
        await TakeAsync(page, "unstage repository", 2);

        AssertTaken(page, "StageAsync", GitChangeOperationScope.Folder, "src/alpha.cs");
        AssertTaken(page, "UnstageAsync", GitChangeOperationScope.Folder, "src/alpha.cs");
    }

    /// <summary>The files there are those of a commit. The search of the working files says nothing about them.</summary>
    [Fact]
    public async Task At_a_commit_no_button_speaks_of_found_files()
    {
        await using var page = await OpenAsync();
        await SearchAsync(page);
        var row = page.WorkingRows.First(r => r.Kind == GitChangesTreeRowKind.Section);
        Assert.Equal(new GitChangesFoundAction(1), FoundActionOf(row));

        await page.GoToCommitAsync();

        Assert.Null(FoundActionOf(row));
        Assert.DoesNotContain(" found path", await page.Renderer.HtmlAsync());

        GitChangesFoundAction? FoundActionOf(GitChangesTreeRow of) => page.List.FoundActionOf(of, GitChangesRowAction.CopyPaths);
    }

    [Theory]
    [InlineData(false, "discard repository")]
    [InlineData(true, "discard repository")]
    [InlineData(false, "discard all")]
    [InlineData(true, "discard all")]
    public async Task Another_text_while_the_question_is_open_does_not_change_what_is_undone(bool isLarge, string way)
    {
        await using var page = await OpenAsync(isLarge);
        await SearchAsync(page);
        await StartAsync(page, way);
        var html = await page.WhenAsync(h => h.Contains("modal-dialog", StringComparison.Ordinal));
        Assert.Contains(way == "discard all" ? "Undo changes to 4 found files across 2 repositories?" : "Undo changes to 3 files?", html);
        Assert.DoesNotContain("src/b.cs", html[html.IndexOf("modal-dialog", StringComparison.Ordinal)..]);

        await page.TypeInSearchAsync("b.cs");
        await AnswerAsync(page, way);

        await page.UntilAsync(() => page.Mutations.Count == (way == "discard all" ? 2 : 1) && !page.IsJobRunning, "the undo");
        AssertTaken(page, "DiscardAsync", GitChangeOperationScope.Repository, way == "discard all" ? "alpha5.cs|src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs" : "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs");
    }

    /// <summary>A found repository name finds all files of the repository, as the list shows them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_name_of_a_repository_finds_all_of_its_files(bool isLarge)
    {
        await using var page = await OpenAsync(isLarge);
        await SearchAsync(page, "second");

        await TakeAsync(page, "stage all", 1);

        AssertTaken(page, "StageAsync", GitChangeOperationScope.Folder, "alpha5.cs,x.txt");
    }

    /// <summary>Git does not list what is in it, and it is usually a repository of its own: its row has no action, and the rows above it do not take it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_found_folder_that_git_does_not_list_is_not_taken(bool isLarge)
    {
        await using var page = await OpenAsync(isLarge, files: [Changed("src/alpha.cs"), new() { Path = "src/alpha-nested/", IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Untracked }]);
        await SearchAsync(page);
        // The section, the repository and its folder say it.
        Assert.Equal(["Stage 2 found files, 1 untracked folder is left out", "Stage 1 found file, 1 untracked folder is left out", "Stage 1 found file, 1 untracked folder is left out", "Stage 1 found file"],
            TitlesOf(await page.Renderer.HtmlAsync(), "Stage").Where(t => t.Contains("found", StringComparison.Ordinal)));

        await TakeAsync(page, "stage repository", 1);

        AssertTaken(page, "StageAsync", GitChangeOperationScope.Folder, "src/alpha.cs");
    }

    [Theory]
    [InlineData("stage all", "Stage 3 found files")]
    [InlineData("discard all", "Undo 3 found files")]
    public async Task A_read_only_repository_is_left_out_of_all_and_of_its_number(string way, string title)
    {
        await using var page = await OpenAsync(secondIsReadOnly: true);
        await SearchAsync(page);
        Assert.Contains($"title=\"{title}\"", await page.Renderer.HtmlAsync());

        await TakeAsync(page, way, 1);

        AssertTaken(page, way == "stage all" ? "StageAsync" : "DiscardAsync", way == "stage all" ? GitChangeOperationScope.Folder : GitChangeOperationScope.Repository,
            "src/alpha.cs,src/deep/alpha2.cs,zoo/alpha3.cs");
    }

    /// <summary>The button copies what the list shows, as the others take it. To copy changes nothing, so a folder that Git does not list and a repository that is read only are in it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copy_takes_the_found_paths(bool isLarge)
    {
        await using var page = await OpenAsync(isLarge, pageSize: 200, secondIsReadOnly: true,
            files: [Changed("src/alpha.cs"), Changed("src/b.cs"), new() { Path = "zoo/alpha-nested/", IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Untracked }]);
        await SearchAsync(page);
        Assert.Equal(["Copy 3 found paths", "Copy 2 found paths", "Copy 1 found path", "Copy 1 found path", "Copy 1 found path"],
            TitlesOf(await page.Renderer.HtmlAsync(), "Copy").Where(t => t.Contains("found", StringComparison.Ordinal)));

        await page.OnPageAsync(() => page.Tree.OnCopyPath.InvokeAsync(page.Tree.Rows.Single(r => r.Kind == GitChangesTreeRowKind.Section)));

        var copied = (string)Assert.Single(page.Browser.Calls, c => c.Name == "navigator.clipboard.writeText").Args[0]!;
        Assert.Equal(["src\\alpha.cs", "zoo\\alpha-nested\\", "second\\alpha5.cs"], copied.Split('\n').Zip(["src", "zoo", "second"], (path, from) => path[path.LastIndexOf(from + "\\", StringComparison.Ordinal)..]));
    }

    [Fact]
    public async Task Copy_is_off_while_the_search_runs()
    {
        await using var page = await OpenAsync(isLarge: true);
        await SearchAsync(page);
        var held = page.Hold<GitChangesSearchPage>();
        page.Reads.Answers["SearchEntriesAsync"] = _ => held.Task;

        await page.TypeInSearchAsync("alpha2");
        Assert.Contains("title=\"Copy: the search is not complete\"", ButtonsOff(await page.Renderer.HtmlAsync()));
        await page.OnPageAsync(() => page.Tree.OnCopyPath.InvokeAsync(page.Tree.Rows.First(r => r.Kind == GitChangesTreeRowKind.Section)));

        Assert.DoesNotContain(page.Browser.Calls, c => c.Name == "navigator.clipboard.writeText");
    }

    // ---- the commit takes what it always takes, and says what is not seen of it

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_page_says_how_many_files_of_the_commit_the_search_hides(bool isLarge)
    {
        await using var page = await OpenAsync(isLarge);
        Assert.DoesNotContain("hidden by the search", await page.Renderer.HtmlAsync());

        await SearchAsync(page); // two are staged, so the commit takes them
        Assert.Contains(">1 file is hidden by the search<", await page.Renderer.HtmlAsync());

        await page.ScanAsync(files: [Changed("src/alpha.cs"), Changed("src/b.cs"), Changed("src/c.cs")]);
        await page.WhenAsync(h => h.Contains(">3 files are hidden by the search<", StringComparison.Ordinal)); // x.txt of the other repository too

        await page.TypeInSearchAsync("repo:second or repo:graymoon");
        await page.WhenAsync(h => h.Contains("src", StringComparison.Ordinal) && !h.Contains("hidden by the search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_a_read_only_repository_has_is_not_hidden_from_a_commit_that_does_not_take_it()
    {
        await using var page = await OpenAsync(files: [Changed("src/alpha.cs"), Changed("src/b.cs")], secondIsReadOnly: true);

        await SearchAsync(page);

        Assert.Contains(">1 file is hidden by the search<", await page.Renderer.HtmlAsync());
    }

    private static async Task<ChangesPageFixture> OpenAsync(bool isLarge = false, int pageSize = 2, GitChangeEntry[]? files = null, bool secondIsReadOnly = false)
    {
        var page = await CreateAsync();
        if (isLarge)
        {
            var options = page.Ctx.Resolve<IOptions<GitChangesOptions>>().Value;
            (options.FullHydrationMaxEntries, options.TreePageSize) = (0, pageSize);
        }

        await page.ScanAsync(files: files ?? First);
        await page.AddRepositoryAsync("second", page.Workspace, Second);
        if (secondIsReadOnly)
        {
            await using var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.Repository!.RepositoryName == "second");
            link.IsReference = link.SharedIsReference = true;
            await db.SaveChangesAsync();
        }

        await page.OpenListAsync();
        return page;
    }

    private static async Task SearchAsync(ChangesPageFixture page, string text = "alpha")
    {
        await page.TypeInSearchAsync(text);
        await page.UntilAsync(() => page.WorkingRows.Any(r => r.Kind == GitChangesTreeRowKind.File) && page.WorkingRows.All(r => r.FilePath is null or not "src/b.cs")
            && page.WorkingRows.Any(r => r.FilePath is not null), "the found files");
    }

    private static async Task TakeAsync(ChangesPageFixture page, string way, int repositories)
    {
        await StartAsync(page, way);
        await AnswerAsync(page, way);
        await page.UntilAsync(() => page.Mutations.Count == repositories && !page.IsJobRunning, way);
    }

    private static void AssertTaken(ChangesPageFixture page, string method, GitChangeOperationScope scope, string expected)
    {
        var calls = page.Operations.Named(method);
        Assert.All(calls, args => Assert.Equal(scope, args[3]));
        Assert.Equal(expected, string.Join('|', calls
            .Select(args => string.Join(',', (IReadOnlyList<string>)args[method == "DiscardAsync" ? 5 : 4]!))
            .Order(StringComparer.Ordinal)));
    }

    private static List<string> TitlesOf(string html, string verb) =>
        [.. System.Text.RegularExpressions.Regex.Matches(html, $"title=\"({verb} [^\"]*)\"").Select(m => m.Groups[1].Value)];

    /// <summary>The buttons of the tree that take no press.</summary>
    private static string ButtonsOff(string html) =>
        string.Join('\n', System.Text.RegularExpressions.Regex.Matches(html, "<button[^>]*git-changes-tree__action-btn[^>]* disabled[^>]*>").Select(m => m.Value));
}
