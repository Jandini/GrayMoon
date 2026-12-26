using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GrayMoon.Worker.Services;

/// <summary>
/// The uncommitted state of a worktree as one value, so a forced removal can tell whether it still discards what was
/// reviewed. SHA-256 over the raw entries of <c>git status --porcelain=v2 -z --untracked-files=all</c>, sorted by path and
/// without the branch headers. An entry already names the staged content by its object id; the working tree side has no
/// such id, so for every entry whose working tree differs from the index, and for every untracked file, the length and
/// the last write time are added. File contents are not read. Ignored files are not part of it.
/// </summary>
internal static class WorkingTreeFingerprint
{
    /// <summary>Hashed first, so a later change of the format can never equal a value of this one.</summary>
    private const string Format = "graymoon-working-tree-1";

    /// <summary>What a decoder puts in place of bytes that are not UTF-8; the real name of such a file is lost.</summary>
    private const char LostCharacter = '\ufffd';

    /// <summary>
    /// The fingerprint of the worktree at <paramref name="worktreePath"/> from its status output, or null with the
    /// reason. A clean worktree has a fingerprint too: null always means that the state is not known. With it come the entries
    /// it was made of, by path. A repository at exactly one of <paramref name="leftOut"/> (as git names it, <c>path/</c>) is no part of it.
    /// </summary>
    internal static (string? Value, string? Error, IReadOnlyList<Entry>? Entries) Compute(
        string worktreePath, string? statusOutput, IReadOnlySet<string>? leftOut = null)
    {
        try
        {
            // Without its own .git entry git answers for a repository in a folder above, which says nothing about this one.
            var dotGit = Path.Combine(worktreePath, ".git");
            if (!File.Exists(dotGit) && !Directory.Exists(dotGit))
                return (null, "The folder has no .git entry of its own.", null);

            var entries = Parse(statusOutput ?? "");
            if (leftOut is not null)
                entries.RemoveAll(e => e.Raw[0] == '?' && leftOut.Contains(e.Path));
            entries.Sort(static (a, b) =>
            {
                var byPath = string.CompareOrdinal(a.Path, b.Path);
                return byPath != 0 ? byPath : string.CompareOrdinal(a.Raw, b.Raw);
            });

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Append(hash, Format);
            var reader = new FileStateReader(worktreePath);
            foreach (var entry in entries)
            {
                Append(hash, entry.Raw);
                Append(hash, entry.WorkingTree switch
                {
                    WorkingTreeSide.SameAsIndex => "",
                    WorkingTreeSide.Deleted => FileStateReader.Missing,
                    _ => reader.Read(entry.Path),
                });
            }

            return (Convert.ToHexStringLower(hash.GetHashAndReset()), null, entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or NotSupportedException)
        {
            return (null, $"The uncommitted changes could not be read completely. {ex.Message}", null);
        }
    }

    internal enum WorkingTreeSide
    {
        SameAsIndex,
        Deleted,
        Differs,
    }

    /// <param name="Raw">The record of git; for a rename or copy followed by a NUL and the old path.</param>
    internal readonly record struct Entry(string Path, string Raw, WorkingTreeSide WorkingTree);

    /// <summary>The entries of the status output. An output that is cut off or has an unknown record is an error, never a shorter list.</summary>
    private static List<Entry> Parse(string output)
    {
        var entries = new List<Entry>();
        // Git prints this header first, also for a clean tree. Without it the output was lost, whatever the exit code said.
        if (!output.StartsWith("# branch.oid ", StringComparison.Ordinal))
            throw new FormatException("The status output is empty or has no beginning.");

        var records = output.Split('\0');
        if (records[^1].Length > 0)
            throw new FormatException("The status output is not complete.");

        for (var i = 0; i < records.Length - 1; i++)
        {
            var record = records[i];
            if (record.Length == 0)
                throw new FormatException("The status output has an empty record.");

            switch (record[0])
            {
                case '#':
                    break;

                case '?':
                    entries.Add(new Entry(Field(record, 2), record, WorkingTreeSide.Differs));
                    break;

                case '1':
                    entries.Add(new Entry(Field(record, 9), record, SideOf(record)));
                    break;

                case '2':
                    // The old path of a rename or copy is a record of its own.
                    if (i + 1 >= records.Length - 1)
                        throw new FormatException("The status output is not complete.");
                    entries.Add(new Entry(Field(record, 10), record + "\0" + records[++i], SideOf(record)));
                    break;

                case 'u':
                    entries.Add(new Entry(Field(record, 11), record, WorkingTreeSide.Differs));
                    break;

                default:
                    throw new FormatException("The status output has an unknown record.");
            }
        }

        return entries;
    }

    /// <summary>The path: the last of <paramref name="count"/> fields, which may itself contain spaces.</summary>
    private static string Field(string record, int count)
    {
        var fields = record.Split(' ', count);
        return fields.Length == count && fields[^1].Length > 0
            ? fields[^1]
            : throw new FormatException("The status output has an incomplete record.");
    }

    /// <summary>The second letter of <c>XY</c> in <c>1 XY ...</c> compares the working tree with the index.</summary>
    private static WorkingTreeSide SideOf(string record) => record[3] switch
    {
        '.' => WorkingTreeSide.SameAsIndex,
        'D' => WorkingTreeSide.Deleted,
        _ => WorkingTreeSide.Differs,
    };

    private static void Append(IncrementalHash hash, string text)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(text));
        hash.AppendData([0]);
    }

    /// <summary>
    /// Length and last write time of the files of one worktree. A link or junction is described by its own data: git
    /// lists files behind a junction as untracked, but the removal deletes the junction and not what it points at.
    /// </summary>
    private sealed class FileStateReader(string worktreePath)
    {
        internal const string Missing = "missing";

        private const FileAttributes NotFound = (FileAttributes)(-1);

        private readonly string _root = ExactPath(worktreePath);

        /// <summary>For each folder that was looked at, the link it lies behind (or is), or null.</summary>
        private readonly Dictionary<string, FileSystemInfo?> _links = new(StringComparer.Ordinal);

        internal string Read(string relativePath)
        {
            var trimmed = relativePath.TrimEnd('/');
            var slash = trimmed.LastIndexOf('/');
            if (slash > 0 && LinkOf(trimmed[..slash]) is { } link)
                return Describe("behind-link", null, link);

            var info = new FileInfo(FullPath(trimmed));
            if (info.Attributes == NotFound)
            {
                return relativePath.Contains(LostCharacter)
                    ? throw new IOException("A file name is not valid UTF-8.")
                    : Missing;
            }

            // An untracked repository or a changed submodule is one entry for its folder.
            if (info.Attributes.HasFlag(FileAttributes.Directory))
                return Describe("folder", null, info);

            try
            {
                return Describe("file", info.Length, info);
            }
            catch (FileNotFoundException)
            {
                return Missing;
            }
        }

        private FileSystemInfo? LinkOf(string folder)
        {
            if (_links.TryGetValue(folder, out var known))
                return known;

            var slash = folder.LastIndexOf('/');
            var link = slash > 0 ? LinkOf(folder[..slash]) : null;
            if (link is null)
            {
                // The attribute alone is not enough: folders a cloud drive manages carry it and are ordinary folders.
                var info = new DirectoryInfo(FullPath(folder));
                if (info.Attributes != NotFound && info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null)
                    link = info;
            }

            _links[folder] = link;
            return link;
        }

        private string FullPath(string relativePath)
            => Path.Join(_root, OperatingSystem.IsWindows() ? relativePath.Replace('/', '\\') : relativePath);

        /// <summary>
        /// On Windows the form that is used as it is, so a path over 260 characters works and a name that ends in a
        /// space or a dot is not shortened to another one.
        /// </summary>
        private static string ExactPath(string path)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!OperatingSystem.IsWindows() || full.StartsWith(@"\\?\", StringComparison.Ordinal))
                return full;

            return full.StartsWith(@"\\", StringComparison.Ordinal) ? string.Concat(@"\\?\UNC\", full.AsSpan(2)) : @"\\?\" + full;
        }

        private static string Describe(string kind, long? length, FileSystemInfo info)
            => string.Create(CultureInfo.InvariantCulture, $"{kind} {length} {info.LastWriteTimeUtc.Ticks}");
    }
}
