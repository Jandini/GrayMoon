using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components.Web;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What the page kept from the views before it: the questions, what is there again after another context, and the keys of the search.</summary>
[Trait("Category", "Slow")]
public sealed class ChangesPageKeptTests
{
    private const string FileName = "src/a.cs";

    private static ChangesPageState State(ChangesPageFixture page) => page.Field<ChangesPageState>("_page");

    private static async Task<ChangesPageFixture> OpenAsync(string branch = "feature/x")
    {
        var page = await CreateAsync();
        await page.ScanAsync(null, branch, Changed(FileName));
        await page.OpenListAsync();
        return page;
    }

    // ---- questions

    /// <summary>A press of each button of the dialog, by its text.</summary>
    [Theory]
    [InlineData("Cancel", 0)]
    [InlineData("Undo", 1)]
    public async Task Undo_asks_first_and_does_only_what_was_answered(string answer, int changes)
    {
        await using var page = await OpenAsync();
        await ChangesPageMutationTests.StartAsync(page, "discard file");

        Assert.Contains("Undo changes to 1 file?", Dialog(await page.Renderer.HtmlAsync()), StringComparison.Ordinal);
        Assert.Empty(page.Mutations);
        await page.Renderer.ClickAsync(answer);

        await page.UntilAsync(() => page.Mutations.Count == changes, "what was answered");
        await page.WaitForEarlierJobsAsync();
        Assert.Equal(changes, page.Mutations.Count);
        Assert.Equal("", Dialog(await page.Renderer.HtmlAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_to_the_default_branch_asks_first_and_names_the_repository(bool isAgreed)
    {
        await using var page = await OpenAsync("main");
        await page.CallAsync("OnWorkspaceCommitMessageInput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Message" }, page.Field<int>("_commitMessageBoxKey"));
        await ChangesPageMutationTests.StartAsync(page, "commit on the default branch");

        var dialog = Dialog(await page.Renderer.HtmlAsync());
        Assert.Contains("on their default branch", dialog, StringComparison.Ordinal);
        Assert.Contains("main", dialog, StringComparison.Ordinal);
        Assert.Empty(page.Mutations);
        await page.CallAsync(isAgreed ? "OnDefaultBranchWarningProceedAsync" : "CloseDefaultBranchWarningModal");

        await page.UntilAsync(() => page.Mutations.Count == (isAgreed ? 1 : 0), "what was answered");
        await page.WaitForEarlierJobsAsync();
        Assert.Equal(isAgreed ? ["CommitAsync"] : [], page.Mutations);
        Assert.Equal("", Dialog(await page.Renderer.HtmlAsync()));
    }

    private static string Dialog(string html) => html.IndexOf("modal-dialog", StringComparison.Ordinal) is >= 0 and var at ? html[at..] : "";

    [Fact]
    public async Task A_question_is_not_taken_away_when_the_changes_are_gone_and_its_answer_counts()
    {
        await using var page = await OpenAsync();
        await ChangesPageMutationTests.StartAsync(page, "discard file");

        await page.ScanAsync();
        await page.WhenKnownAsync(s => s.UncommittedFiles == 0, "that nothing is changed");
        Assert.NotEqual("", Dialog(await page.Renderer.HtmlAsync()));

        await page.CallAsync("OnConfirmModalYesAsync");
        await page.UntilAsync(() => page.Mutations.Count == 1, "it is done");
    }

    // ---- what is there again

    /// <summary>The file, its side, and whether the map was shown over it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_open_file_is_back_after_another_context_and_back(bool isMapShown)
    {
        await using var page = await CreateAsync();
        page.KeepInBrowser();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(files: [Changed(FileName), Staged("src/b.cs")]);
        await page.ScanAsync(feature, files: Changed("other.cs"));
        await page.OpenListAsync();
        await page.OpenFileAsync("src/b.cs", isStaged: true);
        if (isMapShown)
            await page.Renderer.ClickLabelledAsync("Map");

        await page.ChooseAsync(feature);
        await page.WhenAsync(h => h.Contains(">other.cs<", StringComparison.Ordinal));
        Assert.Null(State(page).File);
        await page.ChooseAsync(page.Workspace);
        await page.WhenAsync(h => h.Contains(">a.cs<", StringComparison.Ordinal));

        await page.UntilAsync(() => State(page).File is not null, "the file");
        Assert.Equal(("src/b.cs", true, !isMapShown), (State(page).File!.Path, State(page).File!.IsStagedSide, State(page).IsFileShown));
    }

    // ---- Escape in the search box

    /// <summary>K-1, step 4. The script of the page leaves the key to the box while it has a text.</summary>
    [Fact]
    public async Task Escape_in_the_search_box_clears_the_text_and_leaves_the_file_open()
    {
        await using var page = await OpenAsync();
        await page.OpenFileAsync(FileName);
        await page.TypeInSearchAsync("a.cs");

        await page.OnPageAsync(() => page.Header.OnFilterKeyDown.InvokeAsync(new KeyboardEventArgs { Key = "Escape" }));

        Assert.Equal("", page.Field<string>("_filterQuery"));
        Assert.True(State(page).IsFileShown);
    }
}
