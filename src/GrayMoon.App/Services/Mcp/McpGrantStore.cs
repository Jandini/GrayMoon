using GrayMoon.App.Data;
using GrayMoon.App.Models.Mcp;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Mcp;

/// <summary>The identity of an authenticated MCP request. Resolved from the database on every request.</summary>
/// <param name="Capabilities">The base: what the client may do everywhere, without asking.</param>
/// <param name="MaxCapabilities">What a person may add for one Feature at a time, as they chose it; null when they chose nothing. A value the base already includes adds nothing: see <see cref="Extras"/>.</param>
public sealed record McpCaller(int GrantId, string ClientId, McpCapabilities Capabilities, McpCapabilities? MaxCapabilities = null)
{
    /// <summary>The only capabilities a ceiling can add. Never Destructive: a merge has its own approval.</summary>
    public const McpCapabilities Elevatable = McpCapabilities.Commit | McpCapabilities.RemotePush;

    /// <summary>The base and what a person may add to it. It allows nothing by itself: see <see cref="McpEffectiveAccess"/>.</summary>
    public McpCapabilities Ceiling => Capabilities | ((MaxCapabilities ?? McpCapabilities.None) & Elevatable);

    /// <summary>What the ceiling adds to the base.</summary>
    public McpCapabilities Extras => Ceiling & ~Capabilities;

    /// <summary>A person allowed this client to ask for more in one Feature at a time.</summary>
    public bool IsOptedIn => Extras != McpCapabilities.None;

    /// <summary>True when the base has <paramref name="capability"/>. For a commit or push ask <see cref="McpEffectiveAccess"/>.</summary>
    public bool Has(McpCapabilities capability) => (Capabilities & capability) == capability;
}

/// <summary>A grant as the UI lists it. Never carries the token or its hash.</summary>
/// <param name="Name">The client's display name (<see cref="McpClients.NameOf"/>), whatever name is stored.</param>
public sealed record McpGrantSummary(
    int GrantId,
    string ClientId,
    string Name,
    McpCapabilities Capabilities,
    DateTime CreatedAt,
    DateTime? RevokedAt,
    DateTime? LastSeenAt,
    string? LastClientName,
    string? LastClientVersion,
    McpCapabilities? MaxCapabilities = null);

/// <summary>What changing a grant's permissions or ceiling did. Reads as <paramref name="Changed"/> where only that matters.</summary>
/// <param name="Changed">False, and nothing changed, when the grant is not active.</param>
/// <param name="RevokedAuthorizations">How many pending or approved work authorizations ended with the change.</param>
public readonly record struct McpAccessChange(bool Changed, int RevokedAuthorizations)
{
    public static implicit operator bool(McpAccessChange change) => change.Changed;
}

