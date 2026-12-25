using System.Globalization;
using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Shared, replaceable cache of the latest validated materialized history. A read never declares the
/// current parent ref verified; the caller refreshes through the Worker. No history archive or blobs.
/// </summary>
public sealed class BranchActivityHistoryStore(IDbContextFactory<AppDbContext> factory)
{
    private const int MaxPayloadCharacters = 16 * 1024 * 1024;

    public async Task<IReadOnlyDictionary<string, BranchActivityRepositoryHistory>> ReadAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.WorkspaceBranchActivityHistories.AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value
                && r.WorkspaceFeatureContext!.WorkspaceId == workspaceId
                && r.WorkspaceRepository!.WorkspaceId == workspaceId)
            .ToListAsync(ct);
        var result = new Dictionary<string, BranchActivityRepositoryHistory>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var id = row.WorkspaceRepositoryId.ToString(CultureInfo.InvariantCulture);
            if (row.Payload.Length > MaxPayloadCharacters) continue;
            try
            {
                var history = JsonSerializer.Deserialize<BranchActivityRepositoryHistory>(row.Payload, WorkerResponseJson.Options);
                if (history is { Coverage: "complete" } && history.Id == id && history.Tip == row.Tip
                    && history.Baseline is not null && history.Commits is not null)
                    result[id] = history;
            }
            catch (JsonException) { /* A stale cache is expendable. Never fail the page. */ }
        }
        return result;
    }

    public Task SaveAsync(int workspaceId, WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<BranchActivityRepositoryHistory> histories, long started, CancellationToken ct)
    {
        // Serialize outside the database write lease.
        var payloads = histories.Where(h => h.Coverage == "complete")
            .Select(h => (History: h, Payload: JsonSerializer.Serialize(h with { Pending = 0 }, WorkerResponseJson.Options)))
            .Where(x => x.Payload.Length <= MaxPayloadCharacters
                && int.TryParse(x.History.Id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .ToDictionary(x => int.Parse(x.History.Id, CultureInfo.InvariantCulture));
        if (payloads.Count == 0) return Task.CompletedTask;
        return DbWriteConflict.RetryAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            if (!await db.WorkspaceFeatureContexts.AsNoTracking().AnyAsync(
                c => c.WorkspaceFeatureContextId == contextId.Value && c.WorkspaceId == workspaceId, ct))
                return;

            var ids = payloads.Keys.ToArray();
            var statuses = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == contextId.Value && ids.Contains(s.WorkspaceRepositoryId)
                    && s.WorkspaceRepository!.WorkspaceId == workspaceId)
                .ToDictionaryAsync(s => s.WorkspaceRepositoryId, ct);
            var rows = await db.WorkspaceBranchActivityHistories
                .Where(r => r.WorkspaceFeatureContextId == contextId.Value && ids.Contains(r.WorkspaceRepositoryId))
                .ToDictionaryAsync(r => r.WorkspaceRepositoryId, ct);
            foreach (var (id, value) in payloads)
            {
                // Do not replace a cached current range with an older scan that finished late.
                if (!statuses.TryGetValue(id, out var status) || status.HeadCommit != value.History.Tip
                    || status.HeadCommit is null && !status.IsUnbornBranch)
                    continue;
                if (rows.TryGetValue(id, out var row))
                {
                    if (row.ReadStartedUtcTicks >= started) continue;
                }
                else
                {
                    row = new WorkspaceBranchActivityHistory
                    {
                        WorkspaceFeatureContextId = contextId.Value, WorkspaceRepositoryId = id
                    };
                    db.WorkspaceBranchActivityHistories.Add(row);
                }
                row.ReadStartedUtcTicks = started;
                row.Tip = value.History.Tip;
                row.Payload = value.Payload;
            }
            await db.SaveChangesAsync(ct);
        }, ct);
    }
}
