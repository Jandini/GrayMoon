using GrayMoon.App.Data;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Worker;
using GrayMoon.Common.Ai;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Ui;

/// <summary>
/// The way the user wants each AI agent opened by its Open-in button (Settings, Open in...). One choice per agent for
/// every Workspace. Read once per circuit, so a later page has it in its first paint; Settings saves through the same
/// instance.
/// </summary>
public sealed class AgentOpenInPreferences(IDbContextFactory<AppDbContext> dbContextFactory, HostInfoCache hostInfo)
{
    private IReadOnlyDictionary<string, string>? _session;

    /// <summary>The saved way (<see cref="OpenInWayIds"/>) by provider id (<see cref="AiProviderIds"/>). An agent with no saved choice is not in it.</summary>
    public async ValueTask<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default)
    {
        if (_session is { } known)
            return known;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var settings = new AppSettingRepository(db);
        var ways = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var providerId in AiProviderIds.All)
        {
            if (OpenInWayIds.FromStored(await settings.GetValueAsync(AppSettingRepository.OpenAgentInAppKey(providerId))) is { } way)
                ways[providerId] = way;
        }

        return _session = ways;
    }

    public async Task SetAsync(string providerId, string way, CancellationToken cancellationToken = default)
    {
        var agent = FeatureOpenInTools.Agents.FirstOrDefault(a => a.ProviderId == providerId)
            ?? throw new ArgumentException($"Unknown agent '{providerId}'.", nameof(providerId));
        if (agent.Ways.All(w => w.Id != way))
            throw new ArgumentException($"{agent.Name} cannot be opened with '{way}'.", nameof(way));

        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            await new AppSettingRepository(db).SetValueAsync(AppSettingRepository.OpenAgentInAppKey(providerId), way);

        _session = null;
        // The choice also names the CLI that AI text uses, and the last host check may have looked at the other one.
        if (providerId == AiProviderIds.Cursor)
            hostInfo.CursorCliChanged();
    }
}
