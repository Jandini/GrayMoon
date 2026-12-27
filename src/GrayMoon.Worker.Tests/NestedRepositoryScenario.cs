using System.Diagnostics;
using System.Security.Cryptography;

namespace GrayMoon.Worker.Tests;

/// <summary>What is left of the <c>.git</c> of a repository inside a Workspace repository.</summary>
public enum BrokenGit
{
    /// <summary>Nothing: the folder is a plain folder.</summary>
    Removed,

    /// <summary>An empty folder.</summary>
    EmptyFolder,

    /// <summary>A worktree file whose target does not exist.</summary>
    DanglingWorktreeFile,

    /// <summary>A folder that holds only <c>HEAD</c>.</summary>
    OnlyHead,

    /// <summary>A complete git folder without <c>HEAD</c>.</summary>
    WithoutHead,

    /// <summary>An empty file.</summary>
    EmptyFile,
}

/// <summary>
/// A Workspace repository (<c>ws</c>) with a repository inside it (<c>ws/nested</c>), each with a bare local remote, for
/// the tests that take the <c>.git</c> of the inner one away and then run a command there. The outer repository holds
/// everything such a command could destroy: an uncommitted edit, a staged file, an untracked file, a commit that is not
/// pushed, a second branch with a commit of its own, and a remote that a push could change.
/// </summary>
/// <remarks>
/// The commands these tests run are meant to climb to the repository above when the code is wrong, so
/// <see cref="Create"/> refuses to run at all when a folder above the scenario is a repository.
/// </remarks>
internal sealed class NestedRepositoryScenario : IDisposable
{
    public const string OuterBranch = "outer-work";
    public const string OuterSecondBranch = "outer-second";
    public const string OuterRemoteBranch = "outer-remote-only";
    public const string OuterTag = "outer-v1.0.0";
    public const string OuterText = "OUTER-UNCOMMITTED";

    private NestedRepositoryScenario(string root)
    {
        Root = root;
    }

    /// <summary>The throwaway folder everything lies in.</summary>
    public string Root { get; }

    /// <summary>The Workspace root; the Workspace is the folder <see cref="WorkspaceName"/> in it.</summary>
    public string WorkspaceRoot => Root;

    public string WorkspaceName => "ws";

    public string RepositoryName => "nested";

    public string Outer => Path.Combine(Root, WorkspaceName);

    public string Nested => Path.Combine(Outer, RepositoryName);

    public string OuterRemote => Path.Combine(Root, "outer-remote.git");

    public string OuterHead { get; private set; } = "";

    public string OuterMain { get; private set; } = "";

    public string OuterSecondHead { get; private set; } = "";

    /// <summary>The scenario with a healthy inner repository.</summary>
    public static NestedRepositoryScenario Create()
    {
        var root = TestDirectory.Create("nested");
        try
        {
            RequireNoRepositoryAbove(root);
            GitTemplateCache.CopyTo("nested-repository", root, Build);
            return Open(root);
        }
        catch
        {
            TestDirectory.Delete(root);
            throw;
        }
    }

    /// <summary>The scenario that already lies in <paramref name="root"/>, in its present state.</summary>
    /// <remarks>Read from the files: a child process that was started with GIT_DIR set cannot ask git.</remarks>
    public static NestedRepositoryScenario Open(string root)
    {
        var heads = Path.Combine(root, "ws", ".git", "refs", "heads");
        return new NestedRepositoryScenario(root)
        {
            OuterHead = File.ReadAllText(Path.Combine(heads, OuterBranch)).Trim(),
            OuterMain = File.ReadAllText(Path.Combine(heads, "main")).Trim(),
            OuterSecondHead = File.ReadAllText(Path.Combine(heads, OuterSecondBranch)).Trim(),
        };
    }

    /// <summary>The scenario with the inner <c>.git</c> in <paramref name="state"/>.</summary>
    public static NestedRepositoryScenario Create(BrokenGit state)
    {
        var scenario = Create();
        scenario.Break(state);
        return scenario;
    }

    /// <summary>Takes the <c>.git</c> of the inner repository away in one of the ways it can go.</summary>
    public void Break(BrokenGit state) => BreakAt(Nested, state);

    public static void BreakAt(string repository, BrokenGit state)
    {
        var git = Path.Combine(repository, ".git");
        if (state == BrokenGit.WithoutHead)
        {
            File.Delete(Path.Combine(git, "HEAD"));
            return;
        }

        TestDirectory.Delete(git);
        if (File.Exists(git))
            File.Delete(git);
        Assert.False(Directory.Exists(git), "The inner .git could not be removed.");
        switch (state)
        {
            case BrokenGit.EmptyFolder:
                Directory.CreateDirectory(git);
                break;
            case BrokenGit.DanglingWorktreeFile:
                File.WriteAllText(git, $"gitdir: {Path.Combine(repository, "..", "..", "gone", "worktrees", "nested").Replace('\\', '/')}\n");
                break;
            case BrokenGit.OnlyHead:
                Directory.CreateDirectory(git);
                File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
                break;
            case BrokenGit.EmptyFile:
                File.WriteAllText(git, "");
                break;
        }
    }

    /// <summary>
    /// Every folder and every file, with its content, of the outer repository (its <c>.git</c> too), of the folder of
    /// the inner one and of the remotes.
    /// </summary>
    public IReadOnlyDictionary<string, string> Snapshot() => Snapshot(Root);

