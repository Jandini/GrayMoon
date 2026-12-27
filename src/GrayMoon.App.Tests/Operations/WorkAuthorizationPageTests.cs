using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using GrayMoon.App.Tests.Mcp;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// The work authorizations on the Agents page: a person reads what GrayMoon knows about a request before the agent's own
/// words, approves it for a time, and sees and revokes what is approved. One that ran out is never shown as active.
/// </summary>
public sealed class WorkAuthorizationPageTests
{
    private const McpCapabilities Push = McpCapabilities.Commit | McpCapabilities.RemotePush;

    private sealed class Fixture : IAsyncDisposable
    {
        public required SyncStateTestContext Context { get; init; }
        public required AsyncServiceScope Scope { get; init; }
        public required ComponentTestRenderer Page { get; init; }
        public required ManualClock Clock { get; init; }
        public required int FeatureId { get; init; }
        public required int GrantId { get; init; }

        public WorkAuthorizationStore Store => Context.Resolve<WorkAuthorizationStore>();
        public AiOperationsControls Controls => Scope.ServiceProvider.GetRequiredService<AiOperationsControls>();

        public async Task<WorkAuthorization> RequestAsync(McpCapabilities capabilities = Push, string? note = null, int? hours = null) =>
            (await Store.RequestAsync(GrantId, Context.WorkspaceId, new WorkspaceFeatureContextId(FeatureId), capabilities, note, hours)).Authorization;

        public async Task<WorkAuthorization> StoredAsync(WorkAuthorization authorization) => (await Store.GetAsync(authorization.AuthorizationId))!;

        public async ValueTask DisposeAsync()
        {
            await Page.DisposeAsync();
            await Scope.DisposeAsync();
            await Context.DisposeAsync();
        }
    }

