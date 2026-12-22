using GrayMoon.App.Data;
using GrayMoon.App.Models.Mcp;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Mcp;

/// <summary>The identity of an authenticated MCP request. Resolved from the database on every request.</summary>
public sealed record McpCaller(int GrantId, string ClientId, McpCapabilities Capabilities)
{
    public bool Has(McpCapabilities capability) => (Capabilities & capability) == capability;
}

/// <summary>A grant as the UI lists it. Never carries the token or its hash.</summary>
public sealed record McpGrantSummary(
    int GrantId,
    string ClientId,
    string Name,
    McpCapabilities Capabilities,
    DateTime CreatedAt,
    DateTime? RevokedAt,
    DateTime? LastSeenAt,
    string? LastClientName,
    string? LastClientVersion);

/// <summary>
/// Creates, authenticates and revokes MCP grants. One active grant per client on this machine: creating a grant for
/// a client revokes the client's previous one (Regenerate). Factory contexts only, since requests run concurrently.
/// </summary>
public sealed class McpGrantStore(IDbContextFactory<AppDbContext> dbContextFactory, TimeProvider timeProvider)
{
    private static readonly TimeSpan SeenWriteInterval = TimeSpan.FromMinutes(1);

    /// <summary>Makes a new grant for <paramref name="clientId"/> and returns it with its token, which is not stored.</summary>
    public async Task<(McpGrantSummary Grant, string Token)> CreateAsync(
        string clientId, McpCapabilities capabilities, CancellationToken cancellationToken = default)
    {
        var client = McpClients.Find(clientId) ?? throw new ArgumentException($"Unknown MCP client '{clientId}'.", nameof(clientId));
        if ((capabilities & McpCapabilities.Read) == 0)
            throw new ArgumentException("A grant always includes Read.", nameof(capabilities));

        var token = McpToken.Create();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.McpGrants
            .Where(g => g.ClientId == client.Id && g.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, now), cancellationToken);
        var row = new McpGrant
        {
            ClientId = client.Id,
            Name = $"{client.DisplayName} on this computer",
            TokenHash = McpToken.Hash(token),
            Capabilities = (int)capabilities,
            CreatedAt = now,
        };
        db.McpGrants.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (ToSummary(row), token);
    }

    /// <summary>
    /// Changes what an active grant may do, keeping its token. Takes effect on the client's next call; a client that
    /// cached the tool list sees new tools after it restarts.
    /// </summary>
    public async Task<bool> SetCapabilitiesAsync(int grantId, McpCapabilities capabilities, CancellationToken cancellationToken = default)
    {
        if ((capabilities & McpCapabilities.Read) == 0)
            throw new ArgumentException("A grant always includes Read.", nameof(capabilities));

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.McpGrants
            .Where(g => g.McpGrantId == grantId && g.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.Capabilities, (int)capabilities), cancellationToken) == 1;
    }

    /// <summary>The caller for a presented token, or null when no active grant matches.</summary>
    public async Task<McpCaller?> AuthenticateAsync(string token, CancellationToken cancellationToken = default)
    {
        var hash = McpToken.Hash(token);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.McpGrants.AsNoTracking()
            .Where(g => g.TokenHash == hash)
            .Select(g => new { g.McpGrantId, g.ClientId, g.TokenHash, g.Capabilities, g.RevokedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null || row.RevokedAt is not null || !McpToken.HashesEqual(row.TokenHash, hash) || McpClients.Find(row.ClientId) is null)
            return null;
        return new McpCaller(row.McpGrantId, row.ClientId, (McpCapabilities)row.Capabilities);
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
        return row is null || McpClients.Find(row.ClientId) is null ? null : new McpCaller(row.McpGrantId, row.ClientId, (McpCapabilities)row.Capabilities);
    }

    public async Task<bool> RevokeAsync(int grantId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.McpGrants
            .Where(g => g.McpGrantId == grantId && g.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, now), cancellationToken) > 0;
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

    private static McpGrantSummary ToSummary(McpGrant g) => new(
        g.McpGrantId, g.ClientId, g.Name, (McpCapabilities)g.Capabilities, g.CreatedAt, g.RevokedAt,
        g.LastSeenAt, g.LastClientName, g.LastClientVersion);
}
