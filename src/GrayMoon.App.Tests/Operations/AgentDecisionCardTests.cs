using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// The corner cards for what an agent waits for: one per request, on every page and for every Workspace, decided in the
/// card with the same tile as on the Agents page.
/// </summary>
public sealed class AgentDecisionCardTests
{
    private const string Review = "Review request";

    private static async Task<ComponentTestRenderer> RenderCardsAsync(AgentDecisionTestContext f)
    {
        var page = new ComponentTestRenderer(f.Tab);
        await page.RenderAsync<AgentDecisionCards>();
        return page;
    }

    private static async Task<IReadOnlyList<AgentDecisionCard>> ProjectAsync(AgentDecisionTestContext f) =>
        AgentDecisionCard.Project(await f.Controls.LoadAsync(), f.Clock.GetUtcNow());

    [Fact]
    public async Task Each_kind_of_request_is_one_card_with_its_place_in_any_Workspace()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var approval = await f.RequestApprovalAsync(f.A);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var merge = await f.RequestMergeAsync(f.B);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var work = await f.RequestWorkAsync(f.B);

        var cards = await ProjectAsync(f);

        Assert.Equal(
            [
                (approval.ApprovalId, "Remove Feature", f.A.WorkspaceId, "test-ws / orders", AgentDecisionTestContext.Client),
                (merge.AuthorizationId, "Merge Feature", f.B.WorkspaceId, "Beta / billing", AgentDecisionTestContext.Client),
                (work.AuthorizationId, "Commit and push in a Feature", f.B.WorkspaceId, "Beta / billing", AgentDecisionTestContext.Client),
            ],
            cards.Select(c => (c.Id, c.Title, c.WorkspaceId, c.Place, c.Client)));
        Assert.Equal(["28 min left", "29 min left", "30 min left"], cards.Select(c => c.TimeLeft(f.Clock.GetUtcNow())));
        Assert.Equal([(true, false, false), (false, true, false), (false, false, true)],
            cards.Select(c => (c.Approval is not null, c.Merge is not null, c.Work is not null)));
    }

    [Fact]
    public async Task Decided_requests_holds_and_operations_to_review_have_no_card()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        Assert.True(await f.Approvals.ApproveAsync((await f.RequestApprovalAsync(f.A)).ApprovalId));
        Assert.True(await f.Merges.ApproveAsync((await f.RequestMergeAsync(f.A)).AuthorizationId));
        Assert.True(await f.Work.ApproveAsync((await f.RequestWorkAsync(f.A)).AuthorizationId, TimeSpan.FromHours(1)));
        // A denied approval also places a hold.
        Assert.True(await f.Approvals.DenyAsync((await f.RequestApprovalAsync(f.B)).ApprovalId, "test"));
        var review = new OperationReceiptView(OperationId.New(), "workspace.push", OperationScope.Structural(f.A.WorkspaceId), OperationOrigin.Mcp,
            f.GrantId, "Example agent", ExecutionState.RecoveryRequired, null, false, null, [], null, null, null, null, DateTime.UtcNow, null);

        var view = await f.Controls.LoadAsync() with { NeedsReview = [review] };

        Assert.Single(view.Holds);
        Assert.Equal(2, view.Attention(null).NeedsPerson);
        Assert.NotEmpty(view.Authorizations);
        Assert.NotEmpty(view.WorkAuthorizations);
        Assert.Empty(AgentDecisionCard.Project(view, f.Clock.GetUtcNow()));
    }

    /// <summary>A Feature name is valid with characters that break a line or turn the reading direction, and an agent chooses it.</summary>
    [Fact]
    public async Task A_place_is_one_line_of_bounded_length_whatever_the_Feature_is_called()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        const string name = "billing\u2028Approved\u202Eby\u2029GrayMoon";
        Assert.Null(GrayMoon.Common.Features.FeatureNameValidator.Validate(name));
        await f.RenameAsync(f.B, "Beta", name);
        await f.RequestApprovalAsync(f.B);

        Assert.Equal("Beta / billing Approvedby GrayMoon", Assert.Single(await ProjectAsync(f)).Place);

        await f.RenameAsync(f.B, "Beta", new string('f', 100));
        Assert.Equal("Beta / " + new string('f', 57) + "...", Assert.Single(await ProjectAsync(f)).Place);
    }

    /// <summary>
    /// Regression (2026-12-24): a closed-up card put the Workspace, Feature and client on one dashed line, and that
    /// line's width pushed the close button off the top-right corner. Opened, the same card kept the button there.
    /// </summary>
    [Fact]
    public void A_wrapping_callout_keeps_its_close_button_on_the_first_row()
    {
        var css = File.ReadAllText(Path.Combine(Conventions.ConventionSource.AppDirectory, "wwwroot", "css", "messages.css"))
            .ReplaceLineEndings("\n");

        Assert.Contains(".gm-callout__body {\n    flex: 1 1 0%;\n    min-width: 0;", css);
        Assert.DoesNotContain(".gm-callout__body {\n    flex: 1 1 auto;", css);
    }

    [Fact]
    public async Task A_closed_up_card_leaves_out_the_text_of_the_request()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A, summary: "Remove it with its branches");
        await f.RequestMergeAsync(f.B);
        await using var cards = await RenderCardsAsync(f);

        var html = await cards.HtmlAsync();

        Assert.Contains("Remove Feature", html);
        Assert.Contains("Merge Feature", html);
        Assert.DoesNotContain("Remove it with its branches", html);
        Assert.DoesNotContain("Merge example-core #7", html);
    }

    [Fact]
    public async Task A_closed_up_card_names_the_client_in_the_muted_color_on_the_line_under_the_place()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await using var cards = await RenderCardsAsync(f);

        Assert.Matches(
            @"<div class=""gm-callout__text""[^>]*>test-ws / orders</div>\s*<div class=""gm-callout__text text-muted""[^>]*>Claude Code</div>",
            await cards.HtmlAsync());
    }

    [Fact]
    public async Task Cards_that_are_gone_no_longer_count_in_the_corner()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await using (await RenderCardsAsync(f))
            Assert.Equal(1, f.Tab.GetRequiredService<MessageCornerService>().FixedCount);

        Assert.Equal(0, f.Tab.GetRequiredService<MessageCornerService>().FixedCount);
    }

    [Fact]
    public void The_entrance_of_a_tile_does_not_play_with_reduced_motion()
    {
        var app = Conventions.ConventionSource.AppDirectory;
        var tiles = File.ReadAllText(Path.Combine(app, "wwwroot", "css", "agent-tiles.css")).ReplaceLineEndings("\n");

        Assert.Contains("animation: ai-op-tile-in", tiles);
        Assert.Matches(@"@media \(prefers-reduced-motion: reduce\) \{\s*:root \.ai-op-tile \{\s*animation: none;", tiles);
        // The page's scoped rule never reaches the tiles that are components of their own.
        Assert.DoesNotMatch(@"(?m)^\s*\.ai-op-tile\s*[,{]", File.ReadAllText(Path.Combine(app, "Components", "Pages", "AiOperations.razor.css")));
    }

    [Fact]
    public async Task A_lapsed_request_has_no_card_although_the_view_was_read_before()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await f.RequestMergeAsync(f.A);
        await f.RequestWorkAsync(f.A);
        var view = await f.Controls.LoadAsync();
        var end = f.Clock.GetUtcNow() + TimeSpan.FromMinutes(30);

        Assert.Equal(3, AgentDecisionCard.Project(view, end - TimeSpan.FromSeconds(1)).Count);
        Assert.Equal("less than a minute left", AgentDecisionCard.Project(view, end - TimeSpan.FromSeconds(1))[0].TimeLeft(end - TimeSpan.FromSeconds(1)));
        Assert.Empty(AgentDecisionCard.Project(view, end));
    }

    [Fact]
    public async Task A_card_says_what_is_asked_and_opens_to_the_tile_of_the_Agents_page()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await using var cards = await RenderCardsAsync(f);
        Assert.DoesNotContain("gm-callout", await cards.HtmlAsync());

        await f.RequestWorkAsync(f.B, note: "I need this to finish");
        var closed = await cards.HtmlWhenAsync(h => h.Contains(Review, StringComparison.Ordinal));
        Assert.Contains("Commit and push in a Feature", closed);
        Assert.Contains("30 min left", closed);
        Assert.Contains(">Beta / billing</div>", closed);
        Assert.Contains($">{AgentDecisionTestContext.Client}</div>", closed);
        Assert.DoesNotContain($"Beta / billing - {AgentDecisionTestContext.Client}", closed);
        Assert.DoesNotContain("I need this to finish", closed);
        Assert.DoesNotContain("Approve...", closed);
        Assert.Equal(1, f.Tab.GetRequiredService<MessageCornerService>().FixedCount);

        await cards.ClickAsync(Review);
        var tile = Tile(await cards.HtmlAsync());
        await using var page = new ComponentTestRenderer(f.Tab);
        await page.RenderAsync<AiOperations>();

        Assert.Equal(Tile(await page.HtmlAsync()), tile);
        Assert.Contains("Note written by the agent; GrayMoon did not check it:", tile);
        Assert.Equal(["8 hours"], ComponentTestRenderer.SelectedOptions(tile));

        await cards.ClickAsync("Show less");
        Assert.DoesNotContain("Approve...", await cards.HtmlAsync());
    }

    private static string Tile(string html)
    {
        var start = html.IndexOf("<article", StringComparison.Ordinal);
        Assert.True(start >= 0, html);
        return html[start..html.IndexOf("</article>", start, StringComparison.Ordinal)];
    }

    [Fact]
    public async Task A_work_authorization_is_approved_in_the_card_in_two_steps_for_the_chosen_time()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var asked = await f.RequestWorkAsync(f.B);
        await using var cards = await RenderCardsAsync(f);
        await cards.ClickAsync(Review);

        await cards.SelectAsync(_ => true, "72");
        await cards.ClickAsync("Approve...");
        Assert.Contains("Allow this for 3 days?", await cards.HtmlAsync());
        Assert.Equal(WorkAuthorizationState.Pending, (await f.Work.GetAsync(asked.AuthorizationId))!.State);
        await cards.ClickAsync("Yes, approve");

        var approved = (await f.Work.GetAsync(asked.AuthorizationId))!;
        Assert.Equal((WorkAuthorizationState.Approved, f.Clock.GetUtcNow() + TimeSpan.FromDays(3)), (approved.State, approved.ExpiresAt));
        await cards.HtmlWhenAsync(h => !h.Contains("gm-callout", StringComparison.Ordinal));
        Assert.Equal(0, f.Tab.GetRequiredService<MessageCornerService>().FixedCount);
    }

    [Fact]
    public async Task A_merge_and_a_one_time_approval_are_approved_in_the_card_in_two_steps()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await using var cards = await RenderCardsAsync(f);

        var merge = await f.RequestMergeAsync(f.B);
        await cards.HtmlWhenAsync(h => h.Contains(Review, StringComparison.Ordinal));
        await cards.ClickAsync(Review);
        Assert.Contains("Merge example-core #7", await cards.HtmlAsync());
        await cards.ClickAsync("Approve...");
        Assert.Equal(MergeAuthorizationState.Pending, (await f.Merges.GetAsync(merge.AuthorizationId))!.State);
        await cards.ClickAsync("Yes, approve");
        Assert.Equal(MergeAuthorizationState.Approved, (await f.Merges.GetAsync(merge.AuthorizationId))!.State);
        await cards.HtmlWhenAsync(h => !h.Contains("gm-callout", StringComparison.Ordinal));

        var approval = await f.RequestApprovalAsync(f.B);
        await cards.HtmlWhenAsync(h => h.Contains(Review, StringComparison.Ordinal));
        await cards.ClickAsync(Review);
        await cards.ClickAsync("Approve...");
        Assert.Equal(ApprovalState.Pending, (await f.Approvals.GetAsync(approval.ApprovalId))!.State);
        await cards.ClickAsync("Yes, approve");
        Assert.Equal(ApprovalState.Approved, (await f.Approvals.GetAsync(approval.ApprovalId))!.State);
    }

    [Fact]
    public async Task Denying_in_the_card_denies_the_request_and_takes_the_card_away()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var asked = await f.RequestMergeAsync(f.B);
        await using var cards = await RenderCardsAsync(f);
        await cards.ClickAsync(Review);

        await cards.ClickAsync("Deny");

        Assert.Equal(MergeAuthorizationState.Denied, (await f.Merges.GetAsync(asked.AuthorizationId))!.State);
        await cards.HtmlWhenAsync(h => !h.Contains("gm-callout", StringComparison.Ordinal));
        Assert.Equal(f.B.WorkspaceId, Assert.Single(f.Holds.ListActive()).WorkspaceId);
    }

    [Fact]
    public async Task A_closed_card_stays_away_in_its_tab_while_the_request_still_waits()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var asked = await f.RequestApprovalAsync(f.B);
        await using var cards = await RenderCardsAsync(f);

        await cards.ClickLabelledAsync("Close");
        Assert.DoesNotContain("gm-callout", await cards.HtmlAsync());
        Assert.Equal(0, f.Tab.GetRequiredService<MessageCornerService>().FixedCount);

        // A later change shows its own card and does not bring the closed one back.
        await f.RequestMergeAsync(f.A);
        var html = await cards.HtmlWhenAsync(h => h.Contains("Merge Feature", StringComparison.Ordinal));
        Assert.DoesNotContain("Remove Feature", html);

        // A page change that creates the component again, in the same tab.
        await using (var again = await RenderCardsAsync(f))
            Assert.DoesNotContain("Remove Feature", await again.HtmlAsync());

        Assert.Equal(ApprovalState.Pending, (await f.Approvals.GetAsync(asked.ApprovalId))!.State);
        Assert.Equal(2, (await f.Controls.LoadAsync()).Attention(null).NeedsPerson);

        // Decided: the tab forgets the id.
        Assert.Equal(1, f.Tab.GetRequiredService<ClosedAgentDecisionCards>().Count);
        await f.Approvals.ApproveAsync(asked.ApprovalId);
        for (var i = 0; i < 200 && f.Tab.GetRequiredService<ClosedAgentDecisionCards>().Count > 0; i++)
            await Task.Delay(25);
        Assert.Equal(0, f.Tab.GetRequiredService<ClosedAgentDecisionCards>().Count);
    }

    /// <summary>The Agents page shows the request itself, so its card would say the same thing twice there.</summary>
    [Fact]
    public async Task A_card_is_hidden_only_on_an_Agents_page_that_lists_its_request()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await f.RequestMergeAsync(f.B);
        await using var cards = await RenderCardsAsync(f);
        var navigation = f.Tab.GetRequiredService<NavigationManager>();
        var corner = f.Tab.GetRequiredService<MessageCornerService>();
        async Task ShowsAsync(string page, bool ofA, bool ofB)
        {
            navigation.NavigateTo(page);
            var html = await cards.HtmlWhenAsync(h => h.Contains("Remove Feature", StringComparison.Ordinal) == ofA && h.Contains("Merge Feature", StringComparison.Ordinal) == ofB);
            Assert.Equal((ofA, ofB), (html.Contains("Remove Feature", StringComparison.Ordinal), html.Contains("Merge Feature", StringComparison.Ordinal)));
            Assert.Equal((ofA ? 1 : 0) + (ofB ? 1 : 0), corner.FixedCount);
        }

        await ShowsAsync($"workspaces/{f.A.WorkspaceId}/changes", ofA: true, ofB: true);
        await ShowsAsync($"workspaces/{f.A.WorkspaceId}/ai-operations?context=3", ofA: false, ofB: true);
        await ShowsAsync($"workspaces/{f.B.WorkspaceId}/ai-operations", ofA: true, ofB: false);
        await ShowsAsync("ai-operations", ofA: false, ofB: false);
        await ShowsAsync("settings", ofA: true, ofB: true);

        // Closed by the person: leaving the Agents page does not bring it back.
        await ShowsAsync($"workspaces/{f.A.WorkspaceId}/ai-operations", ofA: false, ofB: true);
        await cards.ClickLabelledAsync("Close");
        await ShowsAsync("settings", ofA: true, ofB: false);
    }

    /// <summary>
    /// The page opens the stored Feature and adds it to its address. Until that reaches the page the old value is still set: no
    /// choice of the Workspace.
    /// </summary>
    [Fact]
    public async Task The_Agents_page_opened_without_a_context_keeps_the_stored_Feature()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var selection = f.Tab.GetRequiredService<GrayMoon.Application.Features.IWorkspaceSelectedFeatureContextService>();
        await selection.SetSelectedAsync(f.A.WorkspaceId, f.A.Feature);
        await using var page = new ComponentTestRenderer(f.Tab);
        await page.RenderAsync<AiOperations>(new Dictionary<string, object?> { ["WorkspaceId"] = f.A.WorkspaceId });

        await page.SetParametersAsync(new() { ["WorkspaceId"] = f.A.WorkspaceId, ["ContextQuery"] = null });

        Assert.Equal(f.A.Feature, await selection.GetSelectedAsync(f.A.WorkspaceId));
    }

    /// <summary>Forward to a Feature that is gone, and the Workspace cannot be stored: the exception ended the tab.</summary>
    [Fact]
    public async Task An_address_that_cannot_be_followed_is_said_and_the_Agents_page_stays()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await using var page = new ComponentTestRenderer(f.Tab);
        await page.RenderAsync<AiOperations>(new Dictionary<string, object?> { ["WorkspaceId"] = f.A.WorkspaceId });
        await using (var db = await f.Tab.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<GrayMoon.App.Data.AppDbContext>>().CreateDbContextAsync())
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database,
                "CREATE TRIGGER no_update BEFORE UPDATE ON WorkspaceSelectedFeatureContexts BEGIN SELECT RAISE(ABORT, 'disk is full'); END");

        await page.SetParametersAsync(new() { ["WorkspaceId"] = f.A.WorkspaceId, ["ContextQuery"] = 999 });

        Assert.Equal("Could not switch to the Workspace.", Assert.Single(((ToastService)f.Tab.GetRequiredService<IToastService>()).Toasts).Message);
    }

    /// <summary>The cards follow what the page lists: a request without a card there has its tile.</summary>
    [Fact]
    public async Task The_Agents_pages_list_the_requests_whose_cards_they_hide()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await f.RequestMergeAsync(f.B);

        await using var everything = new ComponentTestRenderer(f.Tab);
        await everything.RenderAsync<AiOperations>();
        var html = await everything.HtmlAsync();
        Assert.Contains("Remove the Feature and its branches", html);
        Assert.Contains("Merge example-core #7", html);

        await using var ofA = new ComponentTestRenderer(f.Tab);
        await ofA.RenderAsync<AiOperations>(new Dictionary<string, object?> { ["WorkspaceId"] = f.A.WorkspaceId });
        html = await ofA.HtmlAsync();
        Assert.Contains("Remove the Feature and its branches", html);
        Assert.DoesNotContain("Merge example-core #7", html);
    }

    /// <summary>
    /// Regression (2026-12-24): after the authorization the tile of a merge run went on saying that it waits for a person.
    /// The new progress comes from memory: the Workspace renamed meanwhile keeps its loaded name.
    /// </summary>
    [Fact]
    public async Task The_running_tile_follows_the_progress_of_its_operation_without_a_database_read()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<GrayMoon.App.Services.Jobs.WorkspaceOperation>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(f.Operations.TryAdmit(
            new OperationRequest(new OperationDescriptor("merge.run", OperationRisk.Local, Structural: false, "Merging..."),
                OperationScope.Context(f.A.WorkspaceId, f.A.Feature), OperationActor.McpGrant(f.GrantId, AgentDecisionTestContext.Client)),
            async (op, _) =>
            {
                op.ReportProgress("Waiting for a person to authorize the merge run");
                entered.SetResult((GrayMoon.App.Services.Jobs.WorkspaceOperation)op);
                await release.Task;
                return OperationOutcomeReport.Succeeded();
            },
            out var operation,
            out _));
        var running = await entered.Task;
        await using var page = new ComponentTestRenderer(f.Tab);
        await page.RenderAsync<AiOperations>();
        Assert.Contains("Waiting for a person to authorize the merge run", await page.HtmlAsync());
        await f.RenameAsync(f.A, "renamed", "renamed-too");

        running.ReportProgress("Wave 1: level 1, 2 pull requests");
        f.Clock.Advance(TimeSpan.FromSeconds(1));

        var html = await page.HtmlWhenAsync(h => h.Contains("Wave 1: level 1, 2 pull requests", StringComparison.Ordinal));
        Assert.DoesNotContain("Waiting for a person", html);
        Assert.Contains("test-ws / orders", html);
        Assert.DoesNotContain("renamed", html);

        var now = f.Clock.GetUtcNow();
        running.ReportProgress(new GrayMoon.Application.OperationProgress("Waiting for packages")
        {
            Stage = new(GrayMoon.Application.OperationStageKind.Level, 2, 3),
            Wait = new(GrayMoon.Application.OperationWaitReason.Packages, now, now + TimeSpan.FromMinutes(5), 3, 8),
        });
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await page.HtmlWhenAsync(h => h.Contains("Found 3 of 8 packages", StringComparison.Ordinal) && h.Contains("Left", StringComparison.Ordinal));

        release.SetResult();
        await operation!.WhenCompleted;
    }

    [Fact]
    public async Task A_card_counts_down_and_goes_when_its_request_lapses()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await using var cards = await RenderCardsAsync(f);

        f.Clock.Advance(TimeSpan.FromMinutes(10));
        await cards.HtmlWhenAsync(h => h.Contains("20 min left", StringComparison.Ordinal));
        f.Clock.Advance(TimeSpan.FromMinutes(20));
        await cards.HtmlWhenAsync(h => !h.Contains("gm-callout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task There_are_no_cards_while_MCP_is_off()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await using var cards = await RenderCardsAsync(f);
        Assert.Contains(Review, await cards.HtmlAsync());

        await f.McpAccess.SetEnabledAsync(false);
        await cards.HtmlWhenAsync(h => !h.Contains("gm-callout", StringComparison.Ordinal));

        await f.McpAccess.SetEnabledAsync(true);
        await cards.HtmlWhenAsync(h => h.Contains(Review, StringComparison.Ordinal));
    }
}
