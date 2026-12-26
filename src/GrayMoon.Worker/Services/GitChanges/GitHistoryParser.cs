using System.Globalization;
using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Parses the NUL-delimited output of <c>git log --raw -z</c> and <c>git diff-tree --raw -z</c>. A path can hold every
/// character except NUL, so nothing is split on a line break, and a token is read as a header or a status only where
/// the format puts one: a file called "@" or ":100644" cannot be mistaken for one.
/// </summary>
internal static class GitHistoryParser
{
    private const string CommitMarker = "@";

    /// <summary>The <c>--format</c> of <c>git log</c> that <see cref="ParseLog"/> reads.</summary>
    public const string LogFormat = "%x00" + CommitMarker + "%x00%H%x00%P%x00%an%x00%at%x00%ct%x00%s%x00";

    /// <summary>The <c>git log</c> whose output <see cref="ParseLog"/> reads: the commits that the head has and the excluded ones have not.</summary>
    public static string[] LogArguments(string headSha, IEnumerable<string> excludedShas) =>
    [
        "-c", "i18n.logOutputEncoding=UTF-8", "-c", "log.showSignature=false", "-c", "log.showRoot=true",
        "log", "-z", "--topo-order", "--no-color", $"--format={LogFormat}", "--raw", "--no-abbrev", "-M", "-C",
        "--diff-merges=first-parent", "--ignore-submodules=none", "--end-of-options", headSha, .. excludedShas.Select(sha => "^" + sha), "--",
    ];

    private const int HeaderFields = 6;

    public static List<GitHistoryCommit> ParseLog(string output)
    {
        var tokens = output.Split('\0');
        var commits = new List<GitHistoryCommit>();
        var i = 0;
        while (i < tokens.Length)
        {
            if (tokens[i].Length == 0)
            {
                i++;
                continue;
            }

            if (tokens[i] != CommitMarker || i + HeaderFields >= tokens.Length || !GitRefArgument.IsFullCommitId(tokens[i + 1]))
                throw new GitHistoryFormatException("git log returned output GrayMoon cannot read.");

            var header = i + 1;
            i += HeaderFields + 1;
            commits.Add(new GitHistoryCommit
            {
                Sha = tokens[header],
                Parents = tokens[header + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries),
                AuthorName = Shorten(tokens[header + 2]),
                AuthoredAt = ParseDate(tokens[header + 3]),
                CommittedAt = ParseDate(tokens[header + 4]),
                Subject = Shorten(tokens[header + 5]),
                Files = ParseRaw(tokens, ref i),
            });
        }

        return commits;
    }

    public static List<GitRevisionFileChange> ParseRaw(string output)
    {
        var i = 0;
        var tokens = output.Split('\0');
        var files = ParseRaw(tokens, ref i);
        return i >= tokens.Length ? files : throw new GitHistoryFormatException("git diff returned output GrayMoon cannot read.");
    }

    /// <summary>Reads <c>:oldmode newmode oldid newid status, path[, path]</c> until the next commit or the end.</summary>
    private static List<GitRevisionFileChange> ParseRaw(string[] tokens, ref int i)
    {
        var files = new List<GitRevisionFileChange>();
        while (i < tokens.Length)
        {
            // git log puts a line break in front of the first entry of a commit.
            var entry = tokens[i].TrimStart('\n');
            if (entry.Length == 0)
            {
                i++;
                continue;
            }

            if (entry[0] != ':')
                break;

            var fields = entry[1..].Split(' ');
            if (fields.Length != 5 || fields[4].Length == 0)
                throw new GitHistoryFormatException("git returned a changed file GrayMoon cannot read.");

            var kind = KindOf(fields[4][0]);
            var hasSource = kind is GitChangeKind.Renamed or GitChangeKind.Copied;
            var last = i + (hasSource ? 2 : 1);
            if (last >= tokens.Length || tokens[i + 1].Length == 0 || tokens[last].Length == 0)
                throw new GitHistoryFormatException("git returned a changed file without its path.");

            files.Add(new GitRevisionFileChange
            {
                Kind = kind,
                Path = tokens[last],
                OriginalPath = hasSource ? tokens[i + 1] : null,
                Similarity = hasSource && int.TryParse(fields[4].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var similarity) ? similarity : null,
                OldMode = NullIfAbsent(fields[0]),
                NewMode = NullIfAbsent(fields[1]),
                OldBlob = NullIfAbsent(fields[2]),
                NewBlob = NullIfAbsent(fields[3]),
            });
            i = last + 1;
        }

        return files;
    }

    /// <summary>Git writes the mode and the id of a side that does not exist as zeros.</summary>
    private static string? NullIfAbsent(string field) => field.AsSpan().IndexOfAnyExcept('0') < 0 ? null : field;

    private static GitChangeKind KindOf(char status) => status switch
    {
        'A' => GitChangeKind.Added,
        'M' => GitChangeKind.Modified,
        'D' => GitChangeKind.Deleted,
        'R' => GitChangeKind.Renamed,
        'C' => GitChangeKind.Copied,
        'T' => GitChangeKind.TypeChanged,
        'U' => GitChangeKind.Unmerged,
        _ => throw new GitHistoryFormatException($"git returned the unknown change status '{status}'."),
    };

    /// <summary>
    /// Seconds since 1970. The date in Git's text form would add nothing, and a time zone no computer uses ("+5130" is
    /// in real repositories) would make it unreadable although the moment is known.
    /// </summary>
    private static DateTimeOffset? ParseDate(string value) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds)
        && seconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    /// <summary>
    /// A message without an empty line is one subject of any length, and one of megabytes would not fit in a page.
    /// </summary>
    private static string Shorten(string text)
    {
        if (text.Length <= GitHistoryCommit.MaxTextLength)
            return text;

        var length = GitHistoryCommit.MaxTextLength;
        return text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }
}

internal sealed class GitHistoryFormatException(string message) : Exception(message);
