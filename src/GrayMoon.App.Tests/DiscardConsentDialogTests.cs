using GrayMoon.App.Components.Features;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>A dialog offers to discard uncommitted changes only when the review read them, and passes on what it read.</summary>
public sealed class DiscardConsentDialogTests
{
    private const string Reason = "Its uncommitted changes could not be read. 'notes.txt' is in use.";

    [Fact]
    public async Task Remove_Feature_offers_no_discard_for_changes_the_review_could_not_read_and_says_why()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, new() { RepositoryName = "api", LiveStatusEstablished = true, WorktreeExists = true, HasUncommittedChanges = true, DiscardUnavailableReason = Reason });

        var html = await page.HtmlAsync();

        Assert.Contains($"api: {Reason}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"checkbox\" id=\"allow-discard", html, StringComparison.Ordinal);
    }

    /// <summary>"Not listed" is only said next to a list.</summary>
    /// <summary>An external worktree is one folder, and GrayMoon keeps nothing of its own in it.</summary>
    private const string IgnoredFilesOfOneFolder = "eleted with the folder too: files that Git ignores, such as build output or local settings, and files that Git was told not to check for changes.";

    private const string IgnoredFiles = "eleted with the folders too: files that Git ignores, such as build output or local settings, and files that Git was told not to check for changes. GrayMoon's own folder .graymoon, with any notes kept there, is deleted too.";

    [Fact]
    public async Task Remove_Feature_without_changes_names_the_ignored_files_and_speaks_of_no_list()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, CleanRepository("api"));

        var html = await page.HtmlAsync();

        Assert.Contains("D" + IgnoredFiles, html, StringComparison.Ordinal);
        Assert.DoesNotContain("Not listed", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_Feature_offers_the_discard_of_reviewed_changes_and_names_the_ignored_files()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, new() { RepositoryName = "api", LiveStatusEstablished = true, WorktreeExists = true, HasUncommittedChanges = true, HeadCommit = "abc123", WorkingTreeFingerprint = "reviewed" });

        var html = await page.HtmlAsync();

        Assert.Contains("type=\"checkbox\" id=\"allow-discard", html, StringComparison.Ordinal);
        Assert.Contains("Not listed, but d" + IgnoredFiles, html, StringComparison.Ordinal);
    }

    /// <summary>A person sees what they agree to lose before they agree: by name, with what exists nowhere else marked.</summary>
    [Fact]
    public async Task Remove_Feature_names_the_changes_above_the_consent_to_discard_them()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, DirtyRepository("api", new(60,
            [
                new("web-old/", "untrackedFolder", 14), new("notes.md", "untracked"), new("src/Added.cs", "added"),
                new("src/New.cs", "renamed", 1, "src/Old.cs"), new("README.md", "modified"), new("tools/lib/", "nestedRepository"), new("src/odd.cs", "aKindThisAppDoesNotKnow"),
            ])));

        var html = await page.HtmlAsync();

        // The list, then the warning that says "see above", then the consent.
        var warning = html.IndexOf("permanently deletes that work (see above)", StringComparison.Ordinal);
        Assert.InRange(html.IndexOf(">web-old/</bdi>", StringComparison.Ordinal), 1, warning);
        Assert.True(warning < html.IndexOf("id=\"allow-discard", StringComparison.Ordinal), html);
        var rows = Rows(html);
        Assert.Equal(
        [
            "tools/lib/ a repository of its own, move it out first: the folder is kept until then (if it is a link, only the link is deleted)", "web-old/ 14 files, exist nowhere else", "notes.md new, exists nowhere else",
            "src/Added.cs added, exists nowhere else", "src/New.cs renamed from src/Old.cs",
        ], rows);
        Assert.Contains("60 changes", html, StringComparison.Ordinal);
        Assert.Contains("and 40 more that are not listed here", html, StringComparison.Ordinal);

        await page.ClickAsync("Show 2 more");
        Assert.Equal(["README.md modified", "src/odd.cs changed"], Rows(await page.HtmlAsync())[5..]);
        await page.ClickAsync("Show fewer");
        Assert.Equal(rows, Rows(await page.HtmlAsync()));
    }

    /// <summary>What the closed line hides is not less important: it says how much of it exists nowhere else.</summary>
    [Fact]
    public async Task The_closed_line_of_the_Remove_dialog_says_how_much_behind_it_exists_nowhere_else()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, DirtyRepository("api", new(27, [.. Enumerable.Range(0, 7).Select(i => new UncommittedChange($"new{i}/", "untrackedFolder", i == 6 ? 20 : 1)), new("a.cs", "modified")])));

        var html = await page.HtmlAsync();

        Assert.Contains("Show 3 more (21 files exist nowhere else)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("not listed here", html, StringComparison.Ordinal);
    }

    /// <summary>The consent stands beside lists: it must not look as if they named everything it covers.</summary>
    [Fact]
    public async Task The_consent_says_for_how_many_repositories_the_files_could_not_be_listed()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<RemoveFeatureModal>(RemovePlanParameters(7, [DirtyRepository("api", new(1, [new("notes.md", "untracked")])), DirtyRepository("web", null), DirtyRepository("lib", null)]));

        var html = await page.HtmlAsync();

        Assert.Matches("Permanently discard uncommitted changes in 3 repositories \\(the files of 2 are not known\\)\\s*</label>", html);
    }

    [Fact]
    public async Task The_consent_says_nothing_about_lists_when_every_file_is_listed_or_counted()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, DirtyRepository("api", new(1, [new("notes.md", "untracked")])));

        var html = await page.HtmlAsync();

        Assert.Matches("Permanently discard uncommitted changes in 1 repository\\s*</label>", html);
        Assert.Contains("1 change<", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "Which files these are is not known.")]
    [InlineData(true, "No file is changed.")]
    public async Task Remove_Feature_does_not_show_changes_it_cannot_name_as_nothing(bool isKnown, string said)
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, DirtyRepository("api", isKnown ? new(0, []) : null, isOperationOnly: isKnown));

        var html = await page.HtmlAsync();

        Assert.True(html.IndexOf(said, StringComparison.Ordinal) is > 0 and var at && at < html.IndexOf("id=\"allow-discard", StringComparison.Ordinal), html);
        Assert.Equal(isKnown, !html.Contains("not known", StringComparison.Ordinal));
        Assert.Equal(!isKnown, html.Contains("Uncommitted changes that would be deleted:", StringComparison.Ordinal));
        Assert.Empty(Rows(html));
    }

    [Fact]
    public async Task Remove_Feature_keeps_the_heading_of_the_changes_when_only_one_of_two_repositories_has_some()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<RemoveFeatureModal>(RemovePlanParameters(7, [DirtyRepository("api", new(0, []), isOperationOnly: true), DirtyRepository("web", new(1, [new("notes.md", "untracked")]))]));

        Assert.Contains("Uncommitted changes that would be deleted:", await page.HtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>Each changed path in the dialog as a person reads it: the path, then what happened to it.</summary>
    private static List<string> Rows(string html) =>
        [.. System.Text.RegularExpressions.Regex.Matches(html, "<li class=\"remove-feature-changes__row\"[^>]*>([\\s\\S]*?)</li>")
            .Select(m => System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(m.Groups[1].Value, "</?bdi[^>]*>|<!--.*?-->", ""), "<[^>]+>|\\s+", " "))
            .Select(text => System.Text.RegularExpressions.Regex.Replace(text, " +", " ").Trim())];

    /// <summary>The dialog shows another Feature, or none, when the answer comes. A removal a person confirmed still says what became of it.</summary>
    [Theory]
    [InlineData("same", false)]
    [InlineData("other", false)]
    [InlineData("closed", false)]
    [InlineData("same", true)]
    [InlineData("other", true)]
    public async Task A_removal_that_could_not_start_is_never_shown_for_another_Feature(string shown, bool isRefused)
    {
        var confirmed = new TaskCompletionSource<FeatureRemovalLeave>(TaskCreationOptions.RunContinuationsAsynchronously);
        var departure = Recorder<IFeatureRemovalDeparture>.Create();
        departure.Answers[nameof(IFeatureRemovalDeparture.ConfirmAsync)] = _ => confirmed.Task;
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers["GetFeatureStatusAsync"] = args => Task.FromResult<FeatureStatusSnapshot?>(new(((WorkspaceFeatureContextId)args[0]!).Value == 7 ? "login-page" : "another", null, false, []));
        await using var services = Services(features, departure).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<RemoveFeatureModal>(RemoveParameters(7, CleanRepository("api")));
        var click = page.ClickAsync("Remove Feature");

        if (shown != "same")
            await page.SetParametersAsync(RemoveParameters(8, CleanRepository("web"), visible: shown == "other"));
        if (isRefused)
            confirmed.SetResult(FeatureRemovalLeave.AlreadyQueued());
        else
            confirmed.SetException(new InvalidOperationException("the database is busy"));
        await click;

        var said = isRefused ? FeatureRemovalLeave.AlreadyQueued().Error! : "the database is busy";
        var html = await page.HtmlAsync();
        var cards = services.GetRequiredService<MessageCornerService>().Results;
        if (shown == "same")
        {
            Assert.Contains(said, html, StringComparison.Ordinal);
            Assert.Empty(cards);
            return;
        }

        Assert.DoesNotContain(said, html, StringComparison.Ordinal);
        var card = Assert.Single(cards);
        Assert.Equal((MessageSeverity.Error, "Remove Feature login-page", said), (card.Severity, card.Title, card.Text));
    }

    /// <summary>
    /// The tick follows the recorded pull requests until the person decides; a review of the details does not decide again.
    /// What is ticked when the person confirms is what the removal gets.
    /// </summary>
    [Theory]
    [InlineData(1, 1, false, null, true)]
    [InlineData(2, 1, false, null, false)]
    [InlineData(0, 0, true, null, false)]
    [InlineData(1, 1, true, null, true)]
    [InlineData(1, 1, true, false, false)]
    [InlineData(2, 1, true, true, true)]
    [InlineData(1, 1, false, false, false)]
    public async Task The_pull_of_the_Workspace_is_ticked_for_a_merged_Feature_and_the_choice_of_the_person_stays(
        int pullRequests, int merged, bool isReviewed, bool? choice, bool expected)
    {
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers["GetRemoveFeatureSummaryAsync"] = _ => Task.FromResult(new RemoveFeatureSummary
        {
            Success = true, FeatureName = "login-page", RepositoryCount = 2, RecordedPullRequestCount = pullRequests, RecordedMergedPullRequestCount = merged,
        });
        features.Answers["AnalyzeRemoveFeatureAsync"] = _ => Task.FromResult(new RemoveFeaturePlan { Success = true, Repositories = [CleanRepository("api")] });
        RemoveFeatureOptions? confirmed = null;
        var departure = Recorder<IFeatureRemovalDeparture>.Create();
        departure.Answers[nameof(IFeatureRemovalDeparture.ConfirmAsync)] = args =>
        {
            confirmed = (RemoveFeatureOptions)args[1]!;
            return Task.FromResult(FeatureRemovalLeave.AlreadyQueued());
        };
        await using var services = Services(features, departure).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<RemoveFeatureModal>(RemovePlanParameters(7, null));

        Assert.Contains("Pull changes into the Workspace", await page.HtmlAsync(), StringComparison.Ordinal);
        if (choice is { } ticked)
            await page.CheckAsync("quick-pull-workspace", ticked);
        if (isReviewed)
        {
            await page.ClickAsync("Review details");
            Assert.Contains("id=\"pull-workspace\"", await page.HtmlAsync(), StringComparison.Ordinal);
        }

        await page.ClickAsync("Remove Feature");

        Assert.Equal(expected, confirmed!.PullWorkspace);
    }

    /// <summary>The dialog opened on details a page already has: the same rule, from the pull requests in them.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task A_dialog_that_opens_on_the_details_ticks_the_pull_by_the_same_rule(bool? isMerged, bool expected)
    {
        RemoveFeatureOptions? confirmed = null;
        var departure = Recorder<IFeatureRemovalDeparture>.Create();
        departure.Answers[nameof(IFeatureRemovalDeparture.ConfirmAsync)] = args =>
        {
            confirmed = (RemoveFeatureOptions)args[1]!;
            return Task.FromResult(FeatureRemovalLeave.AlreadyQueued());
        };
        await using var services = Services(departure: departure).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, new() { RepositoryName = "api", LiveStatusEstablished = true, WorktreeExists = true, PullRequestNumber = isMerged is null ? null : 11, PullRequestMerged = isMerged });

        await page.ClickAsync("Remove Feature");

        Assert.Equal(expected, confirmed!.PullWorkspace);
    }

    /// <summary>The second click was answered "already being removed" after the dialog had closed: an error card, although all was well.</summary>
    [Fact]
    public async Task A_second_click_while_the_removal_is_confirmed_asks_for_nothing_and_says_nothing()
    {
        await using var d = await PendingRemoval.StartAsync();

        Assert.Matches("data-default-action[^>]*disabled[^>]*>\\s*Remove Feature|disabled[^>]*data-default-action[^>]*>\\s*Remove Feature", await d.Page.HtmlAsync());
        var second = d.Page.ClickAsync("Remove Feature");
        await d.Page.HtmlAsync();

        Assert.Single(d.Answers).SetResult(FeatureRemovalLeave.AlreadyQueued());
        await Task.WhenAll(d.Click, second);
    }

    /// <summary>What is confirmed for one Feature does not hold up the dialog of another one.</summary>
    [Fact]
    public async Task Another_Feature_can_be_removed_while_the_first_one_is_still_confirmed()
    {
        await using var d = await PendingRemoval.StartAsync();

        await d.Page.SetParametersAsync(RemoveParameters(8, CleanRepository("web")));
        var second = d.Page.ClickAsync("Remove Feature");
        // Back to the first one: it is still being confirmed.
        await d.Page.SetParametersAsync(RemoveParameters(7, CleanRepository("api")));
        var third = d.Page.ClickAsync("Remove Feature");
        await d.Page.HtmlAsync();

        Assert.Equal(2, d.Answers.Count);
        d.Answers.ForEach(a => a.SetResult(FeatureRemovalLeave.AlreadyQueued()));
        await Task.WhenAll(d.Click, second, third);
    }

    [Fact]
    public async Task The_card_of_a_removal_that_could_not_start_goes_when_the_person_tries_again()
    {
        await using var d = await PendingRemoval.StartAsync();
        await d.Page.SetParametersAsync(RemoveParameters(7, null, visible: false));
        d.Answers[0].SetException(new InvalidOperationException("the database is busy"));
        await d.Click;
        Assert.Single(d.Cards);

        await d.Page.SetParametersAsync(RemoveParameters(7, CleanRepository("api")));
        var again = d.Page.ClickAsync("Remove Feature");

        Assert.Empty(d.Cards);
        d.Answers[1].SetResult(FeatureRemovalLeave.ToWorkspace(new WorkspaceFeatureContextInfo { ContextId = new(1), WorkspaceId = 1, IsSpecialWorkspace = true }, "/workspaces/1"));
        await again;
        Assert.Empty(d.Cards);
    }

    [Fact]
    public async Task A_removal_that_could_not_start_is_said_when_the_person_left_the_page()
    {
        await using var d = await PendingRemoval.StartAsync();

        await d.Page.DisposeAsync();
        d.Answers[0].SetException(new InvalidOperationException("the database is busy"));
        await d.Click;

        Assert.Equal("the database is busy", Assert.Single(d.Cards).Text);
    }

    /// <summary>The Remove dialog of Feature 7 after a click on Remove Feature that has no answer yet.</summary>
    private sealed class PendingRemoval(ServiceProvider services) : IAsyncDisposable
    {
        public ComponentTestRenderer Page { get; } = new(services);
        public List<TaskCompletionSource<FeatureRemovalLeave>> Answers { get; } = [];
        public Task Click { get; private set; } = Task.CompletedTask;
        public IReadOnlyList<CornerResult> Cards => services.GetRequiredService<MessageCornerService>().Results;

        public static async Task<PendingRemoval> StartAsync()
        {
            var departure = Recorder<IFeatureRemovalDeparture>.Create();
            var d = new PendingRemoval(Services(departure: departure).BuildServiceProvider());
            departure.Answers[nameof(IFeatureRemovalDeparture.ConfirmAsync)] = _ =>
            {
                d.Answers.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                return d.Answers[^1].Task;
            };
            await d.Page.RenderAsync<RemoveFeatureModal>(RemoveParameters(7, CleanRepository("api")));
            d.Click = d.Page.ClickAsync("Remove Feature");
            return d;
        }

        public async ValueTask DisposeAsync()
        {
            await Page.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    /// <summary>The grid of the Feature leaves these repositories out, so this list is where a person sees them.</summary>
    [Fact]
    public async Task The_panel_names_the_repositories_that_need_repair_or_are_being_removed_with_their_state()
    {
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers["GetFeatureStatusAsync"] = _ => Task.FromResult<FeatureStatusSnapshot?>(new("login-page", null, false,
            [new("api", "Ready", null), new("web", "NeedsRepair", "The folder is missing."), new("lib", "Removing", null)]));
        await using var services = Services(features).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<FeatureStatusPanel>(new() { ["IsVisible"] = true, ["FeatureContextId"] = new WorkspaceFeatureContextId(1) });

        var html = await page.HtmlAsync();

        Assert.Matches(@">web</strong>\s*<span[^>]*>Needs attention</span>", html);
        Assert.Matches(@">lib</strong>\s*<span[^>]*>Removing</span>", html);
        Assert.Contains("The folder is missing.", html);
    }

    /// <summary>A roll back deletes the folders at the click, so what no list names is said before it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_panel_says_above_Roll_back_which_files_go_with_the_folders(bool isRemoveIncomplete)
    {
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers["GetFeatureStatusAsync"] = _ => Task.FromResult<FeatureStatusSnapshot?>(new("login-page", null, isRemoveIncomplete, []));
        await using var services = Services(features).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<FeatureStatusPanel>(new() { ["IsVisible"] = true, ["FeatureContextId"] = new WorkspaceFeatureContextId(1) });

        var html = await page.HtmlAsync();

        var note = html.IndexOf("Roll back deletes the folders of this Feature. D" + IgnoredFiles, StringComparison.Ordinal);
        Assert.Equal(!isRemoveIncomplete, note > 0);
        // Every text that leads to this button calls it Repair.
        Assert.True(isRemoveIncomplete || note < html.IndexOf("Repair</button>", StringComparison.Ordinal), html);
    }

    private static RemoveFeatureRepositoryPlan CleanRepository(string name) =>
        new() { RepositoryName = name, LiveStatusEstablished = true, WorktreeExists = true, AheadOfDefault = 0 };

    [Fact]
    public async Task Remove_Feature_names_a_folder_that_is_no_worktree_any_more_and_lets_the_removal_go_on()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, new() { RepositoryName = "api", WorktreeExists = true, IsUnregisteredFolder = true, Warning = WorkspaceFeatureOperations.UnregisteredFolderMessage });

        var html = await page.HtmlAsync();

        Assert.Contains(WorkspaceFeatureOperations.UnregisteredFolderMessage, html, StringComparison.Ordinal);
        Assert.DoesNotContain("Live worktree status unavailable", html, StringComparison.Ordinal);
        Assert.DoesNotContain("safe to remove", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"allow-discard", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_Feature_shows_the_rest_of_an_earlier_removal_as_no_unsaved_work()
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, new() { RepositoryName = "api", WorktreeExists = true, IsUnregisteredFolder = true, IsRemovalLeftover = true, Warning = "The rest of it." });

        var html = await page.HtmlAsync();

        Assert.Contains("The rest of it.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Live worktree status unavailable", html, StringComparison.Ordinal);
        Assert.DoesNotContain("been saved", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_quick_Remove_dialog_names_the_ignored_files()
    {
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers[nameof(IWorkspaceFeatureOperations.GetRemoveFeatureSummaryAsync)] = _ => Task.FromResult(new RemoveFeatureSummary { Success = true, FeatureName = "login" });
        await using var services = Services(features).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);

        await RenderRemoveAsync(page, null);

        Assert.Contains("D" + IgnoredFiles, await page.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_external_worktree_is_forced_with_the_changes_its_review_showed()
    {
        await using var f = await WorktreeDialog.OpenAsync(new() { Success = true, IsDirty = true, RequiresForce = true, WorktreePath = "C:/wt", Summary = "C:/wt", HeadCommit = "abc123", WorkingTreeFingerprint = "reviewed" });

        await f.Page.ClickAsync("Remove Anyway");
        await f.Page.ClickAsync("Remove");

        var options = Assert.IsType<ExternalWorktreeCleanupOptions>(Assert.Single(f.Worktrees.Named(nameof(IWorkspaceExternalWorktreeOperations.RemoveExternalWorktreeAsync)))[3]);
        Assert.True(options.AllowForceRemoveDirty);
        Assert.Equal(("reviewed", "abc123"), (options.ReviewedWorkingTreeFingerprint, options.ReviewedHeadCommit));
        // Refused: what is there now has to be looked at again before anything is discarded.
        var html = await f.Page.HtmlAsync();
        Assert.Contains("changed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove external worktree at", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, Reason)]
    [InlineData(false, "This folder could not be inspected. Look at the folder and delete it yourself if you no longer need it.")]
    public async Task An_external_worktree_the_review_could_not_read_cannot_be_forced(bool inspected, string shown)
    {
        await using var f = await WorktreeDialog.OpenAsync(new()
        {
            Success = inspected, Error = inspected ? null : shown, IsDirty = inspected, RequiresForce = inspected,
            WorktreePath = "C:/wt", Summary = "C:/wt", DiscardUnavailableReason = inspected ? shown : null,
        });

        var html = await f.Page.HtmlAsync();

        Assert.Contains(shown, html, StringComparison.Ordinal);
        // GrayMoon cannot go on, so the person gets the folder and what to do with it.
        Assert.Contains("C:/wt", html, StringComparison.Ordinal);
        Assert.Contains("Look at the folder and delete it yourself if you no longer need it.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove Anyway", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Force Delete", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_that_ends_late_does_not_take_over_the_consent_for_another_worktree()
    {
        var slow = new TaskCompletionSource<ExternalWorktreeCleanupPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var f = await WorktreeDialog.OpenWithReviewsAsync(path => path == "C:/wt" ? slow.Task : Task.FromResult(Dirty(path)));
        await f.AskAsync("C:/wt2");
        await f.Page.ClickAsync("Remove Anyway");

        slow.SetResult(Dirty("C:/wt"));
        await f.Page.Dispatcher.InvokeAsync(() => { });
        await f.Page.ClickAsync("Remove");

        var removal = Assert.Single(f.Worktrees.Named(nameof(IWorkspaceExternalWorktreeOperations.RemoveExternalWorktreeAsync)));
        Assert.Equal("C:/wt2", removal[2]);
        Assert.Equal("changes in C:/wt2", Assert.IsType<ExternalWorktreeCleanupOptions>(removal[3]).ReviewedWorkingTreeFingerprint);
        // The review nobody waits for any more was told to stop.
        Assert.True(Assert.IsType<CancellationToken>(f.Worktrees.Named(nameof(IWorkspaceExternalWorktreeOperations.AnalyzeExternalWorktreeCleanupAsync))[0][^1]).IsCancellationRequested);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("another repository")]
    public async Task The_consent_ends_when_the_branch_dialog_closes_or_shows_another_repository(string change)
    {
        await using var f = await WorktreeDialog.OpenWithReviewsAsync(path => Task.FromResult(Dirty(path)));
        await f.Page.ClickAsync("Remove Anyway");

        if (change == "closed")
        {
            await f.Page.SetParametersAsync(WorktreeDialog.Parameters(repositoryId: 2, visible: false));
            await f.Page.SetParametersAsync(WorktreeDialog.Parameters(repositoryId: 2));
        }
        else
        {
            await f.Page.SetParametersAsync(WorktreeDialog.Parameters(repositoryId: 20));
        }

        var html = await f.Page.HtmlAsync();
        Assert.Contains("feature/old", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove external worktree at", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove Anyway", html, StringComparison.Ordinal);
    }

    /// <summary>The same list as in Remove Feature, above both questions, and the consent is for the changes it showed.</summary>
    [Fact]
    public async Task An_external_worktree_names_the_changes_above_the_question_to_discard_them()
    {
        await using var f = await WorktreeDialog.OpenAsync(new()
        {
            Success = true, RepositoryName = "api", IsDirty = true, RequiresForce = true, WorktreePath = "C:/wt", Summary = "C:/wt", HeadCommit = "abc123", WorkingTreeFingerprint = "reviewed",
            Changes = new(20, [new("web-old/", "untrackedFolder", 14), new("notes.md", "untracked"), .. Enumerable.Range(1, 4).Select(i => new UncommittedChange($"src/{i}.cs", "modified"))]),
        });

        string[] first = ["web-old/ 14 files, exist nowhere else", "notes.md new, exists nowhere else", "src/1.cs modified", "src/2.cs modified", "src/3.cs modified"];
        await ExpectAsync("Removing it will discard those changes.", first);
        await f.Page.ClickAsync("Show 1 more");
        await f.Page.ClickAsync("Remove Anyway");
        // What a person opened stays open while they answer.
        await ExpectAsync("and discard its uncommitted changes?", [.. first, "src/4.cs modified"]);
        await f.Page.ClickAsync("Remove");

        var options = Assert.IsType<ExternalWorktreeCleanupOptions>(Assert.Single(f.Worktrees.Named(nameof(IWorkspaceExternalWorktreeOperations.RemoveExternalWorktreeAsync)))[3]);
        Assert.Equal(("reviewed", "abc123"), (options.ReviewedWorkingTreeFingerprint, options.ReviewedHeadCommit));

        async Task ExpectAsync(string question, string[] rows)
        {
            var html = await f.Page.HtmlAsync();
            Assert.Equal(rows, Rows(html));
            Assert.Contains("20 changes", html, StringComparison.Ordinal);
            var (note, asked) = (html.IndexOf("Not listed, but d" + IgnoredFilesOfOneFolder, StringComparison.Ordinal), html.IndexOf(question, StringComparison.Ordinal));
            Assert.InRange(html.IndexOf("Uncommitted changes that would be deleted:", StringComparison.Ordinal), 1, html.IndexOf(">web-old/</bdi>", StringComparison.Ordinal));
            var lastRow = html.LastIndexOf("</li>", StringComparison.Ordinal);
            Assert.True(lastRow > 0 && lastRow < note && note < asked, html);
        }
    }

    /// <summary>Nobody saw what is in it, so there is no consent to discard: git and the Worker keep a worktree with changes.</summary>
    [Fact]
    public async Task An_external_worktree_that_could_not_be_checked_is_removed_without_force()
    {
        await using var f = await WorktreeDialog.OpenAsync(new() { Success = true, WorktreeStatusUnknown = true, WorktreeExists = true, WorktreePath = "C:/wt", Summary = "C:/wt", HeadCommit = "abc123" });
        Assert.DoesNotContain("Remove Anyway", await f.Page.HtmlAsync(), StringComparison.Ordinal);

        await f.Page.ClickAsync("Remove");

        var options = Assert.IsType<ExternalWorktreeCleanupOptions>(Assert.Single(f.Worktrees.Named(nameof(IWorkspaceExternalWorktreeOperations.RemoveExternalWorktreeAsync)))[3]);
        Assert.False(options.AllowForceRemoveDirty);
    }

    /// <summary>An unfinished merge or rebase ends with the folder: it is named in both questions, with or without changed files, and needs the same consent.</summary>
    [Theory]
    [InlineData(false, "has an unfinished merge, rebase, revert or bisect.", "Removing it will discard that.", "and discard its unfinished merge, rebase, revert or bisect?")]
    [InlineData(true, "has uncommitted changes and an unfinished merge, rebase, revert or bisect.", "Removing it will discard that.", "and discard its uncommitted changes and unfinished merge, rebase, revert or bisect?")]
    public async Task An_external_worktree_names_an_unfinished_merge_or_rebase(bool isDirty, string said, string effect, string question)
    {
        await using var f = await WorktreeDialog.OpenAsync(new()
        {
            Success = true, RepositoryName = "api", IsDirty = isDirty, HasOperationInProgress = true, RequiresForce = true, WorktreeExists = true, WorktreePath = "C:/wt", Summary = "C:/wt", HeadCommit = "abc123", WorkingTreeFingerprint = "reviewed",
            Changes = isDirty ? new(1, [new("a.cs", "conflicted")]) : new(0, []),
        });

        var html = await f.Page.HtmlAsync();
        Assert.Contains("C:/wt " + said, html, StringComparison.Ordinal);
        Assert.Contains(effect, html, StringComparison.Ordinal);
        Assert.Equal(!isDirty, html.Contains("No file is changed. An unfinished merge, rebase, revert or bisect ends with the folder.", StringComparison.Ordinal));
        Assert.Equal(isDirty, html.Contains("Uncommitted changes that would be deleted:", StringComparison.Ordinal));
        await f.Page.ClickAsync("Remove Anyway");
        Assert.Contains("Remove external worktree at C:/wt " + question, await f.Page.HtmlAsync(), StringComparison.Ordinal);
        await f.Page.ClickAsync("Remove");

        var options = Assert.IsType<ExternalWorktreeCleanupOptions>(Assert.Single(f.Worktrees.Named(nameof(IWorkspaceExternalWorktreeOperations.RemoveExternalWorktreeAsync)))[3]);
        Assert.Equal((true, "reviewed", "abc123"), (options.AllowForceRemoveDirty, options.ReviewedWorkingTreeFingerprint, options.ReviewedHeadCommit));
    }

    /// <summary>What GrayMoon could not read is not discarded, also when it is only an unfinished merge.</summary>
    [Fact]
    public async Task An_unfinished_merge_the_review_could_not_read_cannot_be_forced()
    {
        await using var f = await WorktreeDialog.OpenAsync(new() { Success = true, HasOperationInProgress = true, RequiresForce = true, WorktreeExists = true, WorktreePath = "C:/wt", Summary = "C:/wt", DiscardUnavailableReason = Reason });

        var html = await f.Page.HtmlAsync();

        Assert.Contains("C:/wt has an unfinished merge, rebase, revert or bisect.", html, StringComparison.Ordinal);
        Assert.Contains(Reason, html, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove Anyway", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove external worktree at", html, StringComparison.Ordinal);
    }

    /// <summary>The list makes the question longer than four rows of branches: the box grows while it is asked, and the question comes into view with its review.</summary>
    [Fact]
    public async Task The_list_of_branches_makes_room_for_the_changes_of_an_external_worktree_only_while_it_asks()
    {
        var slow = new TaskCompletionSource<ExternalWorktreeCleanupPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var f = await WorktreeDialog.OpenWithReviewsAsync(_ => slow.Task);
        Assert.DoesNotContain("branch-list--asks", await f.Page.HtmlAsync(), StringComparison.Ordinal);
        var scrolled = f.Browser.ScrollCount;

        slow.SetResult(Dirty("C:/wt"));
        await f.Page.HtmlWhenAsync(html => html.Contains("branch-list--asks", StringComparison.Ordinal));
        Assert.Equal(scrolled + 1, f.Browser.ScrollCount);

        await f.Page.ClickWhereAsync(a => (a.GetValueOrDefault("class") as string)?.Contains("btn-outline-secondary btn-sm", StringComparison.Ordinal) == true);
        Assert.DoesNotContain("branch-list--asks", await f.Page.HtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>"Not known" is never shown as nothing, there is a list only where changes would be deleted, and ignored files are named wherever the folder is.</summary>
    [Theory]
    [InlineData("not known", true, "Not listed, but d")]
    [InlineData("clean", false, "D")]
    [InlineData("not on disk", false, null)]
    [InlineData("status unknown", false, "D")]
    [InlineData("status unknown, not on disk", false, null)]
    [InlineData("folder gone", false, null)]
    [InlineData("status unknown, folder gone", false, null)]
    [InlineData("cannot be discarded", false, null)]
    public async Task An_external_worktree_says_what_its_removal_deletes(string review, bool isListShown, string? note)
    {
        var isDirty = review is "not known" or "cannot be discarded";
        var isUnknown = review.StartsWith("status unknown", StringComparison.Ordinal);
        var isFolderGone = review.EndsWith("folder gone", StringComparison.Ordinal);
        await using var f = await WorktreeDialog.OpenAsync(new()
        {
            Success = true, RepositoryName = "api", IsDirty = isDirty, RequiresForce = isDirty, WorktreeExists = !isFolderGone && !review.EndsWith("not on disk", StringComparison.Ordinal), IsFolderGone = isFolderGone, WorktreeStatusUnknown = isUnknown, WorktreePath = "C:/wt", Summary = "C:/wt", HeadCommit = "abc123",
            WorkingTreeFingerprint = review == "not known" ? "reviewed" : null, DiscardUnavailableReason = review == "cannot be discarded" ? Reason : null,
        });

        var html = await f.Page.HtmlAsync();

        Assert.Equal(isListShown, html.Contains("Which files these are is not known. Look in the folder before you discard them", StringComparison.Ordinal));
        Assert.Equal(isListShown, html.Contains("Uncommitted changes that would be deleted:", StringComparison.Ordinal));
        Assert.Equal(note is null ? 0 : 1, System.Text.RegularExpressions.Regex.Count(html, IgnoredFilesOfOneFolder));
        Assert.Contains(note is null ? "" : note + IgnoredFilesOfOneFolder, html, StringComparison.Ordinal);
        Assert.DoesNotContain(".graymoon", html, StringComparison.Ordinal);
        Assert.Equal(isUnknown, html.Contains("GrayMoon could not check this worktree for uncommitted changes.", StringComparison.Ordinal));
        // Changes in a folder that is there keep it. What was staged in one that is gone goes with git's entry.
        Assert.Equal(review == "status unknown", html.Contains("If it has any, it is kept.", StringComparison.Ordinal));
        const string OnlyTheEntry = " Only Git's entry for it can be removed. If it is, changes that were staged in it, if there are any, go with the entry.";
        Assert.Equal(review == "folder gone", html.Contains("The folder is not there." + OnlyTheEntry, StringComparison.Ordinal));
        // Unread, git's word is all there is, and git also misses a folder that only lost its .git file.
        Assert.Equal(review == "status unknown, folder gone", html.Contains("Git does not find the folder." + OnlyTheEntry, StringComparison.Ordinal));
        // With the sentence the question can be longer than four rows of branches, so the box makes room for it.
        Assert.Equal(note is not null || isFolderGone, html.Contains("branch-list--asks", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_question_names_the_uncommitted_changes_it_will_discard()
    {
        await using var f = await WorktreeDialog.OpenWithReviewsAsync(path => Task.FromResult(Dirty(path)));
        await f.Page.ClickAsync("Remove Anyway");

        Assert.Contains("Remove external worktree at C:/wt and discard its uncommitted changes?", await f.Page.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_branch_that_git_refuses_to_delete_asks_to_force_only_that_branch()
    {
        await using var f = await WorktreeDialog.OpenWithReviewsAsync(path => Task.FromResult(Dirty(path)));
        var slow = new TaskCompletionSource<BranchHttpOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Branches.Answers[nameof(IWorkspaceBranchOperations.DeleteBranchAsync)] = _ => slow.Task;
        await f.DeleteBranchClickAsync("feature/a");
        var deletion = f.Page.ClickAsync("Delete");
        await f.DeleteBranchClickAsync("feature/b");

        slow.SetResult(BranchHttpOutcome.Ok(new DeleteBranchApiResult { Success = false, Error = "error: the branch 'feature/a' is not fully merged" }));
        await deletion;

        var html = await f.Page.HtmlAsync();
        Assert.DoesNotContain("may result in lost commits", html, StringComparison.Ordinal);
        Assert.Contains("'feature/a' is not fully merged", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("the page is left")]
    [InlineData("other repositories")]
    public async Task The_countdown_of_Return_to_Default_ends_with_what_it_was_started_for(string change)
    {
        await using var services = Services().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        var proceeded = 0;
        await page.RenderAsync<ReturnToDefaultOptionsModal>(Parameters("api"));
        var countdown = page.ClickAsync("Proceed");

        if (change == "the page is left")
            await page.DisposeAsync();
        else
            await page.SetParametersAsync(Parameters("web"));

        // Cancelled, not run out: the countdown takes five seconds.
        await countdown.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, proceeded);

        Dictionary<string, object?> Parameters(string repository) => new()
        {
            [nameof(ReturnToDefaultOptionsModal.IsVisible)] = true,
            [nameof(ReturnToDefaultOptionsModal.RepoItems)] = new[] { new GrayMoon.App.Models.ReturnToDefaultRepoItem(repository, "feature/x", false, null, 2) },
            [nameof(ReturnToDefaultOptionsModal.OnProceed)] = EventCallback.Factory.Create(this, () => { proceeded++; }),
        };
    }

    [Fact]
    public async Task A_review_of_one_Feature_does_not_fill_the_Remove_dialog_of_another()
    {
        var slow = new TaskCompletionSource<RemoveFeaturePlan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers[nameof(IWorkspaceFeatureOperations.GetRemoveFeatureSummaryAsync)] = _ => Task.FromResult(new RemoveFeatureSummary { Success = true, FeatureName = "login" });
        features.Answers[nameof(IWorkspaceFeatureOperations.AnalyzeRemoveFeatureAsync)] = _ => slow.Task;
        await using var services = Services(features).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await RenderRemoveAsync(page, null);
        var review = page.ClickAsync("Review details");

        await page.SetParametersAsync(RemoveParameters(8, DirtyRepository("other-feature")));
        await page.CheckAsync("allow-discard", true);
        slow.SetResult(new RemoveFeaturePlan { Success = true, Repositories = [DirtyRepository("first-feature")] });
        await review;

        var html = await page.HtmlAsync();
        Assert.Contains("other-feature", html, StringComparison.Ordinal);
        Assert.DoesNotContain("first-feature", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_consents_of_the_Remove_dialog_end_when_it_closes_or_shows_another_Feature(bool closed)
    {
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers[nameof(IWorkspaceFeatureOperations.GetRemoveFeatureSummaryAsync)] = _ => Task.FromResult(new RemoveFeatureSummary { Success = true, FeatureName = "login" });
        await using var services = Services(features).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<RemoveFeatureModal>(RemoveParameters(7, DirtyRepository("first-feature")));
        await page.CheckAsync("allow-discard", true);

        if (closed)
            await page.SetParametersAsync(RemoveParameters(7, null, visible: false));
        await page.SetParametersAsync(RemoveParameters(closed ? 7 : 8, null));

        Assert.DoesNotContain("first-feature", await page.HtmlAsync(), StringComparison.Ordinal);
        Assert.Contains("Review details", await page.HtmlAsync(), StringComparison.Ordinal);
    }

    private static ExternalWorktreeCleanupPlan Dirty(string path) =>
        new() { Success = true, IsDirty = true, RequiresForce = true, WorktreePath = path, Summary = path, HeadCommit = "abc123", WorkingTreeFingerprint = $"changes in {path}" };

    private static RemoveFeatureRepositoryPlan DirtyRepository(string name, UncommittedChanges? changes = null, bool isOperationOnly = false) => new()
    {
        RepositoryName = name, LiveStatusEstablished = true, WorktreeExists = true, HasUncommittedChanges = !isOperationOnly, HasConflicts = isOperationOnly,
        HeadCommit = "abc123", WorkingTreeFingerprint = "reviewed", Changes = changes,
    };

    /// <summary>What the Remove dialog hands over when a person reviews <paramref name="plan"/> and clicks Remove Feature.</summary>
    internal static async Task<RemoveFeatureOptions> OptionsTheDialogSendsAsync(RemoveFeaturePlan plan)
    {
        var departure = Recorder<IFeatureRemovalDeparture>.Create();
        departure.Answers[nameof(IFeatureRemovalDeparture.ConfirmAsync)] = _ => Task.FromResult(FeatureRemovalLeave.AlreadyQueued());
        await using var services = Services(departure: departure).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<RemoveFeatureModal>(RemovePlanParameters(7, plan.Repositories));
        await page.ClickAsync("Remove Feature");
        return Assert.IsType<RemoveFeatureOptions>(Assert.Single(departure.Named(nameof(IFeatureRemovalDeparture.ConfirmAsync)))[1]);
    }

    private static Dictionary<string, object?> RemoveParameters(int featureContextId, RemoveFeatureRepositoryPlan? repository, bool visible = true) =>
        RemovePlanParameters(featureContextId, repository is null ? null : [repository], visible);

    private static Dictionary<string, object?> RemovePlanParameters(int featureContextId, IReadOnlyList<RemoveFeatureRepositoryPlan>? repositories, bool visible = true) => new()
    {
        [nameof(RemoveFeatureModal.IsVisible)] = visible,
        [nameof(RemoveFeatureModal.FeatureContextId)] = new WorkspaceFeatureContextId(featureContextId),
        [nameof(RemoveFeatureModal.InitialPlan)] = repositories is null ? null : new RemoveFeaturePlan { Success = true, Repositories = [.. repositories] },
    };

    /// <summary>The panel closes after a roll back, or shows another Feature by then: a message says that the folder was kept.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_roll_back_kept_stays_in_the_message_corner_whatever_the_panel_shows_by_now(bool isAnotherShown)
    {
        var rolledBack = new TaskCompletionSource<RollbackFeatureResult>();
        var features = Recorder<IWorkspaceFeatureOperations>.Create();
        features.Answers["GetFeatureStatusAsync"] = args => Task.FromResult<FeatureStatusSnapshot?>(new(((WorkspaceFeatureContextId)args[0]!).Value == 1 ? "login-page" : "another", null, false, []));
        features.Answers["RollbackFeatureAsync"] = _ => rolledBack.Task;
        await using var services = Services(features).BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<FeatureStatusPanel>(Panel(1));
        var click = page.ClickAsync("Roll back");

        if (isAnotherShown)
            await page.SetParametersAsync(Panel(2));
        rolledBack.SetResult(new(true, null,
        [
            new("api", FeatureRepositoryOperationOutcome.Succeeded, "Its local branch 'login-page' was kept.") { KeptBranch = "login-page" },
            new("web", FeatureRepositoryOperationOutcome.Skipped, "Worktree not registered."),
        ]) { KeptFolder = new(@"C:\features\login-page", "It was kept.") });
        await click;

        var card = Assert.Single(services.GetRequiredService<MessageCornerService>().Results);
        Assert.Equal((MessageSeverity.Warning, "Feature login-page rolled back.", "It was kept."), (card.Severity, card.Title, card.Text));
        Assert.Equal([new CornerLine("api", "Its local branch 'login-page' was kept.")], card.Lines);
        Assert.Empty(services.GetRequiredService<IToastService>().Toasts);

        static Dictionary<string, object?> Panel(int context) => new() { ["IsVisible"] = true, ["FeatureContextId"] = new WorkspaceFeatureContextId(context) };
    }

    private static Task RenderRemoveAsync(ComponentTestRenderer page, RemoveFeatureRepositoryPlan? repository) =>
        page.RenderAsync<RemoveFeatureModal>(RemoveParameters(7, repository));

    private static ServiceCollection Services(Recorder<IWorkspaceFeatureOperations>? features = null, Recorder<IFeatureRemovalDeparture>? departure = null)
    {
        var bridge = Recorder<IWorkerBridge>.Create();
        bridge.Answers["get_IsWorkerConnected"] = _ => true;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime, NoBrowser>();
        services.AddSingleton<NavigationManager, Navigation>();
        services.AddSingleton<WorkerConnectionTracker>();
        services.AddSingleton(bridge.Service);
        services.AddScoped<WorkerNoticeService>();
        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<MessageCornerService>();
        services.AddSingleton((features ?? Recorder<IWorkspaceFeatureOperations>.Create()).Service);
        services.AddSingleton((departure ?? Recorder<IFeatureRemovalDeparture>.Create()).Service);
        return services;
    }

    private sealed class WorktreeDialog : IAsyncDisposable
    {
        private const string Branch = "feature/old";
        private readonly ServiceProvider _services;

        private WorktreeDialog(
            ServiceProvider services, Recorder<IWorkspaceExternalWorktreeOperations> worktrees, Recorder<IWorkspaceBranchOperations> branches)
        {
            (_services, Worktrees, Branches) = (services, worktrees, branches);
            Page = new ComponentTestRenderer(services);
        }

        public ComponentTestRenderer Page { get; }
        public Recorder<IWorkspaceExternalWorktreeOperations> Worktrees { get; }
        public Recorder<IWorkspaceBranchOperations> Branches { get; }
        public NoBrowser Browser => (NoBrowser)_services.GetRequiredService<IJSRuntime>();

        /// <summary>A click on "Remove external worktree" of the branch that is checked out at <paramref name="path"/>.</summary>
        public Task AskAsync(string path) =>
            Page.ClickWhereAsync(a => (a.GetValueOrDefault("title") as string)?.Contains($"external worktree at {path} -", StringComparison.Ordinal) == true);

        /// <summary>A click on "Delete branch" of one branch, found by its place in the list.</summary>
        public async Task DeleteBranchClickAsync(string branch)
        {
            var index = -1;
            var wanted = Array.IndexOf(Deletable, branch);
            await Page.ClickWhereAsync(a => a.GetValueOrDefault("aria-label") as string == "Delete branch" && ++index == wanted);
        }

        private static readonly string[] Deletable = ["feature/a", "feature/b"];

        /// <summary>The branch dialog after a click on "Remove external worktree", with <paramref name="plan"/> as its review.</summary>
        public static Task<WorktreeDialog> OpenAsync(ExternalWorktreeCleanupPlan plan) => OpenWithReviewsAsync(_ => Task.FromResult(plan));

        /// <summary>As above, with the review of each worktree by its path. The review of the first one can still run.</summary>
        public static async Task<WorktreeDialog> OpenWithReviewsAsync(Func<string, Task<ExternalWorktreeCleanupPlan>> review)
        {
            var worktrees = Recorder<IWorkspaceExternalWorktreeOperations>.Create();
            worktrees.Answers[nameof(IWorkspaceExternalWorktreeOperations.AnalyzeExternalWorktreeCleanupAsync)] = args => review((string)args[2]!);
            worktrees.Answers[nameof(IWorkspaceExternalWorktreeOperations.RemoveExternalWorktreeAsync)] = _ => Task.FromResult(OperationResult.Fail("Its uncommitted changes changed."));
            var branches = Recorder<IWorkspaceBranchOperations>.Create();
            branches.Answers[nameof(IWorkspaceBranchOperations.GetBranchesAsync)] = _ =>
                Task.FromResult(BranchHttpOutcome.Ok(new BranchesResponse { LocalBranches = ["main", Branch, "feature/new", .. Deletable], CurrentBranch = "main", DefaultBranch = "main" }));
            var occupancy = Recorder<IWorkspaceBranchOccupancyService>.Create();
            occupancy.Answers[nameof(IWorkspaceBranchOccupancyService.GetBadgesForRepositoryAsync)] = _ =>
                Task.FromResult<IReadOnlyDictionary<string, BranchOccupancyBadge>>(new Dictionary<string, BranchOccupancyBadge>
                {
                    [Branch] = new() { Kind = BranchOccupancyKind.Worktree, WorktreePath = "C:/wt", RequiresExternalCleanup = true },
                    ["feature/new"] = new() { Kind = BranchOccupancyKind.Worktree, WorktreePath = "C:/wt2", RequiresExternalCleanup = true },
                });
            var runner = Recorder<IWorkspaceOperationRunner>.Create();
            runner.Answers[nameof(IWorkspaceOperationRunner.IsBusy)] = _ => false;

            var services = Services();
            services.AddSingleton(worktrees.Service);
            services.AddSingleton(branches.Service);
            services.AddSingleton(occupancy.Service);
            services.AddSingleton(runner.Service);
            services.AddSingleton(Recorder<IWorkspaceReferenceOperations>.Create().Service);
            var dialog = new WorktreeDialog(services.BuildServiceProvider(), worktrees, branches);
            await dialog.Page.RenderAsync<SwitchBranchModal>(Parameters(repositoryId: 2));
            var asked = dialog.AskAsync("C:/wt");
            if (review("C:/wt").IsCompleted)
                await asked;
            return dialog;
        }

        public static Dictionary<string, object?> Parameters(int repositoryId, bool visible = true) => new()
        {
            [nameof(SwitchBranchModal.IsVisible)] = visible,
            [nameof(SwitchBranchModal.WorkspaceId)] = 1,
            [nameof(SwitchBranchModal.RepositoryId)] = repositoryId,
            [nameof(SwitchBranchModal.WorkspaceRepositoryId)] = repositoryId + 1,
            [nameof(SwitchBranchModal.ViewingContextId)] = new WorkspaceFeatureContextId(4),
            [nameof(SwitchBranchModal.RepositoryName)] = "api",
            [nameof(SwitchBranchModal.CurrentBranch)] = "main",
        };

        public async ValueTask DisposeAsync()
        {
            await Page.DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("http://localhost/", "http://localhost/workspaces/1");
    }

    private sealed class NoBrowser : IJSRuntime
    {
        /// <summary>How often a question was brought into view.</summary>
        public int ScrollCount { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            ScrollCount += identifier == "scrollElementIntoView" ? 1 : 0;
            return ValueTask.FromResult<TValue>(default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult<TValue>(default!);
    }
}
