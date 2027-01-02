using System.Text.RegularExpressions;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Ai;
using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Options;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// Nothing that changes a checkout starts while the page shows Activity or a reviewed commit, and a question is answered only
/// for what the page showed when it asked.
/// </summary>
public sealed class ChangesPageMutationTests
{
    /// <summary>Every way to start a mutation: what is raised, whether a dialog asks first, and what then reaches the checkout.</summary>
    public static readonly TheoryData<string> Ways =
    [
        "stage file", "stage folder", "stage repository", "unstage file", "unstage folder", "unstage repository",
        "stage selected", "unstage selected", "stage all", "unstage all",
        "discard file", "discard folder", "discard repository", "discard selected", "discard all",
        "commit all", "commit all and push", "commit staged", "commit staged and push", "commit on the default branch",
    ];

    internal static readonly GitChangeEntry[] Files = [Changed("src/a.cs"), Changed("src/b.cs"), Staged("lib/c.cs")];

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task It_works_in_working_changes(string way)
    {
        await using var page = await OpenChangedAsync(way);

        await StartAsync(page, way);
        await AnswerAsync(page, way);

        await page.UntilAsync(() => page.Mutations.Count > 0, way);
        // All files go to the other section: then the list goes to its start, where the button that takes it back is.
        Assert.Equal(way is "stage all" or "unstage all", page.Field<GitChangesTreeReveal>("_reveal").IsStart);
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task It_does_nothing_while_commits_are_played(string way)
    {
        await using var page = await OpenChangedAsync(way);
        await page.GoToCommitAsync(Playing());

        await StartAsync(page, way);

        await AssertNothingAsync(page);
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task It_does_nothing_at_a_commit(string way)
    {
        await using var page = await OpenChangedAsync(way);
        await page.GoToCommitAsync();

        await StartAsync(page, way);

        await AssertNothingAsync(page);
    }

    [Theory]
    [InlineData("discard file", "OnConfirmModalYesAsync")]
    [InlineData("discard folder", "OnConfirmModalYesAsync")]
    [InlineData("discard repository", "OnConfirmModalYesAsync")]
    [InlineData("discard selected", "OnConfirmModalYesAsync")]
    [InlineData("discard all", "OnConfirmModalYesAsync")]
    [InlineData("commit on the default branch", "OnDefaultBranchWarningProceedAsync")]
    public async Task An_answer_that_comes_after_the_page_showed_something_else_does_nothing(string way, string answer)
    {
        await using var page = await OpenChangedAsync(way);
        await StartAsync(page, way);
        var question = page.Field<object>("_confirmModal");
        var warning = page.Field<object>("_defaultBranchWarningModal");

        await page.GoToCommitAsync();
        Assert.DoesNotContain("modal-dialog", await page.Renderer.HtmlAsync());
        await page.GoToNowAsync();
        // The click was on its way when the dialog closed: it finds the question as it was.
        SetField(page, "_confirmModal", question);
        SetField(page, "_defaultBranchWarningModal", warning);
        await page.CallAsync(answer);

        await AssertNothingAsync(page);
    }

    [Fact]
    public async Task An_answer_for_one_context_does_nothing_in_another()
    {
        await using var page = await OpenChangedAsync("discard file");
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, files: Files);
        await StartAsync(page, "discard file");
        var question = page.Field<object>("_confirmModal");

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature));
        Assert.DoesNotContain("modal-dialog", await page.WhenAsync(ShowsFiles));
        SetField(page, "_confirmModal", question);
        await page.CallAsync("OnConfirmModalYesAsync");

