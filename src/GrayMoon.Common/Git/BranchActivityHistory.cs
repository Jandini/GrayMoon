using System.Globalization;
using System.Text.Json.Serialization;

namespace GrayMoon.Common.Git;

public sealed record BranchActivityObject(string Oid, string Mode);
public sealed record BranchActivityPath(string Path, string Oid, string Mode);
public sealed record BranchActivityChange(string Status, string Path, string? OldPath, BranchActivityObject? Before, BranchActivityObject? After);
public sealed record BranchActivityCommit(string Sha, string? Parent, long Time, string Author, string Subject, BranchActivityChange[] Changes);
public sealed record BranchActivityRepositoryHistory(string Id, string Name, string? Base, string? Tip, string Coverage, BranchActivityPath[] Baseline, BranchActivityCommit[] Commits)
{
    public string? Error { get; init; }
    public string? ParentTip { get; init; }
    public string? Origin { get; init; }
    public int Pending { get; init; }
}

/// <summary>Decodes a NUL-framed, single-parent raw diff stream. The baseline is the touched domain,
/// not an assertion that all unchanged files have been enumerated.</summary>
public static class BranchActivityHistoryParser
{
    public const int MaxCommits = 5000;
    public const int MaxChanges = 150_000;
    public const int MaxOutputCharacters = 32 * 1024 * 1024;
    public static bool IsObjectId(string? value) => value is { Length: 40 or 64 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && value.Any(c => c != '0');

    public static BranchActivityRepositoryHistory Parse(string id, string name, string? baseCommit, string tip, string? output)
    {
        if (string.IsNullOrEmpty(id) || !IsObjectId(tip) || (baseCommit is not null && (!IsObjectId(baseCommit) || baseCommit.Length != tip.Length)))
            throw new ArgumentException("Expected resolved full commit IDs.");
        output ??= string.Empty;
        if (output.Length > MaxOutputCharacters)
            throw new InvalidDataException("History exceeds the batch size.");
        var commits = new List<BranchActivityCommit>();
        var baseline = new Dictionary<string, BranchActivityPath>(StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var seenCommits = new HashSet<string>(StringComparer.Ordinal);
        var expectedParent = baseCommit;
        var changeCount = 0;
        if (output.Length > 0)
        {
            if (output[0] != '\0' || output[^1] != '\0')
                throw new InvalidDataException("Invalid NUL framing.");
            var fields = output.Split('\0');
            var i = 0;
            while (i < fields.Length - 1)
            {
                if (fields[i++] != string.Empty || i + 5 >= fields.Length || commits.Count >= MaxCommits)
                    throw new InvalidDataException("Invalid commit boundary or batch size.");
                var commit = fields[i++];
                var parents = fields[i++].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!IsObjectId(commit) || commit.Length != tip.Length || commit == baseCommit || !seenCommits.Add(commit)
                    || parents.Any(p => !IsObjectId(p) || p.Length != tip.Length))
                    throw new InvalidDataException("Invalid commit or parent ID.");
                var parent = parents.FirstOrDefault();
                if (!string.Equals(parent, expectedParent, StringComparison.Ordinal))
                    throw new InvalidDataException("History is not contiguous from the first-parent base.");
                if (!long.TryParse(fields[i++], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds)
                    || seconds is < -62135596800L or > 253402300799L)
                    throw new InvalidDataException("Invalid committer time.");
                var author = fields[i++];
                var subject = fields[i++];
                var changes = new List<BranchActivityChange>();
                while (i < fields.Length && fields[i].Length > 0)
                {
                    if (++changeCount > MaxChanges)
                        throw new InvalidDataException("Too many changed paths in this batch.");
                    var header = fields[i++].TrimStart('\r', '\n');
                    if (header.Length == 0 || header[0] != ':' || header.StartsWith("::", StringComparison.Ordinal))
                        throw new InvalidDataException("Expected a single-parent raw change.");
                    var parts = header[1..].Split(' ');
                    if (parts.Length != 5 || parts[4].Length == 0)
                        throw new InvalidDataException("Malformed Git raw change.");
                    var status = parts[4][0];
                    if (status is not ('A' or 'M' or 'D' or 'R' or 'C' or 'T'))
                        throw new InvalidDataException("Unsupported Git raw status.");
                    var scored = status is 'R' or 'C';
                    if ((scored || parts[4].Length > 1)
                        && (!int.TryParse(parts[4].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var score) || score is < 0 or > 100))
                        throw new InvalidDataException("Invalid Git similarity score.");
                    if (!scored && status != 'M' && parts[4].Length != 1)
                        throw new InvalidDataException("Unexpected change score.");
                    var before = ReadObject(parts[0], parts[2], tip.Length);
                    var after = ReadObject(parts[1], parts[3], tip.Length);
                    if ((before is null) != (status == 'A') || (after is null) != (status == 'D'))
                        throw new InvalidDataException("Git object presence does not match status.");
                    var source = ReadPath(fields, ref i);
                    var destination = scored ? ReadPath(fields, ref i) : source;
                    if (scored && source == destination)
                        throw new InvalidDataException("Identical rename/copy paths.");
                    changes.Add(new BranchActivityChange(status.ToString(), destination, scored ? source : null, before, after));
                }
                foreach (var change in changes)
                {
                    var source = change.OldPath ?? change.Path;
                    if (change.Before is null || seenPaths.Contains(source)) continue;
                    if (baseCommit is null)
                        throw new InvalidDataException("A path is present before its creation.");
                    var item = new BranchActivityPath(source, change.Before.Oid, change.Before.Mode);
                    if (baseline.TryGetValue(source, out var previous) && previous != item)
                        throw new InvalidDataException("Conflicting baseline identities.");
                    baseline[source] = item;
                }
                foreach (var change in changes)
                {
                    if (change.OldPath is not null) seenPaths.Add(change.OldPath);
                    seenPaths.Add(change.Path);
                }
                commits.Add(new BranchActivityCommit(commit, parent, checked(seconds * 1000), author, subject, changes.ToArray()));
                expectedParent = commit;
                if (i >= fields.Length) throw new InvalidDataException("Missing NUL boundary.");
            }
        }
        if (!string.Equals(expectedParent, tip, StringComparison.Ordinal))
            throw new InvalidDataException("History does not reach the requested tip.");
        return new BranchActivityRepositoryHistory(id, name, baseCommit, tip, "complete",
            baseline.Values.OrderBy(p => p.Path, StringComparer.Ordinal).ToArray(), commits.ToArray());
    }

    private static BranchActivityObject? ReadObject(string mode, string oid, int width)
    {
        if (oid.Length != width) throw new InvalidDataException("Unexpected Git object ID width.");
        if (mode == "000000" && oid.All(c => c == '0')) return null;
        if (mode is not ("100644" or "100755" or "120000" or "160000") || !IsObjectId(oid))
            throw new InvalidDataException("Unsupported Git mode or object ID.");
        return new BranchActivityObject(oid, mode);
    }

    private static string ReadPath(string[] fields, ref int i)
    {
        if (i >= fields.Length - 1) throw new InvalidDataException("Missing Git raw path.");
        var path = fields[i++];
        if (path.Length == 0 || path.Contains('\uFFFD') || path.StartsWith('/') || path.Split('/').Any(p => p is "" or "." or ".."))
            throw new InvalidDataException("Unsupported Git path encoding or shape.");
        return path;
    }
}
