using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using GrayMoon.App.Tests.Mcp;

namespace GrayMoon.App.Tests.Operations;

/// <summary>The rows of the work authorizations: one open per grant and Feature, decided once, never past their time.</summary>
public sealed class WorkAuthorizationStoreTests : IAsyncLifetime
{
    private const int WorkspaceId = 4;
    private const McpCapabilities Push = McpCapabilities.Commit | McpCapabilities.RemotePush;
    private static readonly WorkspaceFeatureContextId Feature = new(11);
    private static readonly WorkspaceFeatureContextId OtherFeature = new(12);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"graymoon-work-auth-{Guid.NewGuid():N}.db");
    private readonly ManualClock _clock = new();
    private ServiceProvider _provider = null!;
    private IDbContextFactory<AppDbContext> _factory = null!;
    private WorkAuthorizationStore _store = null!;
    private int _changes;

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite($"Data Source={_path}"));
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.CreateSchemaAsync();
        _store = new WorkAuthorizationStore(_factory, _clock);
        _store.Changed += () => Interlocked.Increment(ref _changes);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    private async Task<WorkAuthorization> RequestAsync(int grantId = 1, WorkspaceFeatureContextId? context = null, McpCapabilities capabilities = Push, string? note = null, int? hours = null) =>
        (await _store.RequestAsync(grantId, WorkspaceId, context ?? Feature, capabilities, note, hours)).Authorization;

    private async Task<WorkAuthorizationState> StateAsync(WorkAuthorization authorization) => (await _store.GetAsync(authorization.AuthorizationId))!.State;

    [Fact]
    public async Task One_request_is_open_per_grant_and_Feature_and_another_scope_gets_its_own()
    {
        var first = await _store.RequestAsync(1, WorkspaceId, Feature, McpCapabilities.Commit, null, null);
        var same = await _store.RequestAsync(1, WorkspaceId, Feature, McpCapabilities.Commit, null, null);
        var different = await _store.RequestAsync(1, WorkspaceId, Feature, Push, null, null);

        Assert.True(first.Created);
        Assert.Matches("^wa_[0-9a-f]{32}$", first.Authorization.AuthorizationId);
        Assert.Equal((false, false, first.Authorization.AuthorizationId), (same.Created, same.Conflict, same.Authorization.AuthorizationId));
        Assert.Equal((false, true, first.Authorization.AuthorizationId), (different.Created, different.Conflict, different.Authorization.AuthorizationId));
        Assert.True((await _store.RequestAsync(1, WorkspaceId, OtherFeature, Push, null, null)).Created);
        Assert.True((await _store.RequestAsync(2, WorkspaceId, Feature, Push, null, null)).Created);

        // Approved is open too; closed is not.
        Assert.True(await _store.ApproveAsync(first.Authorization.AuthorizationId, TimeSpan.FromHours(1)));
        Assert.True((await _store.RequestAsync(1, WorkspaceId, Feature, Push, null, null)).Conflict);
        Assert.True(await _store.ReleaseAsync(first.Authorization.AuthorizationId, 1));
        Assert.True((await _store.RequestAsync(1, WorkspaceId, Feature, Push, null, null)).Created);
    }

    [Fact]
    public async Task Requests_at_the_same_time_leave_one_row()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _store.RequestAsync(1, WorkspaceId, Feature, Push, null, null))));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Authorization.AuthorizationId).Distinct());
        Assert.Single(await _store.ListPendingAsync());
    }

    [Fact]
    public async Task A_request_lapses_after_30_minutes_and_an_approval_at_the_time_the_person_chose()
    {
        var lapsed = await RequestAsync();
        _clock.Advance(WorkAuthorizationStore.RequestLifetime);
        Assert.Equal(WorkAuthorizationState.Expired, await StateAsync(lapsed));
        Assert.Empty(await _store.ListPendingAsync());
        Assert.False(await _store.ApproveAsync(lapsed.AuthorizationId, WorkAuthorizationStore.DefaultLifetime));

        // The lapsed row does not stand in the way of a new request.
        var approved = await RequestAsync();
        Assert.NotEqual(lapsed.AuthorizationId, approved.AuthorizationId);
        Assert.True(await _store.ApproveAsync(approved.AuthorizationId, TimeSpan.FromDays(7)));
        var listed = Assert.Single(await _store.ListApprovedAsync());
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromDays(7), listed.ExpiresAt);
        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        Assert.True(await _store.TryUseAsync(approved.AuthorizationId));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await _store.TryUseAsync(approved.AuthorizationId));
        Assert.Empty(await _store.ListApprovedAsync());
        Assert.Null(await _store.FindOpenAsync(1, Feature.Value));
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(169)]
    public async Task A_person_approves_for_1_hour_to_7_days_only(double hours)
    {
        var request = await RequestAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.ApproveAsync(request.AuthorizationId, TimeSpan.FromHours(hours)));
        Assert.Equal(WorkAuthorizationState.Pending, await StateAsync(request));
    }

    [Fact]
    public async Task The_hours_an_agent_asks_for_only_shorten_the_default_the_person_is_shown()
    {
        Assert.Equal(TimeSpan.FromHours(8), (await RequestAsync()).SuggestedLifetime);
        Assert.Equal(TimeSpan.FromHours(2), (await RequestAsync(context: OtherFeature, hours: 2)).SuggestedLifetime);
        Assert.Equal(TimeSpan.FromHours(2), (await _store.ListPendingAsync()).Single(a => a.ContextId == OtherFeature.Value).SuggestedLifetime);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.RequestAsync(3, WorkspaceId, Feature, Push, null, 9));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.RequestAsync(3, WorkspaceId, Feature, McpCapabilities.Destructive, null, null));
    }

    [Fact]
    public async Task Of_two_decisions_that_race_one_wins()
    {
        var request = await RequestAsync();

        var results = await Task.WhenAll(
            Task.Run(() => _store.ApproveAsync(request.AuthorizationId, TimeSpan.FromHours(1))),
            Task.Run(() => _store.DenyAsync(request.AuthorizationId)));

        Assert.Single(results, won => won);
        Assert.Equal(results[0] ? WorkAuthorizationState.Approved : WorkAuthorizationState.Denied, await StateAsync(request));
    }

    [Fact]
    public async Task Every_state_change_raises_Changed_and_a_refused_one_does_not()
    {
        async Task ExpectAsync(int raised, Func<Task> act)
        {
            var before = Volatile.Read(ref _changes);
            await act();
            Assert.Equal(raised, Volatile.Read(ref _changes) - before);
        }

        WorkAuthorization request = null!;
        await ExpectAsync(1, async () => request = await RequestAsync());
        await ExpectAsync(0, () => RequestAsync());
        await ExpectAsync(0, () => _store.RevokeAsync(request.AuthorizationId));
        await ExpectAsync(1, () => _store.ApproveAsync(request.AuthorizationId, TimeSpan.FromHours(1)));
        await ExpectAsync(0, () => _store.DenyAsync(request.AuthorizationId));
        await ExpectAsync(1, () => _store.TryUseAsync(request.AuthorizationId));
        await ExpectAsync(0, () => _store.ReleaseAsync(request.AuthorizationId, grantId: 2));
        await ExpectAsync(1, () => _store.RevokeAsync(request.AuthorizationId));
        await ExpectAsync(0, () => _store.TryUseAsync(request.AuthorizationId));
        await RequestAsync();
        var grants = new McpGrantStore(_factory, _clock, _store);
        var (grant, _) = await grants.CreateAsync("claude", McpCapabilities.Default);
        Assert.Equal(1, grant.GrantId);
        await ExpectAsync(1, () => grants.RevokeAsync(grant.GrantId));
        await ExpectAsync(0, () => grants.RevokeAsync(grant.GrantId));
    }

    [Fact]
    public async Task The_note_loses_its_control_characters_and_what_is_past_500()
    {
        Assert.Equal("Fix it", (await RequestAsync(note: "Fix\u001b it\0")).Note);
        Assert.Equal(500, (await RequestAsync(context: OtherFeature, note: new string('x', 600))).Note!.Length);
        Assert.Null((await RequestAsync(grantId: 2, note: " \n ")).Note);
    }

    /// <summary>Regression: a line break or a tab was removed like any control character, which joined the words around it.</summary>
    [Theory]
    [InlineData("Fix\nthe\rlogin\tnow", "Fix the login now")]
    [InlineData("Fix\r\nit", "Fix it")]
    [InlineData("Fix\n\nit,  now", "Fix  it,  now")]
    public async Task A_line_break_or_a_tab_in_the_note_becomes_a_space(string note, string expected) =>
        Assert.Equal(expected, (await RequestAsync(note: note)).Note);

    /// <summary>Regression: the cut at 500 could leave half a character behind.</summary>
    [Fact]
    public async Task The_note_is_never_cut_inside_a_character()
    {
        Assert.Equal(new string('x', 499), (await RequestAsync(note: new string('x', 499) + "\U0001F600")).Note);
        Assert.Equal(new string('x', 498) + "\U0001F600", (await RequestAsync(context: OtherFeature, note: new string('x', 498) + "\U0001F600y")).Note);
    }

    /// <summary>Format characters are invisible or turn the text around, so the person would read something else than what is stored.</summary>
    [Fact]
    public async Task The_note_loses_its_format_characters_and_keeps_the_rest()
    {
        // Right-to-left override, zero width space, byte order mark, and a tag character outside the first plane.
        Assert.Equal("Fix the login", (await RequestAsync(note: "Fix\u202e the\u200b lo\ufeffgin\U000E0041")).Note);
        Assert.Equal("Caf\u00e9 \U0001F600", (await RequestAsync(context: OtherFeature, note: "Caf\u00e9 \U0001F600")).Note);
        Assert.Null((await RequestAsync(grantId: 2, note: "\u202e\u200b")).Note);
    }

    [Fact]
    public async Task A_reader_that_fails_changes_no_result_and_stops_no_other_reader_and_is_logged()
    {
        var log = new RecordingLogger<WorkAuthorizationStore>();
        var store = new WorkAuthorizationStore(_factory, _clock, log);
        var told = 0;
        store.Changed += () => throw new InvalidOperationException("The page is gone.");
        store.Changed += () => told++;

        async Task<string> RequestedAsync(int grantId) => (await store.RequestAsync(grantId, WorkspaceId, Feature, Push, null, null)).Authorization.AuthorizationId;
        var first = await RequestedAsync(1);
        Assert.True(await store.ApproveAsync(first, TimeSpan.FromHours(1)));
        Assert.True(await store.TryUseAsync(first));
        Assert.True(await store.RevokeAsync(first));
        Assert.True(await store.DenyAsync(await RequestedAsync(1)));
        Assert.True(await store.ReleaseAsync(await RequestedAsync(1), 1));
        var last = await RequestedAsync(1);
        Assert.True(await store.ApproveAsync(last, TimeSpan.FromHours(1)));
        Assert.True(store.RevokeForHumanCancel(1, Feature.Value));

        Assert.Equal(11, told);
        Assert.Equal(11, log.Entries.Count(e => e.Exception is InvalidOperationException));
    }

    /// <summary>
    /// A person who narrows what a client may ask for ends every open authorization above it for good, pending ones too.
    /// What is still within it, and other clients' authorizations, stay.
    /// </summary>
    [Fact]
    public async Task A_lowered_ceiling_revokes_the_open_authorizations_above_it_and_raising_it_brings_none_back()
    {
        var grants = new McpGrantStore(_factory, _clock, _store);
        var (grant, _) = await grants.CreateAsync("claude", McpCapabilities.Default, maxCapabilities: Push);
        var (other, _) = await grants.CreateAsync("codex", McpCapabilities.Default, maxCapabilities: Push);
        var approved = await RequestAsync(grant.GrantId);
        Assert.True(await _store.ApproveAsync(approved.AuthorizationId, TimeSpan.FromHours(1)));
        var pending = await RequestAsync(grant.GrantId, OtherFeature);
        var within = await RequestAsync(grant.GrantId, new WorkspaceFeatureContextId(13), McpCapabilities.Commit);
        var foreign = await RequestAsync(other.GrantId);
        var before = _changes;

        Assert.True(await grants.SetCeilingAsync(grant.GrantId, McpCapabilities.Commit));

        Assert.Equal(before + 1, _changes);
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(approved));
        Assert.Equal(_clock.GetUtcNow(), (await _store.GetAsync(approved.AuthorizationId))!.DecidedAt);
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(pending));
        Assert.Equal(WorkAuthorizationState.Pending, await StateAsync(within));
        Assert.Equal(WorkAuthorizationState.Pending, await StateAsync(foreign));

        Assert.True(await grants.SetCeilingAsync(grant.GrantId, Push));
        Assert.Equal(before + 1, _changes);
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(approved));
        Assert.Null(await _store.FindOpenAsync(grant.GrantId, Feature.Value));

        Assert.True(await grants.SetCeilingAsync(grant.GrantId, null));
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(within));
        Assert.Equal(WorkAuthorizationState.Pending, await StateAsync(foreign));
    }

    [Fact]
    public async Task A_changed_base_revokes_the_open_authorizations_the_ceiling_no_longer_adds()
    {
        var grants = new McpGrantStore(_factory, _clock, _store);
        var (grant, _) = await grants.CreateAsync("claude", McpCapabilities.Default, maxCapabilities: Push);
        var commit = await RequestAsync(grant.GrantId, capabilities: McpCapabilities.Commit);
        var before = _changes;

        // The ceiling adds the same to these permissions.
        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | McpCapabilities.Destructive));
        Assert.Equal((WorkAuthorizationState.Pending, before), (await StateAsync(commit), _changes));

        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | McpCapabilities.Commit));
        Assert.Equal((WorkAuthorizationState.Revoked, before + 1), (await StateAsync(commit), _changes));
        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default));
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(commit));
    }

    /// <summary>
    /// Regression: raising the base to include Commit revoked an approved commit and push, although its push part was still
    /// within the ceiling. Only what is above the ceiling, or adds nothing to the base, ends.
    /// </summary>
    [Fact]
    public async Task A_raised_base_keeps_the_authorization_that_still_adds_something()
    {
        var grants = new McpGrantStore(_factory, _clock, _store);
        var (grant, _) = await grants.CreateAsync("claude", McpCapabilities.Default, maxCapabilities: Push);
        var approved = await RequestAsync(grant.GrantId);
        Assert.True(await _store.ApproveAsync(approved.AuthorizationId, TimeSpan.FromHours(1)));
        var before = _changes;

        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | McpCapabilities.Commit));
        Assert.Equal((WorkAuthorizationState.Approved, before), (await StateAsync(approved), _changes));

        // Now it adds nothing: the client may commit and push anyway.
        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | Push));
        Assert.Equal((WorkAuthorizationState.Revoked, before + 1), (await StateAsync(approved), _changes));
    }

    [Fact]
    public async Task A_ceiling_lowered_to_commit_revokes_an_approved_commit_and_push_also_under_a_base_that_commits()
    {
        var grants = new McpGrantStore(_factory, _clock, _store);
        var (grant, _) = await grants.CreateAsync("claude", McpCapabilities.Default, maxCapabilities: Push);
        var approved = await RequestAsync(grant.GrantId);
        Assert.True(await _store.ApproveAsync(approved.AuthorizationId, TimeSpan.FromHours(1)));
        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | McpCapabilities.Commit));

        Assert.True(await grants.SetCeilingAsync(grant.GrantId, McpCapabilities.Commit));

        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(approved));
    }

    [Fact]
    public async Task A_denial_only_denies_and_places_no_hold()
    {
        var holds = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        var request = await RequestAsync();

        Assert.True(await _store.DenyAsync(request.AuthorizationId));

        Assert.Equal(WorkAuthorizationState.Denied, await StateAsync(request));
        Assert.Empty(holds.ListActive());
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.OperationHolds.ToListAsync());
    }

    [Fact]
    public async Task The_receipt_pruning_keeps_the_authorizations()
    {
        var closed = await RequestAsync();
        await _store.ReleaseAsync(closed.AuthorizationId, 1);
        _clock.Advance(TimeSpan.FromDays(365));

        await new OperationJournal(_factory, _clock, NullLogger<OperationJournal>.Instance).PruneAsync();

        Assert.Equal(WorkAuthorizationState.Closed, await StateAsync(closed));
    }

    [Fact]
    public async Task The_grant_store_keeps_the_ceiling_a_person_chose_whatever_the_base_includes()
    {
        var grants = new McpGrantStore(_factory, _clock, _store);
        var (grant, token) = await grants.CreateAsync("claude", McpCapabilities.Default);
        async Task<McpCapabilities?> CeilingAsync() => (await grants.ListActiveAsync()).Single().MaxCapabilities;

        Assert.Null(grant.MaxCapabilities);
        Assert.True(await grants.SetCeilingAsync(grant.GrantId, McpCapabilities.RemotePush));
        Assert.Equal(Push, await CeilingAsync());
        Assert.Equal(Push, (await grants.AuthenticateAsync(token))!.Extras);
        await Assert.ThrowsAsync<ArgumentException>(() => grants.SetCeilingAsync(grant.GrantId, McpCapabilities.Destructive));

        await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | McpCapabilities.Commit);
        Assert.Equal(Push, await CeilingAsync());
        await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | Push);
        Assert.Equal(Push, await CeilingAsync());
        Assert.False((await grants.AuthenticateAsync(token))!.IsOptedIn);
        await grants.SetCeilingAsync(grant.GrantId, McpCapabilities.Commit);
        Assert.Equal(McpCapabilities.Commit, await CeilingAsync());
        Assert.False((await grants.AuthenticateAsync(token))!.IsOptedIn);

        // A replaced token keeps the ceiling only when the caller passes it on; the old grant's authorizations end.
        var open = await RequestAsync(grant.GrantId);
        var (replacement, _) = await grants.CreateAsync("claude", McpCapabilities.Default, maxCapabilities: McpCapabilities.Commit);
        Assert.Equal(McpCapabilities.Commit, replacement.MaxCapabilities);
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(open));
        Assert.False(await grants.SetCeilingAsync(grant.GrantId, Push));
    }

    /// <summary>
    /// Regression: raising the base to include commit and push erased the ceiling, so lowering it again left "Nothing more"
    /// although the person never changed that choice. A token replaced in between keeps it too. What ended stays ended.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_base_raised_over_the_ceiling_and_lowered_again_leaves_the_same_ceiling(bool replaceToken)
    {
        var grants = new McpGrantStore(_factory, _clock, _store);
        var (grant, token) = await grants.CreateAsync("claude", McpCapabilities.Default | McpCapabilities.Destructive, maxCapabilities: Push);
        var approved = await RequestAsync(grant.GrantId);
        Assert.True(await _store.ApproveAsync(approved.AuthorizationId, TimeSpan.FromHours(1)));

        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | Push));
        var raised = (await grants.AuthenticateAsync(token))!;
        Assert.Equal((McpCapabilities.Default | Push, McpCapabilities.None, false), (raised.Ceiling, raised.Extras, raised.IsOptedIn));
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(approved));
        if (replaceToken)
        {
            var current = (await grants.ListActiveAsync()).Single();
            (grant, token) = await grants.CreateAsync("claude", current.Capabilities, maxCapabilities: current.MaxCapabilities);
        }

        Assert.True(await grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | McpCapabilities.Destructive));

        Assert.Equal(Push, (await grants.ListActiveAsync()).Single().MaxCapabilities);
        Assert.Equal(Push, (await grants.AuthenticateAsync(token))!.Extras);
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(approved));
        Assert.Null(await _store.FindOpenAsync(grant.GrantId, Feature.Value));
    }

    /// <summary>A removed Feature closes the open rows of every grant there; one that ended before keeps how it ended.</summary>
    [Fact]
    public async Task A_removed_Feature_closes_its_open_authorizations_and_no_others()
    {
        var expired = await RequestAsync();
        _clock.Advance(WorkAuthorizationStore.RequestLifetime);
        var revoked = await RequestAsync();
        Assert.True(await _store.ApproveAsync(revoked.AuthorizationId, TimeSpan.FromHours(1)));
        Assert.True(await _store.RevokeAsync(revoked.AuthorizationId));
        var approved = await RequestAsync();
        Assert.True(await _store.ApproveAsync(approved.AuthorizationId, TimeSpan.FromHours(1)));
        var pending = await RequestAsync(grantId: 2);
        var otherFeature = await RequestAsync(context: OtherFeature);
        var holds = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        var removed = new RemovedContextApprovals(_store, new MergeAuthorizationStore(_factory, holds, _clock), new OperationApprovalStore(_factory, holds, _clock),
            _clock, NullLogger<RemovedContextApprovals>.Instance);
        var before = _changes;

        await using (var db = await _factory.CreateDbContextAsync())
            await removed.DeleteFeatureAsync(db, WorkspaceId, Feature, () => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(WorkAuthorizationState.Closed, await StateAsync(approved));
        Assert.Equal(WorkAuthorizationState.Closed, await StateAsync(pending));
        Assert.Equal(WorkAuthorizationState.Expired, await StateAsync(expired));
        Assert.Equal(WorkAuthorizationState.Revoked, await StateAsync(revoked));
        Assert.Equal(WorkAuthorizationState.Pending, await StateAsync(otherFeature));
        Assert.Equal(before + 1, _changes);
        Assert.False(await _store.ApproveAsync(pending.AuthorizationId, TimeSpan.FromHours(1)));

        // Nothing is open any more: nobody is told again.
        await using (var db = await _factory.CreateDbContextAsync())
            await removed.DeleteFeatureAsync(db, WorkspaceId, Feature, () => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(before + 1, _changes);
    }

    /// <summary>
    /// A person's cancel ends the authorization of exactly the operation's grant and context, also when the operation locks
    /// the whole Workspace. The agent's own cancel ends nothing.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_person_s_cancel_ends_the_authorization_and_the_agent_s_own_does_not(bool structural, bool byPerson)
    {
        var holds = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance, _clock);
        var coordinator = new OperationCoordinator(runner, _clock, NullLogger<OperationCoordinator>.Instance,
            new OperationJournal(_factory, _clock, NullLogger<OperationJournal>.Instance), holds, _store);
        var cancelled = await RequestAsync();
        var otherFeature = await RequestAsync(context: OtherFeature);
        var otherGrant = await RequestAsync(grantId: 2);
        foreach (var authorization in new[] { cancelled, otherFeature, otherGrant })
            await _store.ApproveAsync(authorization.AuthorizationId, TimeSpan.FromHours(1));
        var agent = OperationActor.McpGrant(1, "claude");

        coordinator.TryAdmit(
            new OperationRequest(new OperationDescriptor("workspace.update", OperationRisk.Local, structural, "Updating..."),
                structural ? OperationScope.Structural(WorkspaceId) : OperationScope.Context(WorkspaceId, Feature), agent),
            async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; },
            out var operation, out _, op => op.WorkContextId = Feature.Value);
        Assert.Equal(CancelResult.Requested, coordinator.RequestCancel(operation!.Id, byPerson ? OperationActor.Human : agent, null));

        Assert.Equal(byPerson ? WorkAuthorizationState.Revoked : WorkAuthorizationState.Approved, await StateAsync(cancelled));
        Assert.Equal(byPerson ? 1 : 0, holds.ListActive().Count);
        Assert.Equal(WorkAuthorizationState.Approved, await StateAsync(otherFeature));
        Assert.Equal(WorkAuthorizationState.Approved, await StateAsync(otherGrant));
        await operation.WhenCompleted;
    }
}
