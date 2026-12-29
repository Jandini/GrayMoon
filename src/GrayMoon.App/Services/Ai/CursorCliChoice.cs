using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Ui;
using GrayMoon.Common.Ai;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Ai;

/// <summary>
/// The CLI that AI text of the <c>cursor</c> provider may use, from the choice in Settings (Open in..., Cursor). The Worker
/// gets it with every check and every generation, so a CLI a company blocks is never started. Read from the database each
/// time: a new choice counts at once, in every circuit.
/// </summary>
public sealed class CursorCliChoice(IDbContextFactory<AppDbContext> dbContextFactory)
{
    /// <summary>The command of Cursor Agent, as the Worker's adapter names it.</summary>
    public const string CursorAgent = "cursor-agent";

    public static string SettingKey { get; } = AppSettingRepository.OpenAgentInAppKey(AiProviderIds.Cursor);

    /// <summary><c>grok</c> or <c>cursor-agent</c>, or null when the Worker uses the first CLI it finds.</summary>
    public async Task<string?> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return CliName(await new AppSettingRepository(db).GetValueAsync(SettingKey));
    }

    /// <summary>The CLI name for the value stored under <see cref="SettingKey"/>. The Windows app and no saved choice name none.</summary>
    public static string? CliName(string? stored) => OpenInWayIds.FromStored(stored) switch
    {
        OpenInWayIds.Cli => "grok",
        OpenInWayIds.CursorAgent => CursorAgent,
        _ => null,
    };
}
