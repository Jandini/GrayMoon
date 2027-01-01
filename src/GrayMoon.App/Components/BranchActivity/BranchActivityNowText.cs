using GrayMoon.App.Services.BranchActivity;

namespace GrayMoon.App.Components.BranchActivity;

public enum BranchActivityNowKind
{
    /// <summary>Nothing was known in this context until now.</summary>
    Reading,

    /// <summary>There are files, and the state of every repository is known.</summary>
    Files,

    /// <summary>There are files that only the bridge knows. The list follows.</summary>
    FilesToCome,

    /// <summary>Proven to have no uncommitted file (<see cref="BranchActivityStatus.IsClean"/>).</summary>
    Clean,
    NoCheckout,

    /// <summary>The state of some or all repositories is not known.</summary>
    NotKnown,

    /// <summary>Branch Activity could not be opened, so nobody says whether the files are all. "Try again" belongs to it.</summary>
    HistoryFailed,
}

/// <summary>
/// What is known of the uncommitted files of a context, in words. The one source for Working Changes, its header and the panel of Branch Activity. Beside
/// files <see cref="Text"/> is one line, or null when there is nothing to add.
/// </summary>
/// <param name="Text">The reason, or what follows from the title.</param>
/// <param name="Details">The whole errors of the repositories, for a tooltip.</param>
/// <param name="Unknown">How many repositories are not known.</param>
public sealed record BranchActivityNowText(BranchActivityNowKind Kind, string? Title = null, string? Text = null, string? Details = null, int Unknown = 0)
{
    public const string HistoryNotOpened = "Branch Activity could not be opened.";
    private const string TitleNotKnown = "It is not known what is uncommitted";
    private const int MostNames = 3;
    private const int LongestError = 160;

    private static readonly BranchActivityNowText Reading = new(BranchActivityNowKind.Reading, Text: "Reading the uncommitted files");

    /// <summary>A count of 0 is a fact.</summary>
    public bool IsZeroKnown => Kind is BranchActivityNowKind.Files or BranchActivityNowKind.Clean;

    /// <summary>For a header: null when nothing is in doubt.</summary>
    public string? Label => Kind is not (BranchActivityNowKind.NotKnown or BranchActivityNowKind.HistoryFailed) ? null : Unknown > 0 ? $"{Unknown} not known" : "Not known";

    /// <summary>The text with all that is known of the errors.</summary>
    public string? Tooltip => Details is null ? Text : Text + Environment.NewLine + Details;

    /// <param name="status">What the bridge knows; null until it has read the context.</param>
    /// <param name="files">What the page has.</param>
    /// <param name="before">What was said last in this context. The page and the bridge hear of a commit one after the other, and between the two it stays.</param>
    public static BranchActivityNowText Of(BranchActivityStatus? status, BranchActivityWorkingFiles files, bool isHistoryFailed, BranchActivityNowText? before = null)
    {
        var earlier = before is { Kind: not (BranchActivityNowKind.Reading or BranchActivityNowKind.HistoryFailed) } ? before : null;
        if (files == BranchActivityWorkingFiles.Reading)
            return earlier ?? Reading;
        if (isHistoryFailed)
            return new(BranchActivityNowKind.HistoryFailed, TitleNotKnown, HistoryNotOpened);
        if (files == BranchActivityWorkingFiles.Failed)
            return new(BranchActivityNowKind.NotKnown, TitleNotKnown, "The working changes could not be loaded.");
        var hasFiles = files == BranchActivityWorkingFiles.Some;
        if (status is not { WasRead: true } and not { IsReadFailed: true })
            return hasFiles ? new(BranchActivityNowKind.Files) : earlier ?? Reading;
        if (DoubtOf(status) is { } doubt)
            return doubt;
        if (status.Repositories.Count == 0)
            return hasFiles ? new(BranchActivityNowKind.Files) : new(BranchActivityNowKind.NoCheckout, "No repositories here", "So there are no uncommitted files.");
        if (!status.HasCheckout)
            return new(BranchActivityNowKind.NoCheckout, "No repository has a checkout here", hasFiles ? "No repository has a checkout here." : "So there are no uncommitted files.");
        if (hasFiles)
            return new(BranchActivityNowKind.Files);
        if (status.IsClean)
            return new(BranchActivityNowKind.Clean);
        // The page had files a moment ago: it knows of the commit, and the bridge will.
        if (earlier is { Kind: BranchActivityNowKind.Files })
            return earlier;
        return new(BranchActivityNowKind.FilesToCome, Text: status.UncommittedFiles == 1 ? "1 uncommitted file is not shown yet" : $"{status.UncommittedFiles} uncommitted files are not shown yet");
    }

    /// <summary>Why the state of some or all repositories is not known; null when each one is.</summary>
    private static BranchActivityNowText? DoubtOf(BranchActivityStatus status)
    {
        // Those with a failed read first: only they have something to do.
        var unknown = status.UnknownRepositories.OrderBy(r => r.Reason == BranchActivityUnknownReason.ReadFailed ? 0 : 1).ToList();
        if (status.Monitoring == BranchActivityMonitoring.Paused)
            return NotKnown("Monitoring is paused while GrayMoon creates or removes folders.");
        if (status is { Monitoring: BranchActivityMonitoring.WorkerAway, HasCheckout: true })
            return NotKnown("The Worker is not connected.");
        if (unknown.Count == 0)
            return status.IsReadFailed ? NotKnown("The state of the repositories could not be read.") : null;

        var others = unknown.Count - MostNames;
        var names = string.Join(", ", unknown.Take(MostNames).Select(r => r.Name)) + (others > 0 ? $" and {others} {(others == 1 ? "other" : "others")}" : "");
        var failed = unknown.Count(r => r.Reason == BranchActivityUnknownReason.ReadFailed);
        var reason = failed == unknown.Count ? "Could not be read" : failed == 0 ? "No read since the last interruption" : "Could not be read, or not since the last interruption";
        return NotKnown($"{reason}: {names}." + (unknown is [{ Error: { } error }] ? " " + FirstLineOf(error) : ""));

        BranchActivityNowText NotKnown(string text)
        {
            var errors = unknown.Where(r => r.Error is not null).Select(r => $"{r.Name}: {r.Error}").ToList();
            return new(BranchActivityNowKind.NotKnown, TitleNotKnown, text, errors.Count > 0 ? string.Join(Environment.NewLine, errors) : null, unknown.Count);
        }
    }

    private static string FirstLineOf(string error)
    {
        var line = error.AsSpan().Trim();
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0)
            line = line[..end].TrimEnd();
        return line.Length > LongestError ? $"{line[..LongestError].TrimEnd()}..." : line.ToString();
    }
}
