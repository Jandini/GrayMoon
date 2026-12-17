using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GrayMoon.Common.Ai;

/// <summary>One commit from the metadata scan of a pull request's branch: no stats, no body.</summary>
public sealed record GitCommitMetadata(string Oid, long CommittedAt, int ParentCount, string Subject)
{
    public bool IsMerge => ParentCount > 1;
}

/// <summary>
/// Process-free parser for <c>git log --format=%x1e%H%x1f%ct%x1f%P%x1f%s</c>: one record per commit, newest first as
/// git writes them. A read stopped at its cap may end in a cut record, which is left out.
/// </summary>
public static class GitCommitMetadataParser
{
    public const string Format = "%x1e%H%x1f%ct%x1f%P%x1f%s";

    public static List<GitCommitMetadata> Parse(string? output, bool truncated)
    {
        var commits = new List<GitCommitMetadata>();
        if (string.IsNullOrEmpty(output))
            return commits;

        var records = output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries);
        var count = truncated ? records.Length - 1 : records.Length;
        for (var i = 0; i < count; i++)
        {
            var fields = records[i].TrimEnd('\n', '\r').Split('\x1f');
            if (fields.Length < 4 || fields[0].Trim().Length < 7)
                continue;

            var parents = fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            commits.Add(new GitCommitMetadata(
                fields[0].Trim(),
                long.TryParse(fields[1], out var time) ? time : 0,
                parents,
                string.Join('\x1f', fields.Skip(3)).Trim()));
        }

        return commits;
    }
}

/// <summary>
/// Picks the commits of a long branch that are worth listing, from its whole length instead of only its start and end.
/// The branch is cut into chronological buckets and each bucket gets its share of the slots, filled by subject signal
/// (a subject that names a change outranks "wip" or a fixup); slots a bucket cannot use go to the best remaining commits
/// anywhere. The first and the last commit are always kept. Deterministic: equal input, equal choice.
/// </summary>
public static partial class CommitCandidateSelector
{
    private const int MaxBuckets = 16;

    [GeneratedRegex(
        @"\b(add|adds|added|remove|removes|removed|delete|deletes|deleted|drop|drops|migrat\w*|break\w*|deprecat\w*|rename\w*|security|vulnerab\w*|api|schema|config\w*|replace\w*|introduc\w*|support\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChangeWords();

    /// <summary>Indexes into <paramref name="subjectsOldestFirst"/> to list, ascending. All of them when they fit.</summary>
    public static IReadOnlyList<int> Select(IReadOnlyList<string> subjectsOldestFirst, int cap)
    {
        var n = subjectsOldestFirst.Count;
        if (n == 0 || cap <= 0)
            return [];
        if (n <= cap)
            return Enumerable.Range(0, n).ToList();
        if (cap == 1)
            return [n - 1];

        var signal = subjectsOldestFirst.Select(Signal).ToArray();
        var chosen = new SortedSet<int> { 0, n - 1 };
        var slots = cap - chosen.Count;
        var inner = n - 2;
        var buckets = Math.Clamp(slots / 4, 1, MaxBuckets);
        var perBucket = slots / buckets;
        for (var b = 0; b < buckets && perBucket > 0; b++)
        {
            var from = 1 + (int)((long)inner * b / buckets);
            var to = 1 + (int)((long)inner * (b + 1) / buckets);
            foreach (var i in Enumerable.Range(from, to - from).OrderByDescending(i => signal[i]).ThenBy(i => i).Take(perBucket))
                chosen.Add(i);
        }

        foreach (var i in Enumerable.Range(1, inner).Where(i => !chosen.Contains(i)).OrderByDescending(i => signal[i]).ThenBy(i => i))
        {
            if (chosen.Count >= cap)
                break;
            chosen.Add(i);
        }

        return chosen.ToList();
    }

    /// <summary>How much a subject says about the change. Heuristic only: it orders candidates, it proves nothing.</summary>
    public static double Signal(string subject)
    {
        var trimmed = subject.Trim();
        if (trimmed.StartsWith("fixup! ", StringComparison.Ordinal) || trimmed.StartsWith("squash! ", StringComparison.Ordinal)
            || trimmed.StartsWith("amend! ", StringComparison.Ordinal))
            return 0.1;
        if (CommitHistoryCondenser.IsLowSignalSubject(trimmed))
            return 0.2;
        if (trimmed.StartsWith("Revert \"", StringComparison.Ordinal))
            return 0.6;

        var score = 1.0 + Math.Min(trimmed.Length, 72) / 72.0 * 0.5;
        if (ChangeWords().IsMatch(trimmed))
            score += 0.75;
        return score;
    }
}

/// <summary>
/// A stable identity for evidence text: the first 128 bits of SHA-256 of the text with Windows line endings normalized
/// and trailing newlines ignored (a diff section read last carries one more than the same section read elsewhere).
/// Used to recognize equal patches; it is internal and never shown, so it cannot be used to confirm a guessed secret.
/// </summary>
public static class EvidenceFingerprint
{
    public static string Of(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'))))[..32];
}
