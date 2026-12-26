using System.Globalization;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>The words of Branch Activity for the values of its data. A value that is not known here is shown as it is.</summary>
internal static class BranchActivityText
{
    /// <summary>By <c>ActivityNetState</c>.</summary>
    public static readonly IReadOnlyList<string> Nets = ["Not changed", "Added", "Modified", "Deleted", "Same as at the start again", "Added and removed again"];

    /// <summary>By <c>ActivityEventKind</c>.</summary>
    private static readonly GitChangeKind[] Kinds = [GitChangeKind.None, GitChangeKind.Added, GitChangeKind.Modified, GitChangeKind.Deleted, GitChangeKind.Renamed, GitChangeKind.Copied, GitChangeKind.TypeChanged];

    private static readonly string[] Signs = ["", "Renamed", "Copied", "Type changed"];

    public static string Net(int net) => net >= 0 && net < Nets.Count ? Nets[net] : Nets[0];
    public static string Kind(int kind) => kind > 0 && kind < Kinds.Length ? GitChangeStatusPresentation.Label(Kinds[kind], false) : "Changed";

    /// <summary>The letter of what one commit did, and the class of its color: both as in the tree of Changes.</summary>
    public static (string Letter, string CssClass) LetterOfKind(int kind) =>
        kind > 0 && kind < Kinds.Length
            ? (GitChangeStatusPresentation.Letter(Kinds[kind], false), "git-changes-tree__status--" + GitChangeStatusPresentation.CssClass(Kinds[kind], false))
            : ("", "");

    /// <summary>The sign of a file that came and went. The map has no room for it and draws a cross.</summary>
    public const string AddedAndRemoved = "A+D";

    /// <summary>
    /// The letter of a net state. A file that is there and another one says how it came there; one that is gone says only that. What Git has
    /// no letter for has a plain sign and no color.
    /// </summary>
    public static (string Letter, string CssClass) LetterOfNet(int net, int sign) => net switch
    {
        1 or 2 when sign is >= 1 and <= 3 => LetterOfKind(3 + sign),
        >= 1 and <= 3 => LetterOfKind(net),
        4 => ("=", "branch-activity-letter--quiet"),
        5 => (AddedAndRemoved, "branch-activity-letter--quiet branch-activity-letter--both"),
        _ => ("", ""),
    };

    /// <summary>The letter of a change that is not committed (<see cref="BranchActivityUncommittedFile.Kind"/>), and the class of its color. A conflict has the sign of the map.</summary>
    public static (string Letter, string CssClass) LetterOfUncommitted(string kind) =>
        kind == Conflict ? (Conflict, "git-changes-tree__status--" + GitChangeStatusPresentation.CssClass(GitChangeKind.Unmerged, true)) : LetterOfKind(KindOf(kind));

    public static string Uncommitted(string kind) => kind == Conflict ? GitChangeStatusPresentation.Label(GitChangeKind.Unmerged, true) : Kind(KindOf(kind));

    public const string Conflict = "!";

    /// <summary>The <c>ActivityEventKind</c> of a letter of Git.</summary>
    private static int KindOf(string kind) => kind.Length == 1 ? "AMDRCT".IndexOf(kind[0]) + 1 : 0;

    /// <summary>The net state, and how the file came to be what it is.</summary>
    public static string Change(int net, int sign) => sign > 0 && sign < Signs.Length ? $"{Net(net)}, {Signs[sign].ToLowerInvariant()}" : Net(net);

    public static string Sha(string? sha) => sha is null ? "" : sha.Length > 7 ? sha[..7] : sha;

    public static string Count(int count, string one, string many) => $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? one : many)}";

    public static string State(string state) => state switch
    {
        "Missing" => "Not read yet",
        "Loading" => "Reading",
        "Ready" => "Current",
        "Stale" => "As it was last read",
        "Deferred" => "Waiting for a Git operation",
        "Failed" => "Could not be read",
        _ => state,
    };

    /// <summary>What part of the branch is known; null while nothing is.</summary>
    public static string? Coverage(string? coverage) => coverage switch
    {
        "Complete" => "All commits of the branch",
        "Shallow" => "Shallow clone, older commits can be missing",
        "InParent" => "Everything is in the parent branch already",
        "ParentMissing" => "The parent branch was not found",
        "Detached" => "No branch is checked out",
        "Unborn" => "No commits yet",
        "Deferred" => "A merge or rebase is in progress",
        "Unavailable" => "Not available on this computer",
        _ => coverage,
    };

    /// <summary>Where the branch begins.</summary>
    public static string? Range(BranchActivityRepositoryInfo about) => about.Policy switch
    {
        "ParentBranch" when about.ParentRef is not null => $"Since {about.ParentRef}{(about.IsParentDetected ? ", the default branch" : "")}",
        "RecordedBase" => "Since the start that GrayMoon recorded",
        "PinnedBase" => "Since the pinned start",
        "RecentWindow" => "The most recent commits",
        "MergedIntoParent" when about.ParentRef is not null => $"Merged into {about.ParentRef}",
        _ => null,
    };

    /// <summary>Why the history of a repository is not current or not complete; null when nothing needs a word.</summary>
    public static string? Reason(BranchActivityRepositoryInfo about, BranchActivityMonitoring? monitoring) => about.State switch
    {
        "Failed" => about.Error ?? about.Reason,
        // The manifest has no reason for these two: they are about now and not about the history.
        "Missing" or "Loading" or "Stale" when monitoring is BranchActivityMonitoring.Paused => "GrayMoon is creating or removing these folders. The history is read when that is done.",
        "Stale" when monitoring is BranchActivityMonitoring.WorkerAway => about.Reason ?? "It is read again when the Worker can be used.",
        _ => about.Reason,
    };

    /// <summary>The label that symbols need: only a verified answer is a fact about the commit that was asked for.</summary>
    public static string Freshness(CodeSymbolResult result, string? sha) =>
        result.Freshness is CodeSymbolFreshness.VerifiedForCommit && sha is not null ? $"Verified for {Sha(sha)}" : "Current code";
}