/// <summary>
/// Creates, authenticates and revokes MCP grants. One active grant per client on this machine: creating a grant for
/// a client revokes the client's previous one (Regenerate). Factory contexts only, since requests run concurrently.
/// </summary>
/// <param name="authorizations">Told when a revoked or narrowed grant takes work authorizations with it, so the Agents page re-reads.</param>
public sealed class McpGrantStore(
    IDbContextFactory<AppDbContext> dbContextFactory, TimeProvider timeProvider, Operations.WorkAuthorizationStore? authorizations = null)
{
    private static readonly TimeSpan SeenWriteInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Makes a new grant for <paramref name="clientId"/> and returns it with its token, which is not stored. The work
    /// authorizations of the grant it replaces are revoked with it. <paramref name="maxCapabilities"/> is the ceiling, as
    /// in <see cref="SetCeilingAsync"/>.
    /// </summary>
    public async Task<(McpGrantSummary Grant, string Token)> CreateAsync(
        string clientId, McpCapabilities capabilities, CancellationToken cancellationToken = default, McpCapabilities? maxCapabilities = null)
    {
        var client = McpClients.Find(clientId) ?? throw new ArgumentException($"Unknown MCP client '{clientId}'.", nameof(clientId));
        if ((capabilities & McpCapabilities.Read) == 0)
            throw new ArgumentException("A grant always includes Read.", nameof(capabilities));

        var max = NormalizeCeiling(maxCapabilities, nameof(maxCapabilities));
        var token = McpToken.Create();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var replaced = await db.McpGrants
            .Where(g => g.ClientId == client.Id && g.RevokedAt == null)
            .Select(g => g.McpGrantId)
            .ToListAsync(cancellationToken);
        await db.McpGrants
            .Where(g => g.ClientId == client.Id && g.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, now), cancellationToken);
        var revoked = 0;
        foreach (var grantId in replaced)
            revoked += await Operations.WorkAuthorizationStore.RevokeRowsOfGrantAsync(db, grantId, now, cancellationToken);
        var row = new McpGrant
        {
            ClientId = client.Id,
            Name = client.DisplayName,
            TokenHash = McpToken.Hash(token),
            Capabilities = (int)capabilities,
            MaxCapabilities = (int?)max,
            CreatedAt = now,
        };
        db.McpGrants.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (revoked > 0)
            authorizations?.NotifyChanged();
        return (ToSummary(row), token);
    }

    /// <summary>
    /// Changes what an active grant may do, keeping its token. Takes effect on the client's next call; a client that
    /// cached the tool list sees new tools after it restarts. The ceiling stays what the person chose, also while the new
    /// base includes it. The open work authorizations that add nothing to the new base are revoked, by the rule of
    /// <see cref="SetCeilingAsync"/>.
    /// </summary>
    public async Task<McpAccessChange> SetCapabilitiesAsync(int grantId, McpCapabilities capabilities, CancellationToken cancellationToken = default)
    {
        if ((capabilities & McpCapabilities.Read) == 0)
            throw new ArgumentException("A grant always includes Read.", nameof(capabilities));

        return await ChangeAccessAsync(grantId, active => active.ExecuteUpdateAsync(
            s => s.SetProperty(g => g.Capabilities, (int)capabilities), cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Sets what a person may add to an active grant for one Feature at a time: Commit, or RemotePush (which includes
    /// Commit); null for nothing more. Stored as chosen, also when the base already includes it: it adds nothing then
    /// (<see cref="McpCaller.Extras"/>), and counts again under a smaller base. Takes effect on the next call.
    /// A pending or approved work authorization that has something above the new ceiling, or nothing the base lacks, is
    /// revoked in the same change; raising the ceiling again never brings it back.
    /// </summary>
    public async Task<McpAccessChange> SetCeilingAsync(int grantId, McpCapabilities? maxCapabilities, CancellationToken cancellationToken = default)
    {
        var max = (int?)NormalizeCeiling(maxCapabilities, nameof(maxCapabilities));
        return await ChangeAccessAsync(grantId, active => active.ExecuteUpdateAsync(
            s => s.SetProperty(g => g.MaxCapabilities, max), cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Changes the active grant with <paramref name="update"/> and revokes, in the same transaction, its open work
    /// authorizations that are above its ceiling now or add nothing to its base.
    /// </summary>
    private async Task<McpAccessChange> ChangeAccessAsync(int grantId, Func<IQueryable<McpGrant>, Task<int>> update, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await update(db.McpGrants.Where(g => g.McpGrantId == grantId && g.RevokedAt == null)) != 1)
            return default;

        var row = await db.McpGrants.AsNoTracking().SingleAsync(g => g.McpGrantId == grantId, cancellationToken);
        var grant = new McpCaller(row.McpGrantId, row.ClientId, (McpCapabilities)row.Capabilities, (McpCapabilities?)row.MaxCapabilities);
        var revoked = await Operations.WorkAuthorizationStore.RevokeRowsOfGrantAsync(db, grantId, timeProvider.GetUtcNow().UtcDateTime, cancellationToken, grant);
        await transaction.CommitAsync(cancellationToken);
        if (revoked > 0)
            authorizations?.NotifyChanged();
        return new McpAccessChange(true, revoked);
    }

    private static McpCapabilities? NormalizeCeiling(McpCapabilities? max, string parameter)
    {
        if (max is null or McpCapabilities.None)
            return null;
        if ((max & ~McpCaller.Elevatable) != McpCapabilities.None)
            throw new ArgumentException("Only Commit and RemotePush can be allowed for one Feature at a time.", parameter);
        return (max & McpCapabilities.RemotePush) != 0 ? McpCaller.Elevatable : max;
    }

    /// <summary>The caller for a presented token, or null when no active grant matches.</summary>
    public async Task<McpCaller?> AuthenticateAsync(string token, CancellationToken cancellationToken = default)
    {
        var hash = McpToken.Hash(token);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.McpGrants.AsNoTracking()
            .Where(g => g.TokenHash == hash)
            .Select(g => new { g.McpGrantId, g.ClientId, g.TokenHash, g.Capabilities, g.MaxCapabilities, g.RevokedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null || row.RevokedAt is not null || !McpToken.HashesEqual(row.TokenHash, hash) || McpClients.Find(row.ClientId) is null)
            return null;
        return new McpCaller(row.McpGrantId, row.ClientId, (McpCapabilities)row.Capabilities, (McpCapabilities?)row.MaxCapabilities);
    }

    /// <summary>True when <paramref name="tokenHash"/> is the token of the client's active grant.</summary>
    public async Task<bool> IsActiveTokenHashAsync(string clientId, string tokenHash, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.McpGrants.AsNoTracking()
            .AnyAsync(g => g.ClientId == clientId && g.RevokedAt == null && g.TokenHash == tokenHash, cancellationToken);
    }

    /// <summary>The active grant of a client, or null.</summary>
    public async Task<McpCaller?> GetActiveAsync(int grantId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.McpGrants.AsNoTracking()
            .FirstOrDefaultAsync(g => g.McpGrantId == grantId && g.RevokedAt == null, cancellationToken);
        return row is null || McpClients.Find(row.ClientId) is null ? null
            : new McpCaller(row.McpGrantId, row.ClientId, (McpCapabilities)row.Capabilities, (McpCapabilities?)row.MaxCapabilities);
    }

    /// <summary>Revokes a grant, and with it its pending and approved work authorizations.</summary>
    public async Task<bool> RevokeAsync(int grantId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var revoked = await db.McpGrants
            .Where(g => g.McpGrantId == grantId && g.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, now), cancellationToken) > 0;
        var authorizationsRevoked = await Operations.WorkAuthorizationStore.RevokeRowsOfGrantAsync(db, grantId, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (authorizationsRevoked > 0)
            authorizations?.NotifyChanged();
        return revoked;
    }

    public async Task<IReadOnlyList<McpGrantSummary>> ListActiveAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.McpGrants.AsNoTracking()
            .Where(g => g.RevokedAt == null)
            .OrderBy(g => g.ClientId)
            .ToListAsync(cancellationToken);
        // A grant of a client GrayMoon no longer supports (Gemini CLI) is not listed; it is refused too.
        return rows.Where(r => McpClients.Find(r.ClientId) is not null).Select(ToSummary).ToList();
    }

    /// <summary>
    /// Records that the grant was used, at most once a minute per grant unless the client name or version changed,
    /// so a busy agent does not write the database on every request.
    /// </summary>
    public async Task RecordSeenAsync(int grantId, string? clientName, string? clientVersion, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var name = Bound(clientName, 100);
        var version = Bound(clientVersion, 50);
        var threshold = now - SeenWriteInterval;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.McpGrants
            .Where(g => g.McpGrantId == grantId &&
                        (g.LastSeenAt == null || g.LastSeenAt < threshold ||
                         (name != null && g.LastClientName != name) ||
                         (version != null && g.LastClientVersion != version)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(g => g.LastSeenAt, now)
                .SetProperty(g => g.LastClientName, g => name ?? g.LastClientName)
                .SetProperty(g => g.LastClientVersion, g => version ?? g.LastClientVersion), cancellationToken);
    }

    private static string? Bound(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = new string(value.Trim().Where(c => !char.IsControl(c)).ToArray());
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    // The name comes from the client, not from the row: a grant made by an earlier version has an older name stored.
    private static McpGrantSummary ToSummary(McpGrant g) => new(
        g.McpGrantId, g.ClientId, McpClients.NameOf(g.ClientId), (McpCapabilities)g.Capabilities, g.CreatedAt, g.RevokedAt,
        g.LastSeenAt, g.LastClientName, g.LastClientVersion, (McpCapabilities?)g.MaxCapabilities);
}
