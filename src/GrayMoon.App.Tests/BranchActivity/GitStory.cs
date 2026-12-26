using System.Diagnostics;
using System.Globalization;
using System.Text;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services.GitChanges;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The files of a commit while a test draws it. Git identities: case sensitive, forward slashes, any character.</summary>
internal sealed class StoryTree(IReadOnlyDictionary<string, (string Mode, string Content)>? from = null)
{
    public const string Regular = "100644";
    public const string Executable = "100755";
    public const string Symlink = "120000";
    public const string Submodule = "160000";

    public SortedDictionary<string, (string Mode, string Content)> Files { get; } =
        from is null ? new(StringComparer.Ordinal) : new(from.ToDictionary(), StringComparer.Ordinal);

    /// <param name="content">The commit id for a submodule.</param>
    public StoryTree Put(string path, string content, string mode = Regular)
    {
        Files[path] = (mode, content);
        return this;
    }

    public StoryTree Delete(string path) => Files.Remove(path) ? this : throw new InvalidOperationException($"{path} is not there.");

    public StoryTree Move(string from, string to)
    {
        Files[to] = Files[from];
        return Delete(from);
    }

    public StoryTree Copy(string from, string to)
    {
        Files[to] = Files[from];
        return this;
    }

    public StoryTree Mode(string path, string mode) => Put(path, Files[path].Content, mode);
}

/// <summary>
/// A real Git repository whose history a test draws commit by commit: merges, dates and paths that a working tree
/// on Windows cannot have included. The commits are collected and written by one <c>git fast-import</c>, so a history
/// costs two processes whatever its size. The test project of the Worker has its own fixtures for this, which need the
/// Worker; here the history is read with the command line and the parser of the Worker, whose source is linked into this project.
/// </summary>
internal sealed class GitStory : IDisposable
{
    private readonly StringBuilder _import = new();
    private readonly List<(string Name, StoryTree Tree)> _commits = [];
    private readonly Dictionary<string, string> _shas = new(StringComparer.Ordinal);
    private long _clock = 1_700_000_000;

    public string Path { get; } = Directory.CreateTempSubdirectory("graymoon-story-").FullName;

    public string this[string name]
    {
        get
        {
            Write();
            return _shas[name];
        }
    }

    /// <summary>A commit on top of the files of its first parent. Without <paramref name="time"/> it is an hour after the one before.</summary>
    public GitStory Commit(string name, Action<StoryTree> change, string[]? parents = null, long? time = null, string author = "Ada")
    {
        parents ??= _commits.Count == 0 ? [] : [_commits[^1].Name];
        var tree = new StoryTree(parents.Length == 0 ? null : TreeOf(parents[0]).Files);
        change(tree);
        time ??= _clock += 3600;

        var mark = _commits.Count + 1;
        var person = $"{author} <{author.ToLowerInvariant()}@example.com> {time.Value.ToString(CultureInfo.InvariantCulture)} +0000";
        _import.Append($"commit refs/heads/{mark}\nmark :{mark}\nauthor {person}\ncommitter {person}\n");
        Data(name);
        for (var i = 0; i < parents.Length; i++)
            _import.Append(i == 0 ? "from" : "merge").Append($" :{MarkOf(parents[i])}\n");
        _import.Append("deleteall\n");
        foreach (var (path, (mode, content)) in tree.Files)
        {
            if (mode == StoryTree.Submodule)
            {
                _import.Append($"M {mode} {content} {Quoted(path)}\n");
                continue;
            }

            _import.Append($"M {mode} inline {Quoted(path)}\n");
            Data(content);
        }

        _import.Append('\n');
        _commits.Add((name, tree));
        return this;
    }

    /// <summary>Everything <paramref name="other"/> changed since <paramref name="since"/> goes on top of <paramref name="first"/>.</summary>
    public GitStory Merge(string name, string first, string other, string since, long? time = null, Action<StoryTree>? alsoChange = null) => Commit(name, tree =>
    {
        var (before, after) = (TreeOf(since).Files, TreeOf(other).Files);
        foreach (var path in before.Keys.Except(after.Keys, StringComparer.Ordinal))
            tree.Files.Remove(path);
        foreach (var (path, file) in after.Where(f => !before.TryGetValue(f.Key, out var old) || old != f.Value))
            tree.Files[path] = file;
        alsoChange?.Invoke(tree);
    }, [first, other], time);

    public StoryTree TreeOf(string name) => _commits.Single(c => c.Name == name).Tree;