    public static IReadOnlyDictionary<string, string> Snapshot(string root)
    {
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            entries[Relative(root, directory) + "/"] = "folder";
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            entries[Relative(root, file)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        return entries;
    }

    /// <summary>What differs between two snapshots, one entry per line; empty when nothing does.</summary>
    public static string Differences(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
        => string.Join(Environment.NewLine, before.Keys.Union(after.Keys).Order(StringComparer.Ordinal)
            .Where(key => before.GetValueOrDefault(key) != after.GetValueOrDefault(key))
            .Select(key => (before.ContainsKey(key), after.ContainsKey(key)) switch
            {
                (true, true) => "changed  " + key,
                (true, false) => "deleted  " + key,
                _ => "created  " + key,
            }));

    /// <summary>
    /// The names, commits and texts that only the outer repository has. None of them may appear in an answer about the
    /// inner one.
    /// </summary>
    public IReadOnlyList<string> OuterFacts() =>
        [OuterHead, OuterMain, OuterSecondHead, OuterBranch, OuterSecondBranch, OuterRemoteBranch, OuterTag, "outer-remote.git", OuterText];

    /// <summary>A junction on Windows, a symbolic link elsewhere; neither needs special rights.</summary>
    public static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var start = new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("cmd could not be started.");
        process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"mklink /J failed: {error}");
    }

    public static string Git(string workingDirectory, string arguments) => GitConfigTestSupport.Git(workingDirectory, arguments).Trim();

    public void Dispose() => TestDirectory.Delete(Root);

    /// <summary>Stops the test before its first command when a folder above <paramref name="path"/> is a repository.</summary>
    public static void RequireNoRepositoryAbove(string path)
    {
        for (var folder = new DirectoryInfo(path); folder is not null; folder = folder.Parent)
        {
            var git = Path.Combine(folder.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)
                || (File.Exists(Path.Combine(folder.FullName, "HEAD")) && Directory.Exists(Path.Combine(folder.FullName, "objects"))))
            {
                throw new InvalidOperationException($"{folder.FullName} is a repository above the test folder, so a command that climbs could change it.");
            }
        }

        var start = new ProcessStartInfo("git", "rev-parse --git-dir")
        {
            WorkingDirectory = path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git could not be started.");
        var found = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode == 0)
            throw new InvalidOperationException($"Git finds the repository {found.Trim()} from the test folder.");
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static void Build(string root)
    {
        // The template lies in a folder of its own in the temp folder, so the same rule holds for it.
        RequireNoRepositoryAbove(root);

        var outer = Path.Combine(root, "ws");
        var outerRemote = Path.Combine(root, "outer-remote.git");
        BuildRepository(outer, outerRemote, "outer");
        File.WriteAllText(Path.Combine(outer, ".gitignore"), "/nested/\n");
        File.WriteAllText(Path.Combine(outer, "notes.txt"), "committed\n");
        File.WriteAllText(Path.Combine(outer, "staged.txt"), "committed\n");
        Git(outer, "add -A");
        Git(outer, "commit -q -m \"Workspace files\"");
        Git(outer, $"tag {OuterTag}");
        Git(outer, "push -q -u origin main --tags");
        Git(outer, "remote set-head origin main");
        Git(outer, $"push -q origin main:refs/heads/{OuterRemoteBranch}");
        Git(outer, $"checkout -q -b {OuterSecondBranch}");
        File.WriteAllText(Path.Combine(outer, "second.txt"), "only on the second branch\n");
        Git(outer, "add -A");
        Git(outer, "commit -q -m \"Only on the second branch\"");
        Git(outer, $"checkout -q -b {OuterBranch} main");
        Git(outer, $"push -q -u origin {OuterBranch}");
        File.WriteAllText(Path.Combine(outer, "work.txt"), "not pushed\n");
        Git(outer, "add -A");
        Git(outer, "commit -q -m \"Not pushed\"");

        // After the commits: what a discard, a reset or a clean of this repository would destroy.
        File.WriteAllText(Path.Combine(outer, "staged.txt"), "staged\n");
        Git(outer, "add staged.txt");
        File.WriteAllText(Path.Combine(outer, "notes.txt"), OuterText + "\n");
        File.WriteAllText(Path.Combine(outer, "untracked.txt"), "untracked\n");

        var nested = Path.Combine(outer, "nested");
        BuildRepository(nested, Path.Combine(root, "nested-remote.git"), "nested");
        Git(nested, "push -q -u origin main");
        Git(nested, "remote set-head origin main");
        Git(nested, "branch nested-second");
        File.WriteAllText(Path.Combine(nested, "README.md"), "nested edit\n");
        File.WriteAllText(Path.Combine(nested, "new.txt"), "nested untracked\n");
    }

    private static void BuildRepository(string path, string remote, string name)
    {
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(remote);
        Git(remote, "init --bare --initial-branch=main");
        Git(path, "init --initial-branch=main");
        Git(path, "config user.email test@example.com");
        Git(path, "config user.name Test");
        Git(path, "config commit.gpgsign false");
        Git(path, "config core.autocrlf false");
        Git(path, $"remote add origin \"{remote}\"");
        File.WriteAllText(Path.Combine(path, "README.md"), name + "\n");
        Git(path, "add -A");
        Git(path, $"commit -q -m \"First commit of {name}\"");
    }
}