        await AssertNothingAsync(page);
    }

    [Fact]
    public async Task No_dialog_opens_when_the_page_showed_something_else_while_the_paths_were_read()
    {
        // Only a large inventory reads them: a small one is held by the page.
        await using var page = await OpenChangedAsync("discard folder", isLarge: true);
        await ShowFoldersAsync(page);
        var held = page.Hold<IReadOnlyList<string>>();
        page.Reads.Answers["GetEntryPathsAsync"] = _ => held.Task;
        var discard = StartAsync(page, "discard folder");
        await page.UntilAsync(() => page.Reads.Named("GetEntryPathsAsync").Any(), "the paths are asked for");

        await page.GoToCommitAsync();
        held.SetResult(["src/a.cs", "src/b.cs"]);
        await discard;

        Assert.DoesNotContain("modal-dialog", await page.Renderer.HtmlAsync());
        await AssertNothingAsync(page);
    }

    /// <summary>B-8: a file is staged while the click on "Commit All" is on its way. The button that is there then is another one, so the click is for nobody and not for "Commit Staged".</summary>
    [Fact]
    public async Task A_click_on_commit_all_does_not_start_commit_staged()
    {
        await using var page = await OpenChangedAsync("commit all");
        await page.ScanAsync(null, "feature/x", ChangesPageFixture.Changed("src/a.cs"));
        await page.WhenAsync(h => h.Contains("Commit All"));
        var click = page.Renderer.KeptClick("Commit All");

        await page.ScanAsync(null, "feature/x", ChangesPageFixture.Staged("src/a.cs"));
        await page.WhenAsync(h => h.Contains("Commit Staged"));

        await Assert.ThrowsAsync<ArgumentException>(click); // nobody has this handler any more
        await AssertNothingAsync(page);
    }

    [Fact]
    public async Task A_commit_that_waits_for_its_message_is_made_after_the_person_went_to_a_commit()
    {
        await using var page = await OpenChangedAsync("commit with ai", message: null);
        var written = page.Hold<AiGenerationResult<GeneratedCommitMessage>>();
        page.Ai.Answers["GenerateCommitMessageAsync"] = _ => written.Task;

        await page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, false);
        await page.GoToCommitAsync();
        written.SetResult(new AiGenerationResult<GeneratedCommitMessage>(new GeneratedCommitMessage("Written", ""), null, "claude", null));

        await page.UntilAsync(() => page.Mutations.Contains("CommitAsync"), "the commit");
        Assert.Equal("Written", page.Operations.Named("CommitAsync")[0][3]);
    }

    [Theory]
    [InlineData("commit all")]
    [InlineData("commit staged")]
    public async Task Nothing_is_said_about_the_message_of_a_commit_that_may_not_start(string way)
    {
        await using var page = await OpenChangedAsync(way, message: null);
        await page.GoToCommitAsync();

        await StartAsync(page, way);

        await AssertNothingAsync(page);
    }

    [Fact]
    public async Task No_message_is_written_for_a_commit_that_may_not_start()
    {
        await using var page = await OpenChangedAsync("commit with ai", message: null);
        await page.GoToCommitAsync();

        await page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, false);

        await AssertNothingAsync(page);
        Assert.Empty(page.Ai.Named("GenerateCommitMessageAsync"));
    }

    /// <summary>An editor or an agent writes a file between the question and the click: nobody was asked about it, so the Worker is not told of it.</summary>
    [Theory]
    [InlineData("discard file", false, "src/a.cs")]
    [InlineData("discard folder", false, "src/a.cs", "src/b.cs")]
    [InlineData("discard folder", true, "src/a.cs", "src/b.cs")]
    [InlineData("discard repository", false, "src/a.cs", "src/b.cs")]
    [InlineData("discard repository", true, "src/a.cs", "src/b.cs")]
    [InlineData("discard selected", false, "src/a.cs", "src/b.cs")]
    [InlineData("discard all", false, "src/a.cs", "src/b.cs")]
    [InlineData("discard all", true, "src/a.cs", "src/b.cs")]
    public async Task Undo_takes_only_the_files_of_the_question(string way, bool isLarge, params string[] asked)
    {
        await using var page = await OpenChangedAsync(way, isLarge: isLarge);
        if (isLarge)
            await ShowFoldersAsync(page);
        await StartAsync(page, way);
        await page.WhenAsync(html => html.Contains("modal-dialog", StringComparison.Ordinal));

        await page.ScanAsync(null, "feature/x", [.. Files, Changed("src/late.cs")]);
        await page.UntilAsync(() => page.WorkingRows.FirstOrDefault(r => r.Kind == GitChangesTreeRowKind.Section && !r.IsStagedSection)?.Count == 3, "the late file is in the list");
        await AnswerAsync(page, way);

        await page.UntilAsync(() => page.Mutations.Count > 0, "the undo");
        Assert.Equal(asked, Assert.IsAssignableFrom<IReadOnlyList<string>>(Assert.Single(page.Operations.Named("DiscardAsync"))[5]));
    }

    /// <summary>"Undo all" asks with numbers, and they are those of the files that go.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_all_names_each_repository_with_the_files_that_go(bool isLarge)
    {
        await using var page = await CreateAsync();
        if (isLarge)
            page.Ctx.Resolve<IOptions<GitChangesOptions>>().Value.FullHydrationMaxEntries = 0;
        await page.ScanAsync(null, "feature/x", Files);
        await page.AddRepositoryAsync("second", page.Workspace, Changed("lib/x.txt"));
        await page.OpenListAsync();

        await StartAsync(page, "discard all");
        await page.WhenAsync(html => html.Contains("Undo all changes across 2 repositories (3 files)?", StringComparison.Ordinal));
        await AnswerAsync(page, "discard all");
        await page.UntilAsync(() => page.Mutations.Count == 2, "both");

        Assert.Equal(["lib/x.txt", "src/a.cs,src/b.cs"],
            page.Operations.Named("DiscardAsync").Select(a => string.Join(',', (IReadOnlyList<string>)a[5]!)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("discard folder")]
    [InlineData("discard repository")]
    [InlineData("discard all")]
    public async Task Undo_does_not_ask_when_the_files_could_not_be_read(string way)
    {
        await using var page = await OpenChangedAsync(way, isLarge: true);
        await ShowFoldersAsync(page);
        page.Reads.Answers["GetEntryPathsAsync"] = _ => Task.FromException<IReadOnlyList<string>>(new InvalidOperationException("no"));

        await StartAsync(page, way);

        await page.UntilAsync(() => page.Toasts.Message == "Could not read the files to undo.", "it is said");
        Assert.DoesNotContain("modal-dialog", await page.Renderer.HtmlAsync());
        Assert.Empty(page.Mutations);
    }

    /// <summary>Several repositories are undone at once: the one that refuses is named, and it is not counted as undone.</summary>
    [Theory]
    [InlineData("discard selected")]
    [InlineData("discard all")]
    public async Task An_undo_that_one_repository_refuses_names_it_and_does_not_count_it(string way)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(null, "feature/x", Files);
        await page.AddRepositoryAsync("second", page.Workspace, Changed("lib/x.txt"));
        await page.OpenListAsync();
        await SelectAsync(page, way);
        var first = page.Ctx.RepositoryId;
        page.Operations.Answers["DiscardAsync"] = args => Task.FromResult((int)args[2]! == first
            ? new GitChangesMutationResult { Success = true }
            : new GitChangesMutationResult { Success = false, ErrorMessage = "lib/x.txt: Nothing was discarded." });

        await StartAsync(page, way);
        await AnswerAsync(page, way);
        await page.UntilAsync(() => page.Mutations.Count == 2 && !page.IsJobRunning, "the end of the job");

        Assert.Equal("second: lib/x.txt: Nothing was discarded.", page.LastJob!.FailureText);
        Assert.Empty(page.Toasts.Toasts); // the strip of the page says it
        Assert.Equal("Undone 1 of 2 repositories...", page.LastJob!.DisplayMessage);
    }

    /// <summary>
    /// A new way to change a checkout is seen here, whatever service does it: a call that does not say that it only reads or
    /// shows something is listed, and each has a row in <see cref="Ways"/>. All of them go through StartPageJobFor or
    /// RunMutationAsync, which demand the click.
    /// </summary>
    [Fact]
    public void The_page_changes_a_checkout_only_in_the_known_places()
    {
        var calls = Directory.EnumerateFiles(Path.Combine(AppSource(), "Components", "Pages"), "WorkspaceGitChanges*.cs")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), $@"\b(?:\w+\.(?!{Harmless})(\w+Async)\(|ScopedExecutor\.ExecuteAsync<(\w+))")
                .Select(m => $"{Path.GetFileName(file)} {m.Groups[1].Value}{m.Groups[2].Value}"))
            .GroupBy(call => call).Select(g => $"{g.Key} {g.Count()}").Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(
        [
            "WorkspaceGitChanges.Ai.cs IWorkspaceAiGenerationOperations 2",
            "WorkspaceGitChanges.Discard.cs DiscardAsync 1",
            "WorkspaceGitChanges.MultiRepo.cs CommitAsync 1",
            "WorkspaceGitChanges.MultiRepo.cs IWorkspacePushOperations 1",
            "WorkspaceGitChanges.MultiRepo.cs PushAsync 1",
            "WorkspaceGitChanges.Mutations.cs StageAsync 3",
            "WorkspaceGitChanges.Mutations.cs UnstageAsync 3",
        ], calls);
    }

    /// <summary>The click was right, and the person is at a commit when the work begins. What has no job asks when it knows the checkout.</summary>
    [Theory]
    [InlineData("stage file")]
    [InlineData("discard file")]
    [InlineData("stage repository")]
    [InlineData("unstage all")]
    [InlineData("stage selected")]
    [InlineData("discard repository")]
    [InlineData("discard selected")]
    public async Task What_was_clicked_at_now_is_not_done_when_the_page_left_it_before_the_work_began(string way)
    {
        await using var page = await OpenChangedAsync(way);
        await page.OpenMapAsync();
        await page.WaitForEarlierJobsAsync();
        var isAsked = way.StartsWith("discard", StringComparison.Ordinal);
        if (isAsked)
            await StartAsync(page, way);
        Task LeaveAsync() => page.OnPageAsync(() => { _ = page.Map.OnReport(page.MapNumber, At()); return Task.CompletedTask; });
        var hasJob = !way.EndsWith("file", StringComparison.Ordinal);
        if (!hasJob)
            page.WhenThePathIsRead(LeaveAsync);

        // One turn: a job that was admitted begins after it.
        await page.OnPageAsync(() =>
        {
            _ = isAsked ? AnswerAsync(page, way) : StartAsync(page, way);
            return hasJob ? LeaveAsync() : Task.CompletedTask;
        });

        await page.UntilAsync(() => (page.LastJob?.FailureText + page.Toasts.Message).Contains("The timeline left Now, so nothing was changed.", StringComparison.Ordinal), "it is said");
        await page.WaitForEarlierJobsAsync();
        Assert.False(page.Field<ChangesPageState>("_page").Stop.IsNow);
        Assert.Empty(page.Mutations);
    }

    /// <summary>Names of calls that read, or change only what is shown or stored in the App.</summary>
    private const string Harmless =
        "Get|Find|FilesInOrder|Follow|Search|SelectFile|EntryExists|Resolve|TryResolve|IsOnBranch|Open|Show|GoTo|Scroll|Clear|SetDiff|SetHtml|Invoke|CreateDbContext|Dispose|Wait|"
        + "Refusal|MemberNames|Scan|Refresh|ReadNewest|Enqueue|Embed|Generate|PinProvider|WithOverlay|TryStart";

    internal static async Task<ChangesPageFixture> OpenChangedAsync(string way, string? message = "Message", bool isLarge = false)
    {
        var page = await CreateAsync();
        if (isLarge)
            page.Ctx.Resolve<IOptions<GitChangesOptions>>().Value.FullHydrationMaxEntries = 0;
        if (way == "commit with ai")
        {
            page.Ai.Answers["GetProvidersAsync"] = _ => Task.FromResult(new AiProviderMenu([new AiProviderOption("claude", "Claude", "", true, null, null, false, null)], "claude", null));
            page.Ctx.Resolve<WorkspaceGitChangesGenerateMessageOnCommitMemory>().Set(page.Ctx.WorkspaceId, true);
        }

        page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Set(page.Ctx.WorkspaceId, page.Workspace.Value, message ?? "");
        await page.ScanAsync(null, way == "commit on the default branch" ? "main" : "feature/x", Files);
        await page.OpenListAsync();
        await SelectAsync(page, way);
        return page;
    }

    /// <summary>A large inventory opens with its repositories closed.</summary>
    private static async Task ShowFoldersAsync(ChangesPageFixture page)
    {
        if (page.WorkingRows.All(r => r.Kind != GitChangesTreeRowKind.Folder || r.IsStagedSection))
            await page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.Tree.Rows.First(r => r.Kind == GitChangesTreeRowKind.Repository && !r.IsStagedSection)));
        await page.UntilAsync(() => page.WorkingRows.Any(r => r.Kind == GitChangesTreeRowKind.Folder && !r.IsStagedSection), "the folders");
    }

    internal static async Task SelectAsync(ChangesPageFixture page, string way)
    {
        if (way.EndsWith("selected", StringComparison.Ordinal))
        {
            var isStaged = way.StartsWith("unstage", StringComparison.Ordinal);
            foreach (var row in page.Tree.Rows.Where(r => r.Kind == GitChangesTreeRowKind.File && r.IsStagedSection == isStaged).ToList())
                await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new GitChangesFileSelectEventArgs(row, true, false)));
        }
    }

    /// <summary>What the click does. At a commit its element is gone, but a click can be on its way when the stop changes.</summary>
    internal static Task StartAsync(ChangesPageFixture page, string way)
    {
        var link = page.Ctx.WorkspaceRepositoryId;
        var tree = page.Tree;
        GitChangesStageEventArgs File(string path) => new(link, GitChangeOperationScope.ExplicitPaths, [path], KeyOf(GitChangesTreeRowKind.File, path));
        GitChangesStageEventArgs Folder(string path) => new(link, GitChangeOperationScope.Folder, [path], KeyOf(GitChangesTreeRowKind.Folder, path));
        string KeyOf(GitChangesTreeRowKind kind, string path) => page.WorkingRows.FirstOrDefault(r => r.Kind == kind && (r.FilePath ?? r.Label) == path && r.WorkspaceRepositoryId == link)?.Key ?? "";
        var repository = new GitChangesStageEventArgs(link, GitChangeOperationScope.Repository, [], way.EndsWith("repository", StringComparison.Ordinal)
            ? page.WorkingRows.FirstOrDefault(r => r.Kind == GitChangesTreeRowKind.Repository && r.WorkspaceRepositoryId == link && r.IsStagedSection == way.StartsWith("unstage", StringComparison.Ordinal))?.Key ?? "" : "");
        return way switch
        {
            "stage file" => page.OnPageAsync(() => tree.OnStage.InvokeAsync(File("src/a.cs"))),
            "stage folder" => page.OnPageAsync(() => tree.OnStage.InvokeAsync(Folder("src"))),
            "stage repository" => page.OnPageAsync(() => tree.OnStage.InvokeAsync(repository)),
            "unstage file" => page.OnPageAsync(() => tree.OnUnstage.InvokeAsync(File("lib/c.cs"))),
            "unstage folder" => page.OnPageAsync(() => tree.OnUnstage.InvokeAsync(Folder("lib"))),
            "unstage repository" => page.OnPageAsync(() => tree.OnUnstage.InvokeAsync(repository)),
            "stage selected" => page.OnPageAsync(() => tree.OnStageSelected.InvokeAsync()),
            "unstage selected" => page.OnPageAsync(() => tree.OnUnstageSelected.InvokeAsync()),
            "stage all" => page.OnPageAsync(() => tree.OnStageAllChanged.InvokeAsync()),
            "unstage all" => page.OnPageAsync(() => tree.OnUnstageAllStaged.InvokeAsync()),
            "discard file" => page.OnPageAsync(() => tree.OnDiscard.InvokeAsync(File("src/a.cs"))),
            "discard folder" => page.OnPageAsync(() => tree.OnDiscard.InvokeAsync(Folder("src"))),
            "discard repository" => page.OnPageAsync(() => tree.OnDiscard.InvokeAsync(repository)),
            "discard selected" => page.OnPageAsync(() => tree.OnDiscardSelected.InvokeAsync()),
            "discard all" => page.OnPageAsync(() => tree.OnDiscardAllChanged.InvokeAsync()),
            "commit all" or "commit on the default branch" => page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, false),
            "commit all and push" => page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, true),
            "commit staged" => page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.Staged, false),
            "commit staged and push" => page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.Staged, true),
            _ => throw new ArgumentOutOfRangeException(nameof(way), way, null),
        };
    }

    internal static async Task AnswerAsync(ChangesPageFixture page, string way)
    {
        if (way.StartsWith("discard", StringComparison.Ordinal))
            await page.CallAsync("OnConfirmModalYesAsync");
        else if (way == "commit on the default branch")
            await page.CallAsync("OnDefaultBranchWarningProceedAsync");
    }

    private static async Task AssertNothingAsync(ChangesPageFixture page)
    {
        await page.WaitForEarlierJobsAsync();
        Assert.Empty(page.Mutations);
        // Nothing is asked and nothing is said about something that may not start.
        Assert.DoesNotContain("modal-dialog", await page.Renderer.HtmlAsync());
        Assert.Empty(page.Toasts.Toasts);
        await page.CallAsync("OnConfirmModalYesAsync");
        await page.CallAsync("OnDefaultBranchWarningProceedAsync");
        await page.WaitForEarlierJobsAsync();
        Assert.Empty(page.Mutations);
    }

    internal static void SetField(ChangesPageFixture page, string name, object? value) =>
        page.Page.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(page.Page, value);
}
