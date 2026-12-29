using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Repositories;

public sealed class AppSettingRepository(AppDbContext db)
{
    public const string WorkspaceRootPathKey = "WorkspaceRootPath";

    /// <summary>
    /// Root directory for GrayMoon-managed Feature worktrees on the Worker host
    /// (e.g. C:\Users\name\.graymoon). Per-workspace paths are {root}\{WorkspaceName}\features.
    /// </summary>
    public const string FeatureStorageRootPathKey = "FeatureStorageRootPath";

    public const string TerminalShowByDefaultKey = "Terminal.ShowByDefault";
    public const bool TerminalShowByDefaultDefault = true;
    public const string TerminalTransparentBackdropKey = "Terminal.TransparentBackdrop";

    /// <summary>
    /// Removed setting (green or yellow log colour); yellow is the only colour now. Strict step 25 deletes the row,
    /// nothing reads or writes it.
    /// </summary>
    internal const string RemovedTerminalColorSchemeKey = "Terminal.ColorScheme";
    public const string SidebarCollapsedKey = "Sidebar.Collapsed";
    public const string TopBarShowKey = "TopBar.Show";

    /// <summary>When true, GrayMoon Desktop starts the Worker update at startup without asking.</summary>
    public const string WorkerAutoUpdateKey = "Worker.AutoUpdate";

    /// <summary>True once some Worker has presented the correct Worker secret (F2); from then on a Worker without a secret is rejected.</summary>
    public const string WorkerSecretSeenKey = "Security:WorkerSecretSeen";

    /// <summary>
    /// How the Open-in button of this agent opens it: a way id, or the boolean of an earlier version
    /// (<see cref="Services.Ui.OpenInWayIds.FromStored"/>). The key keeps the name from when it was that boolean.
    /// </summary>
    public static string OpenAgentInAppKey(string providerId) => $"OpenIn.WindowsApp.{providerId}";

    public async Task<string?> GetValueAsync(string key)
    {
        var setting = await db.Settings.FirstOrDefaultAsync(s => s.Key == key);
        return setting?.Value;
    }

    /// <remarks>
    /// Two callers can set a key for the first time together (two tabs, two requests): both find no row and add
    /// one, and the unique index on the key rejects the later save. A caller can also find a row that another
    /// one clears before the save. Neither is a failure of this call: it reads again and stores its value, so the
    /// key ends with what this call asked for, as when nobody raced it.
    /// <para>
    /// The context is the scope's (one per circuit or request) and other services track rows in it, so the repeat
    /// must not clear the tracker as <see cref="DbWriteConflict.RetryAsync(Func{Task}, CancellationToken)"/> expects.
    /// Only the setting that collided is detached; everything else stays tracked and is saved with the repeat. A
    /// conflict on any other row of that save is not this method's and is rethrown.
    /// </para>
    /// </remarks>
    public async Task SetValueAsync(string key, string? value)
    {
        for (var attempt = 1; ; attempt++)
        {
            var setting = await db.Settings.FirstOrDefaultAsync(s => s.Key == key);

            if (string.IsNullOrWhiteSpace(value))
            {
                if (setting == null)
                    return;

                db.Settings.Remove(setting);
            }
            else if (setting == null)
            {
                setting = new Setting { Key = key, Value = value };
                db.Settings.Add(setting);
            }
            else
            {
                setting.Value = value;
                db.Settings.Update(setting);
            }

            try
            {
                await db.SaveChangesAsync();
                return;
            }
            catch (DbUpdateException ex) when (attempt < DbWriteConflict.MaxAttempts
                                              && DbWriteConflict.IsLostRace(ex)
                                              && ex.Entries.Any(entry => ReferenceEquals(entry.Entity, setting)))
            {
                // Another caller added or removed this key first. Nothing of the failed save is stored. Forget this
                // row only, then read the key again and decide from what is stored now.
                db.Entry(setting).State = EntityState.Detached;
            }
        }
    }

    public async Task<bool> GetBoolAsync(string key, bool defaultValue = false)
    {
        var raw = await GetValueAsync(key);
        return ParseBool(raw, defaultValue);
    }

    public async Task SetBoolAsync(string key, bool value) =>
        await SetValueAsync(key, value ? "true" : "false");

    public static bool ParseBool(string? value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;
        return bool.TryParse(value, out var b) ? b : defaultValue;
    }

    /// <summary>Whether the loading overlay opens with the command log showing. One default for every reader.</summary>
    public Task<bool> GetTerminalShowByDefaultAsync() =>
        GetBoolAsync(TerminalShowByDefaultKey, TerminalShowByDefaultDefault);
}
