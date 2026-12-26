namespace GrayMoon.App.Services.BranchHistory;

/// <summary>Settings of the branch history cache; section <see cref="SectionName"/>.</summary>
public sealed class BranchHistoryOptions
{
    public const string SectionName = "BranchHistory";

    /// <summary>Repositories read at the same time, over all contexts.</summary>
    public int MaxParallelReads { get; set; } = 4;

    /// <summary>A history is refreshed in the background for this long after Activity last showed it.</summary>
    public int WatchedDays { get; set; } = 14;

    /// <summary>A history nobody looked at for this long is deleted when the App starts. It is read again when it is opened.</summary>
    public int RetentionDays { get; set; } = 90;
}