    /// <summary>
    /// A Workspace with a Feature on another branch than its main checkouts: two repositories GrayMoon may commit to, one
    /// read only and one on a tag there, and one that was added to the Workspace after the Feature.
    /// </summary>
    private static async Task<Fixture> StartAsync()
    {
        var clock = new ManualClock();
        var context = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IComponentActivator>(new StubbingComponentActivator(typeof(WorkspaceContextBar)));
            services.AddSingleton<NavigationManager, FixedNavigation>();
            services.AddScoped<WorkspaceContextNavigationService>();
            services.AddScoped<IToastService, ToastService>();
            services.AddSingleton<OperationApprovalStore>();
            services.AddSingleton<OperationHoldStore>();
            services.AddSingleton<MergeAuthorizationStore>();
            services.AddSingleton<WorkAuthorizationStore>();
            services.AddSingleton<OperationJournal>();
            services.AddSingleton<McpGrantStore>();
            services.AddSingleton<McpCiWaits>();
            services.AddScoped<AiOperationsControls>();
        });

        int featureId;
        await using (var db = await context.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var first = await db.Repositories.SingleAsync();
            var feature = new WorkspaceFeature { WorkspaceId = context.WorkspaceId, Name = "orders", LifecycleState = WorkspaceFeatureLifecycleState.Ready };
            var featureContext = new WorkspaceFeatureContext { WorkspaceId = context.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeature = feature };
            db.WorkspaceFeatureContexts.Add(featureContext);
            await db.SaveChangesAsync();
            featureId = featureContext.WorkspaceFeatureContextId;

            void AddToFeature(int linkId, string? branch, bool snapshot = false, string? tag = null)
            {
                db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
                {
                    WorkspaceFeatureContextId = featureId, WorkspaceRepositoryId = linkId, WorktreePath = $@"C:\f\{linkId}", BaseCommitSha = "aaaa",
                    IsReferenceSnapshot = snapshot, PinnedTag = tag, State = WorkspaceFeatureRepositoryState.Ready,
                });
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = featureId, WorkspaceRepositoryId = linkId, BranchName = branch, CheckedOutTag = tag,
                });
            }

            async Task<int> AddLinkAsync(string name)
            {
                var repository = new Repository
                {
                    ConnectorId = first.ConnectorId, RepositoryName = name, OrgName = "acme", Visibility = "Public", CloneUrl = $"https://github.com/acme/{name}.git",
                };
                db.Repositories.Add(repository);
                await db.SaveChangesAsync();
                var link = new WorkspaceRepositoryLink { WorkspaceId = context.WorkspaceId, RepositoryId = repository.RepositoryId, BranchName = "main" };
                db.WorkspaceRepositories.Add(link);
                await db.SaveChangesAsync();
                return link.WorkspaceRepositoryId;
            }

            AddToFeature(context.WorkspaceRepositoryId, "orders");
            AddToFeature(await AddLinkAsync("graymoon-web"), "orders");
            AddToFeature(await AddLinkAsync("vendor-docs"), null, snapshot: true);
            AddToFeature(await AddLinkAsync("pinned-lib"), null, tag: "v1.2.0");
            await AddLinkAsync("added-later");
            await db.SaveChangesAsync();
        }

        var (grant, _) = await context.Resolve<McpGrantStore>().CreateAsync("claude", McpCapabilities.Default, maxCapabilities: Push);
        var scope = context.CreateScope();
        return new Fixture
        {
            Context = context,
            Scope = scope,
            Page = new ComponentTestRenderer(scope.ServiceProvider),
            Clock = clock,
            FeatureId = featureId,
            GrantId = grant.GrantId,
        };
    }

    [Fact]
    public async Task A_request_shows_GrayMoons_facts_first_and_then_the_note_labelled_as_the_agents()
    {
        await using var f = await StartAsync();
        await f.RequestAsync(note: "Workspace: something else entirely");

        await f.Page.RenderAsync<AiOperations>();
        var html = await f.Page.HtmlAsync();

        Assert.Contains("Waiting for your decision", html);
        Assert.Contains("Commit and push in a Feature", html);
        Assert.Contains("Claude Code</span>", html);
        var facts = html.IndexOf(
            "Operations: commit, push and open pull requests\nWorkspace: test-ws\nFeature: orders\nBranch: orders\nRepositories (2): graymoon-api, graymoon-web<",
            StringComparison.Ordinal);
        var label = html.IndexOf("Note written by the agent; GrayMoon did not check it:", StringComparison.Ordinal);
        var note = html.IndexOf("Workspace: something else entirely", StringComparison.Ordinal);
        Assert.True(facts >= 0, html);
        Assert.True(facts < label && label < note, $"facts {facts}, label {label}, note {note}");
        Assert.DoesNotContain("vendor-docs", html);
        Assert.DoesNotContain("pinned-lib", html);
        Assert.DoesNotContain("added-later", html);
        Assert.Equal(["8 hours"], ComponentTestRenderer.SelectedOptions(html));
    }

    [Fact]
    public async Task A_request_without_a_note_shows_no_note_and_a_shorter_time_the_agent_asked_for_is_preselected()
    {
        await using var f = await StartAsync();
        await f.RequestAsync(McpCapabilities.Commit, hours: 3);

        await f.Page.RenderAsync<AiOperations>();
        var html = await f.Page.HtmlAsync();

        Assert.Contains("Operations: commit, including dependency updates\n", html);
        Assert.DoesNotContain("Note written by the agent", html);
        Assert.Equal(["3 hours"], ComponentTestRenderer.SelectedOptions(html));
        Assert.Equal(["1 hour", "2 hours", "3 hours", "4 hours", "8 hours", "1 day", "3 days", "7 days"],
            WorkAuthorizationTile.LifetimeChoices(TimeSpan.FromHours(3)).Select(WorkAuthorizationTile.LifetimeText));
    }

    [Fact]
    public async Task Approving_lasts_the_chosen_time_and_the_approved_one_is_listed_until_it_is_revoked()
    {
        await using var f = await StartAsync();
        var asked = await f.RequestAsync();
        await f.Page.RenderAsync<AiOperations>();

        await f.Page.SelectAsync(_ => true, "72");
        await f.Page.ClickAsync("Approve...");
        Assert.Contains("Allow this for 3 days?", await f.Page.HtmlAsync());
        Assert.Equal(WorkAuthorizationState.Pending, (await f.StoredAsync(asked)).State);
        await f.Page.ClickAsync("Yes, approve");

        var approved = await f.StoredAsync(asked);
        Assert.Equal((WorkAuthorizationState.Approved, f.Clock.GetUtcNow() + TimeSpan.FromDays(3)), (approved.State, approved.ExpiresAt));
        var html = await f.Page.HtmlWhenAsync(h => h.Contains("allowed until", StringComparison.Ordinal));
        Assert.Contains("not used yet", html);
        Assert.Contains("Claude Code</span>", html);
        Assert.Contains("orders", html);
        Assert.DoesNotContain("Waiting for your decision", html);

        Assert.True(await f.Store.TryUseAsync(asked.AuthorizationId));
        await f.Page.HtmlWhenAsync(h => h.Contains("last used", StringComparison.Ordinal));

        await f.Page.ClickAsync("Revoke");
        Assert.Equal(WorkAuthorizationState.Revoked, (await f.StoredAsync(asked)).State);
        await f.Page.HtmlWhenAsync(h => !h.Contains("allowed until", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Denying_refuses_the_request_and_holds_nothing()
    {
        await using var f = await StartAsync();
        var asked = await f.RequestAsync();
        await f.Page.RenderAsync<AiOperations>();

        await f.Page.ClickAsync("Deny");

        Assert.Equal(WorkAuthorizationState.Denied, (await f.StoredAsync(asked)).State);
        var html = await f.Page.HtmlWhenAsync(h => !h.Contains("Waiting for your decision", StringComparison.Ordinal));
        Assert.DoesNotContain("AI work is stopped", html);
        Assert.Empty(f.Context.Resolve<OperationHoldStore>().ListActive());
    }

    [Fact]
    public async Task An_approved_one_leaves_the_page_when_its_time_ends_although_nothing_else_changes()
    {
        await using var f = await StartAsync();
        var asked = await f.RequestAsync();
        Assert.True(await f.Store.ApproveAsync(asked.AuthorizationId, TimeSpan.FromHours(1)));
        await f.Page.RenderAsync<AiOperations>();
        Assert.Contains("allowed until", await f.Page.HtmlAsync());

        f.Clock.Advance(TimeSpan.FromHours(1));

        await f.Page.HtmlWhenAsync(h => !h.Contains("allowed until", StringComparison.Ordinal));
    }

    /// <summary>Settings lowers the choice through the grant store; the open page re-reads and shows nothing above it.</summary>
    [Fact]
    public async Task Lowering_the_choice_in_Settings_revokes_the_approved_one_and_the_page_no_longer_lists_it()
    {
        await using var f = await StartAsync();
        var asked = await f.RequestAsync();
        Assert.True(await f.Store.ApproveAsync(asked.AuthorizationId, TimeSpan.FromHours(1)));
        await f.Page.RenderAsync<AiOperations>();
        Assert.Contains("allowed until", await f.Page.HtmlAsync());

        Assert.True(await f.Context.Resolve<McpGrantStore>().SetCeilingAsync(f.GrantId, McpCapabilities.Commit));

        Assert.Equal(WorkAuthorizationState.Revoked, (await f.StoredAsync(asked)).State);
        await f.Page.HtmlWhenAsync(h => !h.Contains("allowed until", StringComparison.Ordinal));
        Assert.Empty(await f.Store.ListApprovedAsync());
    }

    [Fact]
    public async Task A_pending_request_needs_a_person_and_an_approved_one_does_not()
    {
        await using var f = await StartAsync();
        var asked = await f.RequestAsync();

        var attention = (await f.Controls.LoadAsync()).Attention(f.Context.WorkspaceId);
        Assert.Equal((1, 0), (attention.NeedsPerson, attention.Running));
        Assert.Equal(0, (await f.Controls.LoadAsync()).Attention(f.Context.WorkspaceId + 1).NeedsPerson);

        Assert.True(await f.Store.ApproveAsync(asked.AuthorizationId, TimeSpan.FromHours(1)));
        Assert.Equal(0, (await f.Controls.LoadAsync()).Attention(f.Context.WorkspaceId).NeedsPerson);
    }

    [Fact]
    public async Task Closing_the_tab_removes_the_subscription_and_the_expiry_timer()
    {
        await using var f = await StartAsync();
        await f.RequestAsync();
        var controls = ActivatorUtilities.CreateInstance<AiOperationsControls>(f.Scope.ServiceProvider);
        var changes = 0;
        controls.Changed += () => changes++;
        await controls.LoadAsync();

        controls.Dispose();
        f.Clock.Advance(WorkAuthorizationStore.RequestLifetime);
        await f.RequestAsync();

        Assert.Equal(0, changes);
    }

    /// <summary>A merge request that only removes a leftover Feature: the card speaks of the removal, never of a merge or waves.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_that_only_removes_a_Feature_reads_as_a_removal_and_a_merge_still_as_a_merge(bool removalOnly)
    {
        await using var f = await StartAsync();
        var merges = f.Context.Resolve<MergeAuthorizationStore>();
        var asked = await merges.RequestAsync(f.GrantId, f.Context.WorkspaceId, new WorkspaceFeatureContextId(f.FeatureId), [], null,
            new Dictionary<int, MergeMethod>(), 10, false, [removalOnly ? "0|the run|only removes the Feature|yes" : "0|the run|removes the Feature|yes"], "The summary.");
        await f.Page.RenderAsync<AiOperations>();
        var pending = await f.Page.HtmlAsync();
        await f.Page.ClickAsync("Approve...");
        var confirming = await f.Page.HtmlAsync();
        await f.Page.ClickAsync("Yes, approve");
        var approved = await f.Page.HtmlWhenAsync(h => h.Contains("allowed until", StringComparison.Ordinal));

        Assert.Equal(MergeAuthorizationState.Approved, (await merges.GetAsync(asked.AuthorizationId))!.State);
        Assert.Equal(removalOnly, pending.Contains("Remove Feature", StringComparison.Ordinal));
        Assert.Equal(!removalOnly, pending.Contains("Merge Feature", StringComparison.Ordinal));
        Assert.Equal(removalOnly, pending.Contains("Approving allows this one removal; nothing is merged.", StringComparison.Ordinal));
        Assert.Equal(!removalOnly, pending.Contains("waves", StringComparison.Ordinal));
        Assert.Contains(removalOnly ? "Remove this Feature?" : "Approve this merge?", confirming);
        Assert.Contains(removalOnly ? "Removal approved" : "Merge approved", approved);
        Assert.Equal(!removalOnly, approved.Contains("before its next merge", StringComparison.Ordinal));
    }

    private sealed class FixedNavigation : NavigationManager
    {
        public FixedNavigation() => Initialize("http://localhost/", "http://localhost/ai-operations");
    }
}
