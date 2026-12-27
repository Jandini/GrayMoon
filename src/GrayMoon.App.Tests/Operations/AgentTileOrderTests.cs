using System.Text.RegularExpressions;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// The order of the tiles on the Agents page: what waits for a person, what runs, what is allowed, and the newest on top
/// in each group. A tile whose red confirm button shows is not moved by a tile that arrives.
/// </summary>
public sealed class AgentTileOrderTests
{
    private const string Waiting = "Waiting for you";
    private const string Running = "Running operations";
    private const string Allowed = "Allowed";

    private const string Approval = "Remove Feature";
    private const string Merge = "Merge Feature";
    private const string Work = "Commit and push in a Feature";
    private const string Hold = "AI work is stopped";

    /// <summary>The titles of the tiles, top to bottom, by the section they are in.</summary>
    private static IReadOnlyList<(string Section, string[] Titles)> Sections(string html) =>
        Regex.Matches(html, "<section aria-label=\"(?<name>[^\"]*)\"[^>]*>(?<body>.*?)</section>", RegexOptions.Singleline)
            .Select(m => (m.Groups["name"].Value, Titles(m.Groups["body"].Value)))
            .ToList();

    private static string[] Titles(string html) =>
        Regex.Matches(html, "<div class=\"ai-op-tile__title\"[^>]*>(?<title>[^<]*)</div>").Select(m => m.Groups["title"].Value).ToArray();

    /// <summary>Waits for the number of tiles, then compares the order, so a failure shows the order the page has.</summary>
    private static async Task ShowsAsync(ComponentTestRenderer page, params string[] titles) =>
        Assert.Equal(titles, Titles(await page.HtmlWhenAsync(h => Titles(h).Length == titles.Length)));

    private static async Task<ComponentTestRenderer> OpenAsync(AgentDecisionTestContext f, int workspaceId = 0)
    {
        var page = new ComponentTestRenderer(f.Tab);
        await page.RenderAsync<AiOperations>(workspaceId == 0 ? null : new Dictionary<string, object?> { ["WorkspaceId"] = workspaceId });
        return page;
    }

    private static void NextMinute(AgentDecisionTestContext f) => f.Clock.Advance(TimeSpan.FromMinutes(1));

