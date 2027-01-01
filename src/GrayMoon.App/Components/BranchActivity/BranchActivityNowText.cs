using GrayMoon.App.Services.BranchActivity;

namespace GrayMoon.App.Components.BranchActivity;

public enum BranchActivityNowKind
{
    /// <summary>Nothing was known in this context until now.</summary>
    Reading,

    /// <summary>There are files, and the state of every repository is known.</summary>
    Files,

    /// <summary>The page has no file any more and the bridge has not answered since: it still counts some. Nothing is said, and no zero is a fact.</summary>
    Between,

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
/// <param name="Details">The text with the whole errors of the repositories, for a tooltip. Null when <paramref name="Text"/> is all.</param>
/// <param name="Unknown">How many repositories are not known.</param>
public sealed record BranchActivityNowText(BranchActivityNowKind Kind, string? Title = null, string? Text = null, string? Details = null, int Unknown = 0)
{
    public const string HistoryNotOpened = "Branch Activity could not be opened.";
    private const string TitleNotKnown = "It is not known what is uncommitted";
    private const string NoCheckout = "No repository has a checkout here";
    private const int MostNames = 3;
    private const int LongestError = 160;

    private static readonly BranchActivityNowText Reading = new(BranchActivityNowKind.Reading, Text: "Reading the uncommitted files");

    /// <summary>A count of 0 is a fact.</summary>
    public bool IsZeroKnown => Kind is BranchActivityNowKind.Files or BranchActivityNowKind.Clean;

    /// <summary>The answer of the bridge that this is from. <see cref="BranchActivityNowKind.Between"/> ends with the next one.</summary>
    private BranchActivityStatus? Status { get; init; }

    /// <summary>For a header: null when nothing is in doubt.</summary>
    public string? Label => Kind is not (BranchActivityNowKind.NotKnown or BranchActivityNowKind.HistoryFailed) ? null : Unknown > 0 ? $"{Unknown} not known" : "Not known";

    /// <summary>The text with all that is known of the errors.</summary>
    public string? Tooltip => Details ?? Text;

    /// <param name="status">What the bridge knows; null until it has read the context.</param>
    /// <param name="files">What the page has.</param>
    /// <param name="before">What was said last in this context. The page and the bridge hear of a commit one after the other. Between the two nothing new is claimed.</param>
    public static BranchActivityNowText Of(BranchActivityStatus? status, BranchActivityWorkingFiles files, bool isHistoryFailed, BranchActivityNowText? before = null)
    {
        if (isHistoryFailed)
            return new(BranchActivityNowKind.HistoryFailed, TitleNotKnown, HistoryNotOpened);
        if (files == BranchActivityWorkingFiles.Failed)
            return new(BranchActivityNowKind.NotKnown, TitleNotKnown, "The working changes could not be loaded.");
        var known = status is { WasRead: true } or { IsReadFailed: true } ? status : null;
        var hasFiles = files == BranchActivityWorkingFiles.Some;
        if (known is not null && DoubtOf(known) is { } doubt)
            return doubt;
        if (hasFiles)
            return OldFilesOf(known) ?? NotListedOf(known) ?? new(BranchActivityNowKind.Files) { Status = known };
        if (known is null || files == BranchActivityWorkingFiles.Reading)
            return before is { Kind: BranchActivityNowKind.Clean } && known is not { IsClean: false } ? before : Reading;
        if (known.Repositories.Count == 0)
            return new(BranchActivityNowKind.NoCheckout, "No repositories here", "So there are no uncommitted files.");
        if (!known.HasCheckout)
            return new(BranchActivityNowKind.NoCheckout, NoCheckout, "So there are no uncommitted files.");
        if (known.IsClean)
            return new(BranchActivityNowKind.Clean);
        // The page had files a moment ago: it knows of the commit, and the next answer of the bridge will.
        if (before is { Kind: BranchActivityNowKind.Files or BranchActivityNowKind.Between } && ReferenceEquals(before.Status, known))
            return new(BranchActivityNowKind.Between) { Status = known };
        var toCome = known.Repositories.Where(r => !r.IsNotListed).Sum(r => r.PendingCount);
        return toCome == 0 && NotListedOf(known) is { } notListed ? notListed
            : new(BranchActivityNowKind.FilesToCome, Text: toCome == 1 ? "1 uncommitted file is not shown yet" : $"{toCome} uncommitted files are not shown yet");
    }

    /// <summary>Changes leaves a repository out that needs repair or is being removed, so its files will not come.</summary>
    private static BranchActivityNowText? NotListedOf(BranchActivityStatus? status) =>
        status?.Repositories.Where(r => r is { IsNotListed: true, PendingCount: > 0 }).Select(r => r.Name).ToList() is { Count: > 0 } names
            ? new(BranchActivityNowKind.NotKnown, "Not all uncommitted files are listed", $"Not listed, because it needs repair or is being removed: {NamesOf(names)}.", Unknown: names.Count)
            : null;

    /// <summary>The files of a repository stay stored when it has no checkout any more.</summary>
    private static BranchActivityNowText? OldFilesOf(BranchActivityStatus? status)
    {
        if (status is { HasCheckout: false, Repositories.Count: > 0 })
            return new(BranchActivityNowKind.NoCheckout, NoCheckout, NoCheckout + ".");
        return status?.Repositories.Where(r => r.HasOldFiles).Select(r => r.Name).ToList() is { Count: > 0 } names
            ? new(BranchActivityNowKind.NotKnown, TitleNotKnown, $"No checkout any more, so its files are old: {NamesOf(names)}.", Unknown: names.Count)
            : null;
    }

    private static string NamesOf(IReadOnlyList<string> names)
    {
        var others = names.Count - MostNames;
        return string.Join(", ", names.Take(MostNames)) + (others > 0 ? $" and {others} {(others == 1 ? "other" : "others")}" : "");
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

        var failed = unknown.Count(r => r.Reason == BranchActivityUnknownReason.ReadFailed);
        var reason = failed == unknown.Count ? "Could not be read" : failed == 0 ? "No read since the last interruption" : "Could not be read, or not since the last interruption";
        var said = $"{reason}: {NamesOf([.. unknown.Select(r => r.Name)])}.";
        if (unknown is [{ Error: { } error }])
            return NotKnown($"{said} {FirstLineOf(error)}", $"{said} {error.Trim()}");
        var errors = unknown.Where(r => r.Error is not null).Select(r => $"{r.Name}: {r.Error}").ToList();
        return NotKnown(said, errors.Count > 0 ? string.Join(Environment.NewLine, errors.Prepend(said)) : null);

        BranchActivityNowText NotKnown(string text, string? details = null) => new(BranchActivityNowKind.NotKnown, TitleNotKnown, text, details, unknown.Count);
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
