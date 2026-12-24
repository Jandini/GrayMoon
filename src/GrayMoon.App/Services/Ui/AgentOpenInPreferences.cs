using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.Common.Ai;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Ui;

/// <summary>
/// Which AI agents the user wants the Open-in buttons to open in their Windows app instead of the command line
/// (Settings, Open in...). One choice per agent for every Workspace. Read once per circuit, so a later page has it in
/// its first paint; Settings saves through the same instance.
/// </summary>
public sealed class AgentOpenInPreferences(IDbContextFactory<AppDbContext> dbContextFactory)
{
    private IReadOnlySet<string>? _session;

    /// <summary>Provider ids (<see cref="AiProviderIds"/>) of the agents that open in their Windows app. Empty by default.</summary>
    public async ValueTask<IReadOnlySet<string>> GetAsync(CancellationToken cancellationToken = default)
    {
        if (_session is { } known)
            return known;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var settings = new AppSettingRepository(db);
        var inApp = new HashSet<string>(StringComparer.Ordinal);
        foreach (var providerId in AiProviderIds.All)
        {
            if (await settings.GetBoolAsync(AppSettingRepository.OpenAgentInAppKey(providerId)))
                inApp.Add(providerId);
        }

        return _session = inApp;
    }

    public async Task SetAsync(string providerId, bool inApp, CancellationToken cancellationToken = default)
    {
        if (!AiProviderIds.IsKnown(providerId))
            throw new ArgumentException($"Unknown agent '{providerId}'.", nameof(providerId));

        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            await new AppSettingRepository(db).SetBoolAsync(AppSettingRepository.OpenAgentInAppKey(providerId), inApp);

        _session = null;
    }
}
