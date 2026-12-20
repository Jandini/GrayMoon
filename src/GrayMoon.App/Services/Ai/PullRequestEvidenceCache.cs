using System.Text.Json;
using GrayMoon.Common.Ai;

namespace GrayMoon.App.Services.Ai;

/// <summary>
/// Enriched pull request evidence of one repository, kept in memory so a second generation (or an agent overview) of the
/// same comparison reads nothing but the refs. The key names the comparison (Workspace, context, repository, source and
/// target branch) and the entry names the immutable commits it was read between: the Worker's discovery answers
/// "unchanged" only when both commits are still the same, so an entry is never used for a moved branch. Entries are
/// redacted copies, never the Worker's answer itself, and are never written to disk. Bounded by count and by age.
/// </summary>
public sealed class PullRequestEvidenceCache(TimeProvider timeProvider)
{
    /// <summary>Bumped when the shape or the meaning of cached evidence changes, so an older entry is never read.</summary>
    public const int SchemaVersion = 1;

    public const int MaxEntries = 512;
    public static readonly TimeSpan TimeToLive = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public sealed record Entry(string HeadOid, string BaseOid, RepositoryGitEvidence Evidence, int RedactedLines, DateTimeOffset StoredAt)
    {
        public DateTimeOffset LastUsed { get; set; } = StoredAt;
    }

    public static string Key(int workspaceId, string contextId, int repositoryId, string headBranch, string baseBranch) =>
        $"{SchemaVersion}\u001f{workspaceId}\u001f{contextId}\u001f{repositoryId}\u001f{headBranch}\u001f{baseBranch}";

    public Entry? Get(string key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
                return null;
            var now = timeProvider.GetUtcNow();
            if (now - entry.StoredAt > TimeToLive)
            {
                _entries.Remove(key);
                return null;
            }

            entry.LastUsed = now;
            return entry;
        }
    }

    /// <summary>Stores a redacted copy of <paramref name="evidence"/> and returns it with the number of lines redacted.</summary>
    public Entry Store(string key, RepositoryGitEvidence evidence)
    {
        var copy = Redacted(evidence, out var redacted);
        var entry = new Entry(evidence.HeadOid ?? string.Empty, evidence.BaseOid ?? string.Empty, copy, redacted, timeProvider.GetUtcNow());
        lock (_gate)
        {
            _entries[key] = entry;
            if (_entries.Count > MaxEntries)
            {
                foreach (var old in _entries.OrderBy(e => e.Value.LastUsed).Take(_entries.Count - MaxEntries).Select(e => e.Key).ToList())
                    _entries.Remove(old);
            }
        }

        return entry;
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>
    /// A deep copy with every patch and commit subject redacted. Patch identities were computed by the Worker before
    /// redaction and stay as they are.
    /// </summary>
    internal static RepositoryGitEvidence Redacted(RepositoryGitEvidence evidence, out int redactedLines)
    {
        var copy = JsonSerializer.Deserialize<RepositoryGitEvidence>(JsonSerializer.Serialize(evidence))!;
        var lines = 0;
        foreach (var file in copy.Files.Where(f => f.Patch is not null))
        {
            file.Patch = EvidenceRedactor.Redact(file.Patch!, out var count);
            lines += count;
        }

        foreach (var commit in copy.Commits.Concat(copy.DependencyCommits))
        {
            commit.Subject = EvidenceRedactor.Redact(commit.Subject, out var count);
            lines += count;
        }

        redactedLines = lines;
        return copy;
    }
}
