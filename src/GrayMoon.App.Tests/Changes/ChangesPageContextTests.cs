using System.Reflection;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// A mutation belongs to the context in which it was clicked. The page can change context by itself, when a Feature is removed,
/// so what was asked for the Feature must never reach the main checkouts.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ChangesPageContextTests
{
    [Fact]
    public async Task Back_that_cannot_be_stored_is_said_and_the_page_stays_as_it_is()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.OpenAsync();
        await page.FollowAddressAsync($"/workspaces/1/changes?context={feature.Value}");
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_selectedContextId") == feature, "the Feature is shown");
        await using (var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_update BEFORE UPDATE ON WorkspaceSelectedFeatureContexts BEGIN SELECT RAISE(ABORT, 'disk is full'); END");

        await page.FollowAddressAsync("/workspaces/1/changes");
        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the failure is said");
        await page.FollowAddressAsync();

        Assert.Equal("Could not switch to the Workspace.", Assert.Single(page.Toasts.Toasts).Message);
        Assert.EndsWith($"/workspaces/1/changes?context={feature.Value}", page.Url.Uri);
        Assert.Equal(feature, page.Field<WorkspaceFeatureContextId?>("_selectedContextId"));
        Assert.Equal(feature, await page.Get<IWorkspaceSelectedFeatureContextService>().GetSelectedAsync(page.Ctx.WorkspaceId));
    }

    public static TheoryData<string> Ways => ChangesPageMutationTests.Ways;

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task What_was_clicked_in_one_context_is_done_and_stored_there(string way)
    {
        await using var page = await OpenFeatureAsync(way);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var paths = page.Ctx.Resolve<IWorkspaceContextPathResolver>();
        var checkout = await paths.GetWorkerArgsAsync(feature);
        Assert.NotEqual(checkout, await paths.GetWorkerArgsAsync(page.Workspace));
        var held = page.HoldDatabase();
        var click = ClickAsync(page, way);
        await page.UntilAsync(() => held.IsAsked, "the page looks for the checkout");

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        held.Release();
        await click;

        await page.UntilAsync(() => page.Stored.All.Count > 0, "the result is stored");
        Assert.All(page.Stored.All, stored => Assert.Equal((page.Ctx.WorkspaceId, FeaturePath), (stored.WorkspaceId, stored.RepositoryPath)));
        foreach (var name in new[] { "StageAsync", "UnstageAsync", "CommitAsync", "DiscardAsync" })
            Assert.All(page.Operations.Named(name), args => Assert.Equal(feature, args[1]));
        Assert.Single(page.Mutations);
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task What_was_clicked_in_a_context_that_is_gone_is_refused(string way)
    {
        await using var page = await OpenFeatureAsync(way);
        var held = page.HoldDatabase();
        var click = ClickAsync(page, way);
        await page.UntilAsync(() => held.IsAsked, "the page looks for the checkout");

        await page.RemoveFeatureAsync(page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value);
        held.Release();
        await click;

        await page.UntilAsync(() => page.Toasts.Toasts.Any(t => t.Message.Contains("was removed")), "the reason");
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_selectedContextId") == page.Workspace, "the Workspace");
        Assert.Empty(page.Mutations);
        Assert.Empty(page.Stored.All);
        var said = Assert.Single(page.Toasts.Toasts);
        Assert.EndsWith("This Feature was removed, so nothing was changed.", said.Message);
    }

    /// <summary>The selector of the header is off while a job of the page runs. The page itself waits in the same way.</summary>
    [Theory]
    [InlineData("discard file")]
    [InlineData("discard repository")]
    public async Task The_page_leaves_a_removed_feature_only_after_its_own_work_ended(string way)
    {
        await using var page = await OpenFeatureAsync(way);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId");
        var worker = page.Hold<GitChangesMutationResult>();
        page.Operations.Answers["DiscardAsync"] = _ => worker.Task;
        var click = ClickAsync(page, way);
        await page.UntilAsync(() => page.Mutations.Count == 1, "the Worker has it");

        await page.RemoveFeatureAsync(feature!.Value);
        await page.UntilAsync(() => page.Field<ChangesPageMode>("_mode").IsContextRemoved, "it is known");
        Assert.Equal(feature, await page.Renderer.Dispatcher.InvokeAsync(() => page.Field<WorkspaceFeatureContextId?>("_selectedContextId")));

        worker.SetResult(new GitChangesMutationResult { Success = false, ErrorMessage = "gone" });
        await click;
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_selectedContextId") == page.Workspace, "the Workspace");
    }

    [Fact]
    public async Task The_same_file_in_another_context_has_its_own_difference()
    {
        await using var page = await OpenFeatureAsync("stage file");
        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == "src/a.cs"), false, false)));
        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 1, "the difference in the Feature");
        var checkout = await page.Ctx.Resolve<IWorkspaceContextPathResolver>().GetWorkerArgsAsync(page.Workspace);

        var slow = page.Hold();
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, slow.Task, args);

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.Renderer.HtmlAsync();
        Assert.Single(page.Worker.Named("GetDiffAsync")); // Which file it is, only the files of the Workspace say.
        slow.SetResult();

        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 2, "the difference in the Workspace");
        Assert.Equal((checkout.WorkspaceRoot, checkout.WorkspaceFolderName), (page.Worker.Named("GetDiffAsync")[1][0], page.Worker.Named("GetDiffAsync")[1][1]));
    }

    /// <summary>The list can still show a repository that the Feature does not have: it is the state of the last scan.</summary>
    [Theory]
    [InlineData("difference")]
    [InlineData("copy path")]
    [InlineData("stage")]
    public async Task What_is_clicked_in_a_repository_the_Feature_does_not_have_is_refused_with_the_reason(string what)
    {
        const string reason = "Repository 'graymoon-api' is not in Feature 'other'. Call gm_feature_add_repositories to add it.";
        await using var page = await OpenFeatureAsync("stage file");
        await using (var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.WorkspaceFeatureRepositories.ExecuteDeleteAsync();
        var row = page.Tree.Rows.Single(r => r.FilePath == "src/a.cs");

        if (what == "difference")
        {
            await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(row, false, false)));
            await page.UntilAsync(() => page.Field<string?>("_diffError") == reason, "the reason");
        }
        else
        {
            await (what == "stage" ? ClickAsync(page, "stage file") : page.OnPageAsync(() => page.Tree.OnCopyPath.InvokeAsync(row)));
            await page.UntilAsync(() => page.Toasts.Toasts.Any(t => t.Message.Contains(reason)), "the reason");
        }

        Assert.Empty(page.Worker.Named("GetDiffAsync"));
        Assert.Empty(page.Mutations);
    }

    /// <summary>The file before it says nothing any more, whether it was read or not.</summary>
    [Fact]
    public async Task A_file_that_could_not_be_read_says_so_only_while_it_is_the_chosen_one()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        var first = page.Hold<GitChangesDiffResult>();
        page.Worker.Answers["GetDiffAsync"] = args => (string)args[4]! == "one.cs" ? first.Task : Task.FromResult(new GitChangesDiffResult
        {
            Success = true,
            Diff = new GitDiffDocument { Path = (string)args[4]!, Comparison = (GitDiffComparison)args[5]!, State = GitDiffContentState.Normal, OriginalContent = "", ModifiedContent = "text" },
        });
        await page.ScanAsync(files: [ChangesPageFixture.Changed("one.cs"), ChangesPageFixture.Changed("two.cs")]);
        await page.OpenListAsync();
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "two.cs"), "the files");
        var reading = SelectAsync("one.cs");
        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 1, "the first file is read");
        await SelectAsync("two.cs");
        await page.UntilAsync(() => page.Field<GitDiffDocument?>("_selectedDiff")?.Path == "two.cs", "the second file");

        first.SetException(new IOException("pipe closed"));
        await reading;
        // The page goes on in its own turn; the next one comes after it.
        await page.Renderer.HtmlAsync();

        Assert.Null(page.Field<string?>("_diffError"));
        Assert.Equal("two.cs", page.Field<GitDiffDocument?>("_selectedDiff")?.Path);

        Task SelectAsync(string path) => page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == path), false, false)));
    }

    /// <summary>The name of the Workspace is read first. That it failed ended the circuit or was never said.</summary>
    [Fact]
    public async Task A_load_that_fails_at_its_first_read_says_so()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        await page.ScanAsync(files: ChangesPageFixture.Changed("work.cs"));
        await page.OpenAsync();
        await page.UntilAsync(() => Shown(page) == page.Workspace && !page.Field<bool>("_isLoadRunning"), "the Workspace");
        var database = page.HoldDatabase();

        var load = page.CallAsync("LoadAsync");
        await page.UntilAsync(() => database.IsAsked, "the first read");
        database.Fail();
        await load;

        Assert.NotNull(page.Field<string?>("_errorMessage"));
        Assert.False(page.Field<bool>("_isLoadRunning"));
    }

    [Fact]
    public async Task A_file_the_Worker_refuses_stays_in_the_list_and_its_reason_is_in_place_of_the_difference()
    {
        const string refusal = "The path leaves the repository through a link.";
        await using var page = await ChangesPageFixture.CreateAsync();
        page.Worker.Answers["GetDiffAsync"] = args => Task.FromResult(new GitChangesDiffResult
        {
            Success = false,
            ErrorMessage = refusal,
            Diff = new GitDiffDocument { Path = (string)args[4]!, Comparison = (GitDiffComparison)args[5]!, State = GitDiffContentState.Error, ErrorMessage = refusal },
        });
        await page.ScanAsync(files: [ChangesPageFixture.Changed("shared/a.cs")]);
        await page.OpenListAsync();
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "shared/a.cs"), "the file");

        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == "shared/a.cs"), false, false)));

        await page.UntilAsync(() => page.Field<string?>("_diffError") == refusal, "the reason");
        Assert.Contains(page.Tree.Rows, r => r.FilePath == "shared/a.cs");
        Assert.Null(page.Field<GitDiffDocument?>("_selectedDiff"));
    }

    /// <summary>The preview of a document waits for its pictures. One that waited longer than the next document is not shown over it.</summary>
    [Fact]
    public async Task The_preview_shows_the_document_that_was_chosen_last()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        page.Worker.Answers["GetDiffAsync"] = args => Task.FromResult(new GitChangesDiffResult
        {
            Success = true,
            Diff = new GitDiffDocument { Path = (string)args[4]!, Comparison = (GitDiffComparison)args[5]!, State = GitDiffContentState.Normal, OriginalContent = "", ModifiedContent = "text of " + args[4] },
        });
        await page.ScanAsync(files: [ChangesPageFixture.Changed("one.md"), ChangesPageFixture.Changed("two.md")]);
        await page.OpenListAsync();
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "two.md"), "the files");
        await SelectAsync("one.md");
        await page.UntilAsync(() => Shown().Contains("one.md"), "the first document");

        // Its preview is shown again, as after a change of the mode.
        var slow = page.HoldDatabase();
        var push = typeof(WorkspaceGitChanges).GetMethod("PushMarkdownPreviewAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var first = page.OnPageAsync(() => (Task)push.Invoke(page.Page, null)!);
        await page.UntilAsync(() => slow.IsAsked, "its pictures");
        await SelectAsync("two.md");
        await page.UntilAsync(() => Shown().Contains("two.md"), "the second document");
        slow.Release();
        await first;

        Assert.Contains("two.md", Shown());
        Assert.False(page.Field<bool>("_isMarkdownPreviewLoading"));

        Task SelectAsync(string path) => page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == path), false, false)));

        string Shown() => page.Browser.Calls.LastOrDefault(c => c.Name.EndsWith("setHtml", StringComparison.Ordinal)).Args?[1] as string ?? "";
    }

    /// <summary>The preview is empty until the document is drawn. "No change" in that time would take the person past it.</summary>
    [Fact]
    public async Task Next_change_does_not_pass_a_document_that_is_not_drawn_yet()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        page.Worker.Answers["GetDiffAsync"] = args => Task.FromResult(new GitChangesDiffResult
        {
            Success = true,
            Diff = new GitDiffDocument { Path = (string)args[4]!, Comparison = (GitDiffComparison)args[5]!, State = GitDiffContentState.Normal, OriginalContent = "old", ModifiedContent = "text of " + args[4] },
        });
        await page.ScanAsync(files: [ChangesPageFixture.Changed("one.md"), ChangesPageFixture.Changed("two.md")]);
        await page.OpenListAsync();
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "two.md"), "the files");
        var slow = page.Hold();
        page.Browser.Wait = name => name == "setDiff" ? slow.Task : Task.CompletedTask;
        var click = page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == "one.md"), false, false)));
        await page.UntilAsync(() => page.Browser.Count("setDiff") == 1, "the text is there, and the preview comes after it");

        var step = page.CallAsync("GoToNextChangeAsync");
        await page.Renderer.HtmlAsync();
        var open = page.Field<GitChangesTreeRow?>("_selectedRow")?.FilePath;
        slow.SetResult();
        await click;
        await step;
        Assert.Equal("one.md", open);

        await page.CallAsync("GoToNextChangeAsync");
        Assert.Equal("two.md", page.Field<GitChangesTreeRow?>("_selectedRow")?.FilePath);
    }

    /// <summary>A viewer that cannot show the file holds nobody in it.</summary>
    [Fact]
    public async Task Next_change_goes_on_from_a_document_that_the_viewer_could_not_show()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        page.Worker.Answers["GetDiffAsync"] = args => Task.FromResult(new GitChangesDiffResult
        {
            Success = true,
            Diff = new GitDiffDocument { Path = (string)args[4]!, Comparison = (GitDiffComparison)args[5]!, State = GitDiffContentState.Normal, OriginalContent = "old", ModifiedContent = "text of " + args[4] },
        });
        await page.ScanAsync(files: [ChangesPageFixture.Changed("one.md"), ChangesPageFixture.Changed("two.md")]);
        await page.OpenListAsync();
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "two.md"), "the files");
        page.Browser.Failures["setDiff"] = new Microsoft.JSInterop.JSException("no");
        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == "one.md"), false, false)));
        Assert.Equal("Failed to load diff.", page.Field<string?>("_diffError"));

        await page.CallAsync("GoToNextChangeAsync");

        Assert.Equal("two.md", page.Field<GitChangesTreeRow?>("_selectedRow")?.FilePath);
    }

    /// <summary>The files of a context that is slow to read never show up under the name of the next one, and nothing starts from them.</summary>
    [Fact]
    public async Task A_context_that_is_chosen_while_another_one_is_read_gets_its_own_files()
    {
        await using var page = await OpenFeatureAsync("stage file");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        await page.ScanAsync(files: Changed("src/workspace.cs"));
        var slow = page.Hold();
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, slow.Task, args);
        var reading = page.CallAsync("StartInitialLoadJob");

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        var click = ChangesPageMutationTests.StartAsync(page, "stage file");
        slow.SetResult();
        await reading;
        await click;
        Assert.Empty(page.Mutations);

        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "src/workspace.cs"), "the files of the Workspace");
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "src/a.cs");
        Assert.NotEqual(feature, page.Field<WorkspaceFeatureContextId?>("_selectedContextId"));
    }

    /// <summary>The answer for the first context comes last.</summary>
    [Fact]
    public async Task A_read_that_a_newer_one_overtook_changes_nothing()
    {
        await using var page = await OpenFeatureAsync("stage file");
        var slow = page.Hold();
        var reads = 0;
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, ++reads == 1 ? slow.Task : Task.CompletedTask, args);
        var overtaken = page.CallAsync("LoadAsync");
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => reads > 1 && page.Field<Task>("_initialLoadTask").IsCompleted, "the files of the Workspace");

        slow.SetResult();
        await overtaken;
        await ChangesPageMutationTests.StartAsync(page, "stage file");

        Assert.Equal(page.Workspace, Assert.Single(page.Operations.Named("StageAsync"))[1]);
    }

    /// <summary>The Feature's load waits for the browser after it read its files, and the Workspace is chosen and read meanwhile.</summary>
    [Fact]
    public async Task A_load_that_ends_after_the_next_one_does_not_claim_its_files()
    {
        await using var page = await OpenFeatureAsync("stage file");
        var (browser, late) = await HoldLateLoadAsync(page);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => page.Field<Task>("_initialLoadTask").IsCompleted, "the files of the Workspace");

        browser.SetResult();
        await late;
        await ChangesPageMutationTests.StartAsync(page, "stage file");

        Assert.Equal(page.Workspace, Assert.Single(page.Operations.Named("StageAsync"))[1]);
    }

    /// <summary>The same, and the Feature is chosen again before the late load ends: the tree still shows the Workspace.</summary>
    [Fact]
    public async Task Nothing_starts_for_one_context_with_the_files_of_another()
    {
        await using var page = await OpenFeatureAsync("stage file");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var (browser, late) = await HoldLateLoadAsync(page);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => page.Field<Task>("_initialLoadTask").IsCompleted, "the files of the Workspace");
        var slow = page.Hold();
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, slow.Task, args);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature));

        browser.SetResult();
        await late;
        var click = ChangesPageMutationTests.StartAsync(page, "stage file");
        slow.SetResult();
        await click;

        Assert.Empty(page.Mutations);
    }

    /// <summary>A large tree is shown before its open folders are read. It belongs to its context from the first moment.</summary>
    [Fact]
    public async Task Nothing_starts_with_the_files_of_a_load_that_was_left_halfway()
    {
        await using var page = await OpenFeatureAsync("stage file", isLarge: true);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var (browser, slow) = (page.Hold(), page.Hold());
        page.Browser.Wait = name => name == "graymoonStorageGet" ? browser.Task : Task.CompletedTask;
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => !page.Field<Task>("_initialLoadTask").IsCompleted, "the Workspace waits for the browser");
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, slow.Task, args);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature));

        var click = ChangesPageMutationTests.StartAsync(page, "stage file");
        browser.SetResult();
        slow.SetResult();
        await click;

        Assert.Empty(page.Mutations);
    }

    [Fact]
    public async Task A_file_of_the_context_before_is_not_opened_in_the_next_one()
    {
        await using var page = await OpenFeatureAsync("stage file");
        GitChangesTreeRow Row(string path) => page.Tree.Rows.Single(r => r.FilePath == path);
        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(Row("src/a.cs"), false, false)));
        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 1, "the difference in the Feature");
        var slow = page.Hold();
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, slow.Task, args);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));

        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(Row("src/b.cs"), false, false)));
        await page.CallAsync("GoToNextChangeAsync");
        await page.Renderer.HtmlAsync();
        Assert.Single(page.Worker.Named("GetDiffAsync"));
        slow.SetResult();

        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count == 2, "the difference in the Workspace");
        Assert.Equal("src/a.cs", page.Worker.Named("GetDiffAsync")[1][4]);
        Assert.True(page.Get<WorkspaceGitChangesSelectionMemory>().TryGet(page.Ctx.WorkspaceId, page.Workspace, out var remembered));
        Assert.Equal("src/a.cs", remembered.FilePath);
    }

    /// <summary>The Feature's files arrive after those of the Workspace, which was chosen later.</summary>
    [Fact]
    public async Task Files_that_arrive_late_are_not_shown()
    {
        await using var page = await OpenFeatureAsync("stage file");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var late = page.Hold();
        page.Reads.Answers["GetContextAsync"] = args => FilesAsync((WorkspaceFeatureContextId)args[1]!);
        var load = page.CallAsync("LoadAsync");
        await page.UntilAsync(() => page.Reads.Named("GetContextAsync").Any(c => c[1]!.Equals(feature)), "the files are asked for");
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");

        late.SetResult();
        await load;

        Assert.Equal(page.Workspace, page.Field<WorkspaceFeatureContextId?>("_treeContextId"));

        async Task<WorkspaceGitChangesView> FilesAsync(WorkspaceFeatureContextId contextId)
        {
            if (contextId == feature)
                await late.Task;
            return await page.Get<WorkspaceGitChangesReadService>().GetContextAsync(page.Ctx.WorkspaceId, contextId, CancellationToken.None);
        }
    }

    /// <summary>In a large tree the database is asked whether the open file still exists. Until then nothing is open there.</summary>
    [Fact]
    public async Task The_open_file_leaves_with_the_files_of_its_context()
    {
        await using var page = await OpenFeatureAsync("stage file", isLarge: true);
        await page.CallAsync("GoToNextChangeAsync");
        var file = page.Field<GitChangesTreeRow?>("_selectedRow")!.FilePath;
        var slow = page.Hold<bool>();
        page.Reads.Answers["EntryExistsAsync"] = _ => slow.Task;
        page.Browser.Wait = name => name == "graymoonStorageGet" ? slow.Task : Task.CompletedTask;

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");

        Assert.Null(page.Field<GitChangesTreeRow?>("_selectedRow"));
        slow.SetResult(true);
        await page.UntilAsync(() => page.Field<GitChangesTreeRow?>("_selectedRow")?.FilePath == file, "the same file");
    }

    /// <summary>A large tree of the Feature still asks the database for something when the Workspace is there. The answer is not about the Workspace.</summary>
    [Theory]
    [InlineData("EntryExistsAsync")]
    [InlineData("SearchEntriesAsync")]
    public async Task An_answer_for_the_context_before_does_not_reach_the_next_tree(string question)
    {
        await using var page = await OpenFeatureAsync("stage file", isLarge: true);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        await page.CallAsync("GoToNextChangeAsync");
        HoldNews(page);
        await page.ScanAsync(feature, files: [.. Enumerable.Range(0, 9).SelectMany(i => new[] { Changed($"other/{i}.cs"), Staged($"more/{i}.cs") })]);
        if (question == "SearchEntriesAsync")
            ChangesPageMutationTests.SetField(page, "_filterQuery", "cs");
        var late = page.Hold();
        page.Reads.Answers["EntryExistsAsync"] = args => ExistsAsync(args);
        page.Reads.Answers["SearchEntriesAsync"] = args => SearchAsync(args);
        var load = page.CallAsync("LoadAsync");
        await page.UntilAsync(() => page.Reads.Named(question).Any(c => c[1]!.Equals(feature)), "the question");
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => page.Field<Task>("_initialLoadTask").IsCompleted && page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");
        var (row, search) = (page.Field<GitChangesTreeRow?>("_selectedRow"), page.Field<object?>("_search"));
        Assert.NotNull(question == "SearchEntriesAsync" ? search : row);

        late.SetResult();
        await load;

        Assert.Same(row, page.Field<GitChangesTreeRow?>("_selectedRow"));
        Assert.Same(search, page.Field<object?>("_search"));

        async Task<bool> ExistsAsync(object?[] args)
        {
            if (question == "EntryExistsAsync" && args[1]!.Equals(feature))
                await late.Task;
            return !args[1]!.Equals(feature);
        }

        async Task<GitChangesSearchPage> SearchAsync(object?[] args)
        {
            if (question == "SearchEntriesAsync" && args[1]!.Equals(feature))
                await late.Task;
            return await page.Get<WorkspaceGitChangesReadService>().SearchEntriesAsync(
                (int)args[0]!, (WorkspaceFeatureContextId)args[1]!, (string?)args[2], (string?)args[3], (int)args[4]!, CancellationToken.None);
        }
    }

    /// <summary>The same file exists in both, so its row has the same key.</summary>
    [Fact]
    public async Task Files_that_were_selected_together_do_not_go_over_to_the_next_context()
    {
        await using var page = await OpenFeatureAsync("stage selected");
        Assert.NotEmpty(page.Field<HashSet<string>>("_multiSelectedKeys"));

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the files of the Workspace");

        Assert.Empty(page.Field<HashSet<string>>("_multiSelectedKeys"));
    }

    /// <summary>A scan of the chosen context answers before its files are read: they do not come into the tree of the other one.</summary>
    [Fact]
    public async Task One_repository_of_the_next_context_is_not_put_among_the_files_of_the_one_before()
    {
        await using var page = await OpenFeatureAsync("stage file");
        var slow = page.Hold();
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, slow.Task, args);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.ScanAsync(page.Workspace, files: Changed("src/workspace.cs"));
        var asked = page.Reads.Named("GetContextSummariesAsync").Count;

        var patch = page.CallAsync("PatchRepositoryLiveAsync", page.Ctx.WorkspaceId, page.Workspace.Value, page.Ctx.RepositoryId);
        await page.UntilAsync(() => patch.IsCompleted || page.Reads.Named("GetContextSummariesAsync").Count > asked, "it waits for all files");

        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "src/workspace.cs");
        slow.SetResult();
        await patch;
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "src/workspace.cs"), "the files of the Workspace");
    }

    /// <summary>
    /// A scan of a context that was never scanned reports one repository after the other. The person sees the context after the
    /// first load all the same, and what was reported meanwhile is read after it.
    /// </summary>
    [Fact]
    public async Task Updates_that_come_faster_than_the_first_load_do_not_keep_the_chosen_context_away()
    {
        await using var page = await OpenFeatureAsync("stage file");
        await page.ScanAsync(files: Changed("src/first.cs"));
        var loads = new List<TaskCompletionSource>();
        page.Reads.Answers["GetContextSummariesAsync"] = args =>
        {
            loads.Add(page.Hold());
            return ReadAsync(page, loads[^1].Task, args);
        };
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        await page.UntilAsync(() => loads.Count == 1, "the load");

        var update = page.CallAsync("PatchRepositoryLiveAsync", page.Ctx.WorkspaceId, page.Workspace.Value, page.Ctx.RepositoryId);
        await page.CallAsync("PatchRepositoryLiveAsync", page.Ctx.WorkspaceId, page.Workspace.Value, page.Ctx.RepositoryId).WaitAsync(TimeSpan.FromSeconds(10));
        await update;
        Assert.Single(loads);
        // Read by the load that runs, and changed before the load is shown.
        page.Reads.Answers["GetContextAsync"] = args => ReadThenChangeAsync(args);
        loads[0].SetResult();

        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "src/second.cs"), "what was reported meanwhile");
        Assert.Equal(page.Workspace, page.Field<WorkspaceFeatureContextId?>("_treeContextId"));
        Assert.Single(loads);

        async Task<WorkspaceGitChangesView> ReadThenChangeAsync(object?[] args)
        {
            var read = await page.Get<WorkspaceGitChangesReadService>().GetContextAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
            await page.ScanAsync(files: Changed("src/second.cs"));
            return read;
        }
    }

    /// <summary>The tree still shows the files of the context before. They say nothing about those of the chosen one.</summary>
    [Fact]
    public async Task An_update_is_compared_only_with_the_files_of_its_own_context()
    {
        await using var page = await OpenFeatureAsync("stage file");
        var slow = page.Hold();
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, slow.Task, args);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        var patches = page.Reads.Named("GetRepositoryAsync").Count;

        await page.ScanAsync(page.Workspace, files: Changed("src/workspace.cs"));
        await page.OnPageAsync(() => Task.CompletedTask);

        Assert.Equal(patches, page.Reads.Named("GetRepositoryAsync").Count);
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "src/workspace.cs");
        slow.SetResult();
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == "src/workspace.cs"), "the files of the Workspace");
    }

    // ---- the address

    /// <summary>
    /// The address follows a choice in the selector. It replaced the page, so what was clicked in between was lost: Branch
    /// Activity opened and closed again, and the files were read twice.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_click_right_after_another_context_was_chosen_is_not_lost(bool toFeature)
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        await page.ScanAsync(files: ChangesPageFixture.Changed("work.cs"));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, "other", ChangesPageFixture.Changed("feature.cs"));
        var (from, to) = toFeature ? (page.Workspace, feature) : (feature, page.Workspace);
        await page.OpenAsync();
        await page.FollowAddressAsync(from == feature ? $"/workspaces/1/changes?context={feature.Value}" : "/workspaces/1/changes");
        await page.UntilAsync(() => Shown(page) == from && page.Field<WorkspaceFeatureContextId?>("_treeContextId") == from, "the first context");
        var (pages, reads) = (page.Pages, ReadsOf(to));

        await page.ChooseAsync(to, async () =>
        {
            await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == to, "the files of the next one");
            await page.ToggleAsync();
        });

        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == to, "its files");
        Assert.Equal((pages, to, reads + 1), (page.Pages, Shown(page), ReadsOf(to)));
        Assert.Equal(ChangesPageView.Working, page.Field<ChangesPageMode>("_mode").View);

        // Back.
        await page.FollowAddressAsync(from == feature ? $"/workspaces/1/changes?context={feature.Value}" : "/workspaces/1/changes");
        await page.UntilAsync(() => Shown(page) == from && page.Field<WorkspaceFeatureContextId?>("_treeContextId") == from, "the first context again");
        Assert.Equal(pages, page.Pages);

        int ReadsOf(WorkspaceFeatureContextId context) => page.Reads.Named("GetContextSummariesAsync").Count(args => args.Contains(context));
    }

    /// <summary>The page leaves it by itself, and the address that still names it does not bring it back.</summary>
    [Fact]
    public async Task A_Feature_that_is_gone_when_it_is_chosen_shows_the_Workspace()
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        await page.ScanAsync(files: ChangesPageFixture.Changed("work.cs"));
        var feature = await page.AddFeatureAsync("other");
        await page.OpenAsync();
        await page.UntilAsync(() => Shown(page) == page.Workspace, "the Workspace");
        await page.RemoveFeatureAsync(feature);

        await page.ChooseAsync(feature, before: async () => await page.UntilAsync(() => Shown(page) == page.Workspace, "the Workspace, before the address follows"));

        await page.UntilAsync(() => Shown(page) == page.Workspace && page.Field<WorkspaceFeatureContextId?>("_treeContextId") == page.Workspace, "the Workspace again");
        Assert.True(page.Field<bool>("_isSpecialWorkspace"));
    }

    private static WorkspaceFeatureContextId? Shown(ChangesPageFixture page) => page.Field<WorkspaceFeatureContextId?>("_selectedContextId");

    // ---- a Refresh that waits

    /// <summary>It was asked for in one context. The page can leave that context also by its address.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refresh_that_waits_does_not_go_over_to_the_next_context(bool isByAddress)
    {
        await using var page = await OpenFeatureAsync("");
        var release = await AskForAnotherScanAsync(page);

        if (isByAddress)
        {
            page.Page.ContextQuery = page.Workspace.Value;
            await page.CallAsync("OnParametersSetAsync");
        }
        else
        {
            await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(page.Workspace));
        }

        await ExpectNoOtherScanAsync(page, release);
    }

    [Theory]
    [InlineData("the Feature is removed")]
    [InlineData("the Worker is away")]
    [InlineData("the page is left")]
    public async Task A_refresh_that_waits_is_dropped_when(string what)
    {
        await using var page = await OpenFeatureAsync("");
        var release = await AskForAnotherScanAsync(page);

        if (what == "the Feature is removed")
        {
            await page.RemoveFeatureAsync(page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value);
            await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_selectedContextId") == page.Workspace, "the Workspace");
        }
        else if (what == "the Worker is away")
        {
            page.Ctx.WorkerBridge.IsWorkerConnected = false;
        }
        else
        {
            await page.OnPageAsync(() => page.Page.DisposeAsync().AsTask());
        }

        await ExpectNoOtherScanAsync(page, release);
    }

    private static async Task<TaskCompletionSource<GitChangesScanOutcome>> AskForAnotherScanAsync(ChangesPageFixture page)
    {
        await page.UntilAsync(() => !page.IsScanRunning, "no scan runs");
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => !page.IsScanRunning, "no scan runs");
        var scan = page.Hold<GitChangesScanOutcome>();
        page.Scanner.Answers["ScanWorkspaceAsync"] = _ => scan.Task;
        page.Scanner.Calls.Clear();
        await page.Renderer.ClickLabelledAsync("Refresh");
        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count == 1, "the scan");
        await page.Renderer.ClickLabelledAsync("Refresh");
        Assert.True(page.Field<bool>("_isScanAsked"));
        return scan;
    }

    private static async Task ExpectNoOtherScanAsync(ChangesPageFixture page, TaskCompletionSource<GitChangesScanOutcome> scan)
    {
        scan.SetResult(GitChangesScanOutcome.Scanned);
        await page.UntilAsync(() => !page.IsScanRunning, "the end of the scan");
        await page.CallAsync("StartAskedScan");
        await page.Renderer.Dispatcher.InvokeAsync(() => { });
        Assert.Single(page.Scanner.Named("ScanWorkspaceAsync"));
    }

    // ---- a Feature that goes away while its work runs

    /// <summary>Nobody asked for nothing, and nobody knows what happened: neither is a success.</summary>
    [Theory]
    [InlineData("stage repository", "before")]
    [InlineData("stage all", "before")]
    [InlineData("commit all", "before")]
    [InlineData("discard all", "before")]
    [InlineData("stage repository", "during")]
    [InlineData("discard all", "during")]
    [InlineData("commit all", "during")]
    [InlineData("stage repository", "thrown")]
    [InlineData("discard repository", "thrown")]
    public async Task A_job_whose_feature_went_ends_as_failed_with_one_message(string way, string when)
    {
        await using var page = await OpenFeatureAsync(way);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        if (when == "before")
            page.WhenThePathIsRead(() => page.RemoveFeatureAsync(feature));
        page.Operations.Answers["StageAsync"] = page.Operations.Answers["DiscardAsync"] = _ => EndAsync(new GitChangesMutationResult { ErrorMessage = "gone" });
        page.Operations.Answers["CommitAsync"] = _ => EndAsync(new GitChangesCommitResult { ErrorMessage = "gone" });

        await ClickAsync(page, way);

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the end");
        Assert.Equal(BackgroundJobState.Faulted, page.JobState);
        Assert.Contains("This Feature was removed", Assert.Single(page.Toasts.Toasts).Message);

        async Task<T> EndAsync<T>(T result)
        {
            await page.RemoveFeatureAsync(feature);
            return when == "thrown" ? throw new InvalidOperationException("gone") : result;
        }
    }

    /// <summary>The message belongs to the work, not to the page.</summary>
    [Fact]
    public async Task What_became_of_the_work_is_said_also_when_the_page_was_left()
    {
        await using var page = await OpenFeatureAsync("discard all");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var worker = page.Hold<GitChangesMutationResult>();
        page.Operations.Answers["DiscardAsync"] = _ => worker.Task;
        await ClickAsync(page, "discard all");
        await page.UntilAsync(() => page.Mutations.Count == 1, "the Worker has it");

        await page.OnPageAsync(() => page.Page.DisposeAsync().AsTask());
        await page.RemoveFeatureAsync(feature);
        worker.SetResult(new GitChangesMutationResult { ErrorMessage = "gone" });

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the message");
        Assert.Equal("This Feature was removed while the work was running. Some files may have been changed.", Assert.Single(page.Toasts.Toasts).Message);
    }

    /// <summary>A cancelled job stays a cancelled job, whatever happens to the message.</summary>
    [Fact]
    public async Task A_message_that_cannot_be_said_does_not_replace_the_cancellation()
    {
        await using var page = await OpenFeatureWithTwoRepositoriesAsync("stage all");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var isSaid = false;
        page.Toasts.OnShow += () =>
        {
            isSaid = true;
            throw new InvalidOperationException("no");
        };
        page.WhenThePathIsRead(async () =>
        {
            page.LastJob!.Abort();
            await page.RemoveFeatureAsync(feature);
        });

        await ClickAsync(page, "stage all");

        await page.UntilAsync(() => isSaid && !page.IsJobRunning, "the end");
        Assert.Equal(BackgroundJobState.Aborted, page.JobState);
    }

    public enum FeatureGoes { BeforeThePush, WithinThePush, WithAnException }

    /// <summary>The commits are made. What became of the push of each is said too.</summary>
    [Theory]
    [InlineData(FeatureGoes.BeforeThePush, " Not pushed: graymoon-api, graymoon-web.")]
    [InlineData(FeatureGoes.WithinThePush, " Pushed: graymoon-api. The push failed in graymoon-web (rejected).")]
    [InlineData(FeatureGoes.WithAnException, " It is not known whether graymoon-api, graymoon-web were pushed.")]
    public async Task A_feature_that_goes_during_a_commit_and_push_leaves_nothing_unsaid(FeatureGoes when, string push)
    {
        await using var page = await OpenFeatureWithTwoRepositoriesAsync("commit all and push");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var commits = 0;
        page.Operations.Answers["CommitAsync"] = _ => CommitAsync();
        page.Pushes.Answers["PushAsync"] = args => PushAsync((IReadOnlySet<int>)args[2]!);

        await ClickAsync(page, "commit all and push");

        await page.UntilAsync(() => page.Toasts.Toasts.Any(t => t.Message.StartsWith("This Feature", StringComparison.Ordinal)) && !page.IsJobRunning, "the message");
        Assert.Equal(
            "This Feature was removed before the work was finished. Already done in graymoon-api, graymoon-web." + push,
            Assert.Single(page.Toasts.Toasts, t => !t.Message.StartsWith("Committed", StringComparison.Ordinal)).Message);
        Assert.Equal(when == FeatureGoes.BeforeThePush ? 0 : 1, page.Pushes.Named("PushAsync").Count);
        Assert.Equal(BackgroundJobState.Faulted, page.JobState);

        async Task<GitChangesCommitResult> CommitAsync()
        {
            if (++commits == 2 && when == FeatureGoes.BeforeThePush)
                await page.RemoveFeatureAsync(feature);
            return new GitChangesCommitResult { Success = true };
        }

        async Task<OperationResult> PushAsync(IReadOnlySet<int> repositoryIds)
        {
            await page.RemoveFeatureAsync(feature);
            if (when == FeatureGoes.WithAnException)
                throw new InvalidOperationException("gone");
            return OperationResult.Fail("stopped", repositoryIds.Where(id => id != page.Ctx.RepositoryId).ToDictionary(id => id, _ => "rejected")) with
            {
                PushedRepositoryIds = new HashSet<int> { page.Ctx.RepositoryId },
            };
        }
    }

    public static readonly TheoryData<string> JobsForSeveral = ["stage all", "stage selected", "unstage all", "discard all", "discard selected", "commit all"];

    [Theory]
    [MemberData(nameof(JobsForSeveral))]
    public async Task A_feature_that_goes_in_the_middle_gives_one_message_that_says_what_was_done(string way)
    {
        await using var page = await OpenFeatureWithTwoRepositoriesAsync(way);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        page.Operations.Answers["StageAsync"] = page.Operations.Answers["UnstageAsync"] = page.Operations.Answers["DiscardAsync"] = _ => DoneAsync(new GitChangesMutationResult { Success = true });
        page.Operations.Answers["CommitAsync"] = _ => DoneAsync(new GitChangesCommitResult { Success = true });

        await ClickAsync(page, way);

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the message");
        Assert.Single(page.Mutations);
        var message = Assert.Single(page.Toasts.Toasts).Message;
        Assert.Matches("^This Feature was removed before the work was finished\\. Already done in (graymoon-api|graymoon-web)\\.$", message);

        async Task<T> DoneAsync<T>(T result)
        {
            await page.RemoveFeatureAsync(feature);
            return result;
        }
    }

    /// <summary>It was sent, and nobody can say how far it came.</summary>
    [Theory]
    [InlineData("discard file")]
    [InlineData("discard repository")]
    [InlineData("discard all")]
    [InlineData("stage repository")]
    [InlineData("stage all")]
    [InlineData("commit all")]
    public async Task A_feature_that_goes_during_the_change_does_not_leave_the_person_with_an_unknown_error(string way)
    {
        foreach (var isThrown in new[] { false, true })
        {
            await using var page = await OpenFeatureWithTwoRepositoriesAsync(way);
            var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
            page.Operations.Answers["StageAsync"] = page.Operations.Answers["DiscardAsync"] = _ => EndAsync(new GitChangesMutationResult { ErrorMessage = "not a git repository" });
            page.Operations.Answers["CommitAsync"] = _ => EndAsync(new GitChangesCommitResult { ErrorMessage = "not a git repository" });

            await ClickAsync(page, way);

            await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the message");
            Assert.Equal("This Feature was removed while the work was running. Some files may have been changed.", Assert.Single(page.Toasts.Toasts).Message);

            async Task<T> EndAsync<T>(T result)
            {
                await page.RemoveFeatureAsync(feature);
                return isThrown ? throw new InvalidOperationException("gone") : result;
            }
        }
    }

    [Fact]
    public async Task What_is_done_and_what_nobody_knows_are_both_said()
    {
        await using var page = await OpenFeatureWithTwoRepositoriesAsync("stage all");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        var results = new Queue<bool>([true, false]);
        page.Operations.Answers["StageAsync"] = _ => StageAsync(results.Dequeue());

        await ClickAsync(page, "stage all");

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the message");
        Assert.Matches(
            "^This Feature was removed before the work was finished\\. Already done in graymoon-(api|web)\\. Some files may have been changed in graymoon-(?!\\1)(api|web)\\.$",
            Assert.Single(page.Toasts.Toasts).Message);

        async Task<GitChangesMutationResult> StageAsync(bool isFirst)
        {
            if (!isFirst)
                await page.RemoveFeatureAsync(feature);
            return new GitChangesMutationResult { Success = isFirst, ErrorMessage = "not a git repository" };
        }
    }

    /// <summary>An undo that ends with an exception was only in the log.</summary>
    [Theory]
    [InlineData("discard all")]
    [InlineData("discard selected")]
    public async Task An_undo_that_fails_unexpectedly_is_said_for_each_repository(string way)
    {
        await using var page = await OpenFeatureWithTwoRepositoriesAsync(way);
        page.Operations.Answers["DiscardAsync"] = _ => Task.FromException<GitChangesMutationResult>(new InvalidOperationException("no"));

        await ClickAsync(page, way);

        await page.UntilAsync(() => page.LastJob is { State: BackgroundJobState.Completed }, "the end");
        var (api, web) = ("graymoon-api: the undo failed. See logs for details.", "graymoon-web: the undo failed. See logs for details.");
        Assert.Contains(page.LastJob!.FailureText, new[] { $"{api} {web}", $"{web} {api}" });
        Assert.Empty(page.Toasts.Toasts);
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_feature_that_goes_while_its_path_is_read_is_the_same_refusal(string way)
    {
        await using var page = await OpenFeatureAsync(way);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        page.WhenThePathIsRead(() => page.RemoveFeatureAsync(feature));

        await ClickAsync(page, way);

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the reason");
        Assert.Equal("This Feature was removed, so nothing was changed.", Assert.Single(page.Toasts.Toasts).Message);
        Assert.Empty(page.Mutations);
    }

    [Theory]
    [InlineData("stage file")]
    [InlineData("discard repository")]
    [InlineData("commit all")]
    public async Task A_feature_that_goes_after_its_path_was_read_is_the_same_refusal(string way)
    {
        await using var page = await OpenFeatureAsync(way);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        page.WhenThePathIsRead(() => page.RemoveFeatureAsync(feature), isAfter: true);

        await ClickAsync(page, way);

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the reason");
        Assert.Equal("This Feature was removed, so nothing was changed.", Assert.Single(page.Toasts.Toasts).Message);
        Assert.Empty(page.Mutations);
    }

    /// <summary>A commit reads its repositories again. A Feature that is gone has none, which is not a commit with nothing to do.</summary>
    [Fact]
    public async Task A_feature_that_goes_while_a_commit_is_planned_is_the_same_refusal()
    {
        await using var page = await OpenFeatureAsync("commit all");
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        page.Reads.Answers["GetContextSummariesAsync"] = args => ReadAsync(page, page.RemoveFeatureAsync(feature), args);

        await ClickAsync(page, "commit all");

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0 && !page.IsJobRunning, "the reason");
        Assert.Equal("This Feature was removed, so nothing was changed.", Assert.Single(page.Toasts.Toasts).Message);
        Assert.Empty(page.Mutations);
    }

    [Theory]
    [InlineData("discard repository", true)]
    [InlineData("discard all", true)]
    [InlineData("discard repository", false)]
    [InlineData("discard all", false)]
    [InlineData("stage repository", false)]
    public async Task What_a_job_says_comes_from_the_thread_of_the_page(string way, bool isGone)
    {
        await using var page = await OpenFeatureAsync(way);
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        if (isGone)
            page.WhenThePathIsRead(() => page.RemoveFeatureAsync(feature));
        page.Operations.Answers["StageAsync"] = page.Operations.Answers["DiscardAsync"] = _ => RefuseAsync();
        var threads = new List<bool>();
        page.Toasts.OnShow += () => threads.Add(page.Renderer.Dispatcher.CheckAccess());

        await ClickAsync(page, way);

        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the message");
        Assert.All(threads, Assert.True);

        async Task<GitChangesMutationResult> RefuseAsync()
        {
            await page.OnPageAsync(() => page.Page.DisposeAsync().AsTask()); // on the page the strip says it
            return new GitChangesMutationResult { ErrorMessage = "locked" };
        }
    }

    [Fact]
    public async Task A_job_names_the_repositories_as_they_were_at_the_click()
    {
        await using var page = await OpenFeatureAsync("stage selected");
        page.Operations.Answers["StageAsync"] = _ => Task.FromResult(new GitChangesMutationResult { ErrorMessage = "locked" });
        var held = page.HoldDatabase();
        await ClickAsync(page, "stage selected");
        await page.UntilAsync(() => held.IsAsked, "the job runs");
        ChangesPageMutationTests.SetField(page, "_view", null);

        held.Release();

        await page.UntilAsync(() => page.LastJob is { State: BackgroundJobState.Completed }, "the result");
        Assert.Contains("graymoon-api (locked)", page.LastJob!.FailureText);
    }

    /// <summary>One repository after the other, so that something can happen between them.</summary>
    private static async Task<ChangesPageFixture> OpenFeatureWithTwoRepositoriesAsync(string way)
    {
        var page = await OpenFeatureAsync("");
        page.Ctx.Resolve<IOptions<GitChangesOptions>>().Value.MaxParallelRepositoryOperations = 1;
        await page.AddRepositoryAsync("graymoon-web", page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value, ChangesPageMutationTests.Files);
        await page.CallAsync("LoadAsync");
        await ChangesPageMutationTests.SelectAsync(page, way);
        return page;
    }

    /// <summary>The open file is gone from the Feature. The load that finds it waits until the browser took the diff away.</summary>
    private static async Task<(TaskCompletionSource Browser, Task Late)> HoldLateLoadAsync(ChangesPageFixture page)
    {
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value;
        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == "src/a.cs"), false, false)));
        await page.UntilAsync(() => page.Browser.Count("setDiff") == 1, "the difference in the Feature");
        HoldNews(page);
        await page.ScanAsync(feature, files: Changed("src/feature.cs"));
        var browser = page.Hold();
        page.Browser.Wait = name => name == "clear" ? browser.Task : Task.CompletedTask;
        var asked = page.Browser.Count("clear");
        var late = page.CallAsync("LoadAsync");
        await page.UntilAsync(() => page.Browser.Count("clear") > asked, "the load waits for the browser");
        return (browser, late);
    }

    /// <summary>The page does not follow the next scan by itself, so that the load of the test is what finds it.</summary>
    private static void HoldNews(ChangesPageFixture page)
    {
        var news = page.Hold();
        page.Reads.Answers["GetContextStampsAsync"] = _ => NeverAsync();

        async Task<IReadOnlyList<GitChangesRepositoryStamp>> NeverAsync()
        {
            await news.Task;
            return [];
        }
    }

    private static async Task<WorkspaceGitChangesSummariesView> ReadAsync(ChangesPageFixture page, Task gate, object?[] args)
    {
        await gate;
        return await page.Get<WorkspaceGitChangesReadService>().GetContextSummariesAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
    }

    private const string FeaturePath = @"C:\Users\test\.graymoon\test-ws\features\other\graymoon-api";

    /// <summary>A Feature is shown; the same files are changed in it and in the Workspace.</summary>
    private static async Task<ChangesPageFixture> OpenFeatureAsync(string way, bool isLarge = false)
    {
        var page = await ChangesPageMutationTests.OpenChangedAsync("", isLarge: isLarge);
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, way == "commit on the default branch" ? "main" : "feature/x", ChangesPageMutationTests.Files);
        page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Set(page.Ctx.WorkspaceId, feature.Value, "Message");
        page.Url.NavigateTo($"/workspaces/{page.Ctx.WorkspaceId}/changes?context={feature.Value}");
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature));
        await page.WhenAsync(ShowsWorking);
        await ChangesPageMutationTests.SelectAsync(page, way);

        page.Operations.Answers["StageAsync"] = page.Operations.Answers["UnstageAsync"] = page.Operations.Answers["DiscardAsync"] =
            _ => Task.FromResult(new GitChangesMutationResult { Success = true, Snapshot = page.Snapshot(Changed("src/after.cs")) });
        page.Operations.Answers["CommitAsync"] = _ => Task.FromResult(new GitChangesCommitResult { Success = true, Snapshot = page.Snapshot(Changed("src/after.cs")) });
        return page;
    }

    private static async Task ClickAsync(ChangesPageFixture page, string way)
    {
        await ChangesPageMutationTests.StartAsync(page, way);
        await ChangesPageMutationTests.AnswerAsync(page, way);
    }
}