    private static async Task<OperationSnapshot> StartAsync(
        AgentDecisionTestContext f, (int WorkspaceId, WorkspaceFeatureContextId Feature) place, string intent, Task until)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(f.Operations.TryAdmit(
            new OperationRequest(new OperationDescriptor(intent, OperationRisk.Local, Structural: false, "Working..."),
                OperationScope.Context(place.WorkspaceId, place.Feature), OperationActor.McpGrant(f.GrantId, AgentDecisionTestContext.Client)),
            async (_, _) =>
            {
                entered.SetResult();
                await until;
                return OperationOutcomeReport.Succeeded();
            },
            out var operation,
            out _));
        await entered.Task;
        return operation!.ToSnapshot();
    }

    /// <summary>An operation that was running when GrayMoon stopped.</summary>
    private static async Task AddReviewAsync(AgentDecisionTestContext f, (int WorkspaceId, WorkspaceFeatureContextId Feature) place)
    {
        await using var db = await f.Tab.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        db.OperationReceipts.Add(new Models.Operations.OperationReceipt
        {
            OperationId = "running-at-stop", Intent = "workspace.push", WorkspaceId = place.WorkspaceId, ContextId = place.Feature.Value,
            Origin = (int)OperationOrigin.Mcp, McpGrantId = f.GrantId, ActorLabel = "Example agent",
            ExecutionState = (int)ExecutionState.RecoveryRequired, Outcome = (int)OperationOutcomeStatus.Unknown,
            AcceptedAt = f.Clock.GetUtcNow().UtcDateTime, SettledAt = f.Clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tiles_form_three_groups_with_the_newest_on_top_whatever_their_type(bool workspacePage)
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (other, _) = await f.Tab.GetRequiredService<McpGrantStore>().CreateAsync(
            "codex", McpCapabilities.Default, maxCapabilities: McpCapabilities.Commit | McpCapabilities.RemotePush);

        // Allowed: a work authorization counts from its decision, a merge from its request although it was approved last.
        var allowedWork = (await f.Work.RequestAsync(other.GrantId, f.A.WorkspaceId, f.A.Feature, McpCapabilities.Commit, null, null)).Authorization;
        NextMinute(f);
        var allowedMerge = await f.RequestMergeAsync(f.A);
        NextMinute(f);
        Assert.True(await f.Work.ApproveAsync(allowedWork.AuthorizationId, TimeSpan.FromHours(2)));

        // Running, one of them cancelling, which also places a hold.
        var aborted = await StartAsync(f, f.A, "workspace.update-push", release.Task);
        NextMinute(f);
        using var wait = f.Tab.GetRequiredService<McpCiWaits>().Begin(
            new McpCaller(f.GrantId, AgentDecisionTestContext.Client, McpCapabilities.Read), f.A.WorkspaceId, f.A.Feature.Value,
            [OperationRepositoryProgress.Checks("web", null, "aaa", 0, 0, 1)]);
        NextMinute(f);
        await StartAsync(f, f.B, "changes.commit", release.Task);

        // Waiting.
        await f.RequestApprovalAsync(f.A);
        NextMinute(f);
        Assert.Equal(CancelResult.Requested, f.Operations.RequestCancel(aborted.Id, OperationActor.Human, null));
        NextMinute(f);
        await f.RequestWorkAsync(f.A);
        NextMinute(f);
        await AddReviewAsync(f, f.A);
        NextMinute(f);
        await f.RequestMergeAsync(f.A);
        NextMinute(f);
        await f.Approvals.RequestAsync(f.GrantId, "pull-request.merge", OperationScope.Context(f.B.WorkspaceId, f.B.Feature), "args", "evidence", "Merge it");
        Assert.True(await f.Merges.ApproveAsync(allowedMerge.AuthorizationId));

        await using var page = await OpenAsync(f, workspacePage ? f.A.WorkspaceId : 0);
        var sections = Sections(await page.HtmlAsync());

        string[] ofB = workspacePage ? [] : ["Merge pull request"];
        string[] runningInB = workspacePage ? [] : ["Commit"];
        Assert.Equal([Waiting, Running, Allowed], sections.Select(s => s.Section));
        Assert.Equal([.. ofB, Merge, "Push", Work, Hold, Approval], sections[0].Titles);
        Assert.Equal([.. runningInB, "Check CI", "Update and Push"], sections[1].Titles);
        Assert.Equal(["Commit in a Feature", Merge], sections[2].Titles);
        release.SetResult();
    }

    [Fact]
    public async Task Requests_of_the_same_moment_are_ordered_by_id()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var ids = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            var id = OperationId.New().Value;
            ids.Add(id);
            await using var db = await f.Tab.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var approval = await f.RequestApprovalAsync(f.A, summary: "Request " + id);
            await db.OperationApprovals.Where(a => a.ApprovalId == approval.ApprovalId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ApprovalId, id));
        }

        await using var page = await OpenAsync(f);

        Assert.Equal(ids.Order(StringComparer.Ordinal), Regex.Matches(await page.HtmlAsync(), "Request (?<id>[\\w-]+)").Select(m => m.Groups["id"].Value));
    }

    [Fact]
    public async Task A_group_without_tiles_is_left_out_and_the_panel_closes_with_the_last_tile()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await using var page = await OpenAsync(f);
        Assert.DoesNotContain("ai-ops-side--open", await page.HtmlAsync());

        var work = await f.RequestWorkAsync(f.A);
        await page.HtmlWhenAsync(h => h.Contains(Work, StringComparison.Ordinal));
        Assert.Equal([Waiting], Sections(await page.HtmlAsync()).Select(s => s.Section));

        Assert.True(await f.Work.ApproveAsync(work.AuthorizationId, TimeSpan.FromHours(1)));
        var html = await page.HtmlWhenAsync(h => h.Contains("allowed until", StringComparison.Ordinal));
        Assert.Equal([Allowed], Sections(html).Select(s => s.Section));
        Assert.Contains("ai-ops-side--open", html);

        await page.ClickAsync("Revoke");
        html = await page.HtmlWhenAsync(h => !h.Contains(Work, StringComparison.Ordinal));
        Assert.Empty(Sections(html));
        Assert.DoesNotContain("ai-ops-side--open", html);
    }

    [Theory]
    [InlineData(Approval, false)]
    [InlineData(Merge, false)]
    [InlineData(Work, false)]
    [InlineData(Work, true)]
    public async Task A_tile_in_its_confirm_step_stays_there_and_new_tiles_show_under_it_until_Cancel(string confirming, bool workspacePage)
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        Func<Task> Request(string title) => title switch
        {
            Approval => () => f.RequestApprovalAsync(f.A),
            Merge => () => f.RequestMergeAsync(f.A),
            _ => () => f.RequestWorkAsync(f.A),
        };
        var arriving = new[] { Approval, Merge, Work }.Where(t => t != confirming).ToArray();
        f.Holds.Place(OperationScope.Context(f.A.WorkspaceId, f.A.Feature), OperationHoldReason.UserAbort, null, "GrayMoon");
        NextMinute(f);
        await Request(confirming)();
        await using var page = await OpenAsync(f, workspacePage ? f.A.WorkspaceId : 0);
        await ShowsAsync(page, confirming, Hold);

        await page.ClickAsync("Approve...");
        NextMinute(f);
        await Request(arriving[0])();
        await ShowsAsync(page, confirming, arriving[0], Hold);
        NextMinute(f);
        await Request(arriving[1])();
        await ShowsAsync(page, confirming, arriving[1], arriving[0], Hold);
        Assert.Contains("Yes, approve", await page.HtmlAsync());

        await page.ClickAsync("Cancel");
        await ShowsAsync(page, arriving[1], arriving[0], confirming, Hold);
        Assert.DoesNotContain("Yes, approve", await page.HtmlAsync());
    }

    [Fact]
    public async Task Confirming_moves_the_tile_to_what_is_allowed_and_later_requests_are_on_top_again()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestWorkAsync(f.A);
        await using var page = await OpenAsync(f);
        await page.ClickAsync("Approve...");
        NextMinute(f);
        await f.RequestApprovalAsync(f.A);
        await ShowsAsync(page, Work, Approval);

        await page.ClickAsync("Yes, approve");
        await page.HtmlWhenAsync(h => h.Contains("allowed until", StringComparison.Ordinal));
        NextMinute(f);
        await f.RequestMergeAsync(f.A);

        var html = await page.HtmlWhenAsync(h => Titles(h).Length == 3);
        var sections = Sections(html);
        Assert.Equal([Waiting, Allowed], sections.Select(s => s.Section));
        Assert.Equal([Merge, Approval], sections[0].Titles);
        Assert.Equal([Work], sections[1].Titles);
    }

    [Fact]
    public async Task A_confirmation_that_fails_ends_the_confirm_step_and_the_order_returns()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        await using var page = await OpenAsync(f);
        await page.ClickAsync("Approve...");
        NextMinute(f);
        await f.RequestMergeAsync(f.A);
        await ShowsAsync(page, Approval, Merge);
        await using (var db = await f.Tab.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_decision BEFORE UPDATE ON OperationApprovals BEGIN SELECT RAISE(ABORT, 'no'); END");

        await page.ClickAsync("Yes, approve");

        await ShowsAsync(page, Merge, Approval);
        Assert.DoesNotContain("Yes, approve", await page.HtmlAsync());
    }

    [Fact]
    public async Task With_two_tiles_in_their_confirm_step_a_new_one_moves_neither()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var first = await f.RequestApprovalAsync(f.A);
        await using var page = await OpenAsync(f);
        await page.ClickAsync("Approve...");
        NextMinute(f);
        await f.RequestMergeAsync(f.A);
        await ShowsAsync(page, Approval, Merge);

        // The other tile shows its red button, so this is the one of the merge.
        await page.ClickAsync("Approve...");
        NextMinute(f);
        await f.RequestWorkAsync(f.B);
        await ShowsAsync(page, Approval, Merge, Work);

        // Decided elsewhere: the merge still waits for its confirmation and keeps its place above the new one.
        Assert.True(await f.Approvals.ApproveAsync(first.ApprovalId));
        await ShowsAsync(page, Merge, Work);

        await page.ClickAsync("Cancel");
        await ShowsAsync(page, Work, Merge);
    }

    /// <summary>The page stays the same component from one Workspace to another; its tiles do not.</summary>
    [Fact]
    public async Task Leaving_the_Workspace_ends_the_confirm_step_of_its_tile()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        await f.RequestApprovalAsync(f.A);
        Host host = null!;
        await using var page = new ComponentTestRenderer(f.Tab);
        await page.RenderAsync<Host>(new Dictionary<string, object?> { ["WorkspaceId"] = f.A.WorkspaceId, ["Created"] = (Action<Host>)(h => host = h) });
        await page.ClickAsync("Approve...");

        await host.ShowAsync(f.B.WorkspaceId);
        await ShowsAsync(page);
        await host.ShowAsync(f.A.WorkspaceId);
        await ShowsAsync(page, Approval);
        Assert.DoesNotContain("Yes, approve", await page.HtmlAsync());
        NextMinute(f);
        await f.RequestMergeAsync(f.A);

        await ShowsAsync(page, Merge, Approval);
    }

    /// <summary>Changes the page's Workspace as the router does: new parameters for the same component.</summary>
    private sealed class Host : ComponentBase
    {
        private int _shown;

        [Parameter] public int WorkspaceId { get; set; }
        [Parameter] public Action<Host> Created { get; set; } = null!;

        protected override void OnInitialized()
        {
            _shown = WorkspaceId;
            Created(this);
        }

        public Task ShowAsync(int workspaceId) => InvokeAsync(() =>
        {
            _shown = workspaceId;
            StateHasChanged();
        });

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<AiOperations>(0);
            builder.AddComponentParameter(1, nameof(AiOperations.WorkspaceId), _shown);
            builder.CloseComponent();
        }
    }
}