    /// <summary>What the Worker answers about the commits that <paramref name="tip"/> has and <paramref name="excluded"/> have not.</summary>
    /// <param name="shallowAt">The commits at which the clone ends. Git itself reads it as such a clone.</param>
    public GitBranchHistory Read(string tip, string[] excluded, params string[] shallowAt)
    {
        var boundary = shallowAt.Select(s => this[s]).ToList();
        var shallowFile = System.IO.Path.Combine(Path, "shallow");
        if (boundary.Count > 0)
            File.WriteAllText(shallowFile, string.Concat(boundary.Select(sha => sha + "\n")));
        var excludedShas = excluded.Select(e => this[e]).Order(StringComparer.Ordinal).ToList();
        var commits = GitHistoryParser.ParseLog(Git(GitHistoryParser.LogArguments(this[tip], excludedShas)));
        File.Delete(shallowFile);
        var listed = commits.Select(c => c.Sha).ToHashSet();
        return new GitBranchHistory
        {
            ShallowBoundaryShas = boundary,
            RangeKey = string.Join('|', [this[tip], .. excludedShas]),
            Coverage = boundary.Count == 0 ? GitHistoryCoverage.Complete : GitHistoryCoverage.Shallow,
            RangePolicy = GitHistoryRangePolicy.ParentBranch,
            BranchName = "feature/x",
            HeadSha = this[tip],
            ExcludedShas = excludedShas,
            IntegrationMergeShas = commits.Where(c => c.Parents.Skip(1).Any(p => !listed.Contains(p))).Select(c => c.Sha).ToList(),
            Commits = commits,
        };
    }

    /// <summary>The timeline of a range, laid out as the history cache stores it, without a database.</summary>
    public (RepositoryTimeline Timeline, BranchHistoryLayout Layout) Timeline(int repositoryId, string name, string tip, params string[] excluded)
    {
        var history = Read(tip, excluded);
        var layout = BranchHistoryLayout.Create(history, history.Commits);
        return (TimelineOf(repositoryId, name, layout), layout);
    }

    public static RepositoryTimeline TimelineOf(int repositoryId, string name, BranchHistoryLayout layout)
    {
        var builder = new RepositoryTimelineBuilder(repositoryId, name, anchorSha: layout.AnchorSha);
        foreach (var side in layout.Commits.Where(c => c.SpineIndex is null))
            builder.AddSideCommit(side.Commit.Sha, side.MergedBySha, side.Flags, side.Commit.Files.Count);
        foreach (var placed in layout.Commits.Where(c => c.SpineIndex > 0).OrderBy(c => c.SpineIndex))
        {
            builder.AddCommit(new TimelineCommit(
                placed.Commit.Sha, placed.Commit.CommittedAt?.UtcDateTime, placed.Commit.AuthorName, placed.Commit.Subject, placed.Flags,
                layout.Commits.Count(c => c.MergedBySha == placed.Commit.Sha)));
            foreach (var file in placed.Commit.Files)
                builder.AddFile(new TimelineFile(file.Kind, file.Path, file.OriginalPath, file.OldMode, file.NewMode, file.OldBlob, file.NewBlob));
        }

        return builder.Build();
    }

    /// <summary>Path to mode and object of every file in a commit, from <c>git ls-tree</c>. Null is the empty tree.</summary>
    public Dictionary<string, string> LsTree(string? sha) => sha is null
        ? []
        : Git("ls-tree", "-r", "-z", "--full-tree", sha).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 2))
            .ToDictionary(p => p[1], p => string.Join(' ', p[0].Split(' ') is var f ? [f[0], f[2]] : f), StringComparer.Ordinal);

    /// <summary>Path to status letter of every path that differs, from <c>git diff --raw --no-renames</c>.</summary>
    public Dictionary<string, char> Diff(string? from, string to)
    {
        var tokens = Git("diff", "--raw", "--no-renames", "--no-abbrev", "--ignore-submodules=none", "-z", from ?? EmptyTree, to, "--").Split('\0');
        var result = new Dictionary<string, char>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < tokens.Length; i += 2)
            result.Add(tokens[i + 1], tokens[i][^1]);
        return result;
    }

    private const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    public string Git(params string[] args) => Run(args, null);

    private int MarkOf(string name) => _commits.FindIndex(c => c.Name == name) + 1 is > 0 and var mark ? mark : throw new InvalidOperationException($"No commit {name}.");

    private void Write()
    {
        if (_import.Length == 0)
            return;
        if (_shas.Count == 0)
        {
            Run(["init", "--bare", "--quiet"], null);
            // Git for Windows refuses or merges names that a folder of Windows cannot hold. Here nothing is checked out.
            Run(["config", "core.ignorecase", "false"], null);
            Run(["config", "core.protectNTFS", "false"], null);
        }

        var marks = System.IO.Path.Combine(Path, "story-marks");
        Run(["fast-import", "--quiet", "--force", $"--import-marks-if-exists={marks}", $"--export-marks={marks}"], _import.ToString());
        _import.Clear();
        foreach (var line in File.ReadAllLines(marks))
        {
            var parts = line.Split(' ');
            _shas[_commits[int.Parse(parts[0][1..], CultureInfo.InvariantCulture) - 1].Name] = parts[1];
        }
    }

    private void Data(string text) => _import.Append($"data {Encoding.UTF8.GetByteCount(text)}\n").Append(text).Append('\n');

    private static string Quoted(string path) =>
        "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

    private string Run(string[] args, string? input)
    {
        var start = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = Path,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        return process.ExitCode == 0 ? output.Result : throw new InvalidOperationException($"git {string.Join(' ', args)}: {error.Result}");
    }

    public void Dispose()
    {
        // Git writes its objects read-only, and Windows does not delete such a file.
        foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Path, recursive: true);
    }
}
