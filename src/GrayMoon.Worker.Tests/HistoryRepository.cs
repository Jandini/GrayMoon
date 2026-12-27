using System.Diagnostics;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using LibGit2Sharp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// A repository whose history a test draws commit by commit. It starts from <see cref="GitScenarios.ClonedRepository"/>
/// (one commit, <c>main</c> pushed to <c>origin.git</c>), and further commits are written as objects, so a test can hold
/// merges, dates and paths that a working tree on Windows cannot, without one git process per commit.
/// </summary>
internal sealed class HistoryRepository : IDisposable
{
    private readonly string _root = TestDirectory.Create("history");
    private readonly Repository _objects;
    private DateTimeOffset _clock = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public HistoryRepository()
    {
        Path = GitScenarios.ClonedRepository(_root, new CommitSpec(), push: true);
        Git("config", "core.autocrlf", "false");
        _objects = new Repository(Path);
        First = _objects.Head.Tip.Sha;

        var commandLine = new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions()));
        Processes = new GitProcessCounter(commandLine);
        Runner = new GitProcessRunner(Processes, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
    }

    public string Root => _root;
    public string Path { get; }
    public string OriginPath => System.IO.Path.Combine(_root, "origin.git");

    /// <summary>The commit of the scenario, on <c>main</c> and <c>origin/main</c>.</summary>
    public string First { get; }

    public GitProcessCounter Processes { get; }
    public GitProcessRunner Runner { get; }
    public RepositoryAccess Access { get; } = new(NullLogger<RepositoryAccess>.Instance);

    public GitRevisionReader Reader(int? pageBudget = null, int? treePage = null, BranchRangeResolver? ranges = null, TimeProvider? time = null)
    {
        var defaults = new GitRevisionReader(Runner, ranges ?? new BranchRangeResolver(Access), Access, time);
        return pageBudget is null && treePage is null
            ? defaults
            : new GitRevisionReader(Runner, ranges ?? new BranchRangeResolver(Access), Access, time)
            {
                PageBudgetBytes = pageBudget ?? defaults.PageBudgetBytes,
                TreePageSize = treePage ?? defaults.TreePageSize,
            };
    }

    /// <summary>A commit that adds one file named after it.</summary>
    public string Commit(string name, params string[] parents) => Commit(name, tree => Put(tree, name + ".txt", name + "\n"), parents);

    /// <summary>A commit on top of the tree of its first parent (of nothing for a root commit). Every commit is a minute later.</summary>
    public string Commit(string subject, Action<TreeDefinition> change, params string[] parents)
    {
        var parentCommits = parents.Select(p => _objects.Lookup<Commit>(p)).ToList();
        var tree = parentCommits.Count == 0 ? new TreeDefinition() : TreeDefinition.From(parentCommits[0].Tree);
        change(tree);
        _clock = _clock.AddMinutes(1);
        var author = new Signature("Ann Author", "ann@example.com", _clock);
        return _objects.ObjectDatabase.CreateCommit(author, author, subject, _objects.ObjectDatabase.CreateTree(tree), parentCommits, prettifyMessage: false).Sha;
    }

    /// <summary>A merge of <paramref name="other"/> into <paramref name="first"/> that brings in every file of the other side.</summary>
    public string Merge(string first, string other) => Commit($"Merge {other[..7]}", tree => AddAll(tree, _objects.Lookup<Commit>(other).Tree), first, other);

    public void Put(TreeDefinition tree, string path, string content, Mode mode = Mode.NonExecutableFile) =>
        Put(tree, path, System.Text.Encoding.UTF8.GetBytes(content), mode);

    public void Put(TreeDefinition tree, string path, byte[] content, Mode mode = Mode.NonExecutableFile) => tree.Add(path, Blob(content), mode);

    public Blob Blob(byte[] content) => _objects.ObjectDatabase.CreateBlob(new MemoryStream(content));

    /// <summary>Creates or moves a branch, <c>origin/name</c> for one of the remote.</summary>
    public void Branch(string name, string sha) =>
        _objects.Refs.Add(name.StartsWith("origin/", StringComparison.Ordinal) ? "refs/remotes/" + name : "refs/heads/" + name, new ObjectId(sha), allowOverwrite: true);

    public void DeleteRef(string canonicalName) => _objects.Refs.Remove(canonicalName);

    /// <summary>Points HEAD at a branch without touching a file: what is on disk plays no part in reading history.</summary>
    public void CheckOut(string branch, string sha)
    {
        Branch(branch, sha);
        Git("symbolic-ref", "HEAD", "refs/heads/" + branch);
    }

    public void Detach(string sha) => Git("update-ref", "--no-deref", "HEAD", sha);

    public string Git(params string[] args) => GitIn(Path, args);

    public static string GitIn(string workingDirectory, params string[] args) => GitIn(workingDirectory, null, args);

    public static string GitIn(string workingDirectory, string? stdin, string[] args)
    {
        var start = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"git {string.Join(' ', args)}: {error.Result}");
    }

    public void Dispose()
    {
        _objects.Dispose();
        TestDirectory.Delete(_root);
    }

    private static void AddAll(TreeDefinition target, Tree source)
    {
        foreach (var entry in source)
        {
            if (entry.TargetType == TreeEntryTargetType.Tree)
                AddAll(target, (Tree)entry.Target);
            else
                target.Add(entry.Path, entry);
        }
    }
}
