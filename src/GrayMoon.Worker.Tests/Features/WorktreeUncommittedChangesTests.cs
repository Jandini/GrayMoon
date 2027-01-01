using System.Text.Json;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// What the inspection names as lost by a discard. Before, Remove Feature asked for the consent with "Has uncommitted changes"
/// alone, and a folder that a person wanted to keep went with it unseen.
/// </summary>
public sealed class WorktreeUncommittedChangesTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("uncommitted");
    private readonly GitProcessCounter _git = new(WorktreeTestServices.NewCommandLine());
    private readonly GitWorktreeService _worktrees;
    private readonly string _main;
    private readonly string _worktree;

    public WorktreeUncommittedChangesTests()
    {
        _worktrees = new WorktreeTestServices(_git).Worktrees;
        _main = Path.Combine(_root, "main");
        _worktree = Path.Combine(_root, "features", "ABC-1", "main");
        GitScenarios.CommittedRepository(_main);
        foreach (var name in new[] { "changed.txt", "deleted.txt", "old name.txt", "src/tracked.cs" })
            Write(_main, name, $"line one of {name}\nline two of {name}\nline three of {name}\n");
        Write(_main, ".gitignore", "*.log\n");
        GitConfigTestSupport.Git(_main, "add .");
        GitConfigTestSupport.Git(_main, "commit -q -m files");
        GitConfigTestSupport.Git(_main, $"worktree add -q -b ABC-1 \"{_worktree}\"");
    }

    public void Dispose() => TestDirectory.Delete(_root);

    [Fact]
    public async Task What_exists_nowhere_else_comes_first_and_folders_are_one_entry()
    {
        for (var i = 0; i < 14; i++)
            Write(_worktree, $"notes/{(i < 7 ? "" : "deep/")}{i}.md", "note");
        Write(_worktree, "notes/ignored.log", "log");
        Write(_worktree, "src/new.cs", "new");
        Write(_worktree, "single/only.txt", "one");
        GitScenarios.CommittedRepository(Path.Combine(_worktree, "notes", "lib"));
        Write(_worktree, "added.txt", "added");
        GitConfigTestSupport.Git(_worktree, "add added.txt");
        Write(_worktree, "changed.txt", "changed");
        File.Delete(Path.Combine(_worktree, "deleted.txt"));
        GitConfigTestSupport.Git(_worktree, "mv \"old name.txt\" \"new name.txt\"");

        var uncommitted = await InspectAsync();

        Assert.NotNull(uncommitted);
        Assert.Equal(
            [
                "notes/ untrackedFolder 14",
                "notes/lib/ nestedRepository 1",
                "single/only.txt untracked 1",
                "src/new.cs untracked 1",
                "added.txt added 1",
                "changed.txt modified 1",
                "deleted.txt deleted 1",
                "new name.txt renamed 1 from old name.txt",
            ],
            uncommitted.Entries.Select(Text));
        Assert.Equal(uncommitted.PathCount, uncommitted.Entries.Sum(e => e.FileCount));
    }

    [Fact]
    public async Task A_conflict_is_named()
    {
        Write(_main, "changed.txt", "main");
        GitConfigTestSupport.Git(_main, "commit -q -am main");
        Write(_worktree, "changed.txt", "feature");
        GitConfigTestSupport.Git(_worktree, "commit -q -am feature");
        GitConfigTestSupport.Git(_worktree, "merge main", allowFailure: true);

        Assert.Equal(["changed.txt conflicted 1"], (await InspectAsync())!.Entries.Select(Text));
    }

    [Fact]
    public async Task Only_the_first_entries_are_listed_and_all_are_counted()
    {
        for (var i = 0; i < 25; i++)
            Write(_worktree, $"src/{i:00}.cs", "new");
        Write(_worktree, "changed.txt", "changed");

        var uncommitted = await InspectAsync();

        Assert.Equal(26, uncommitted!.PathCount);
        Assert.Equal(20, uncommitted.Entries.Count);
        Assert.Equal("src/19.cs", uncommitted.Entries[^1].Path);
    }

    [Fact]
    public async Task A_clean_worktree_has_no_entries_and_an_unknown_state_has_no_answer()
    {
        var clean = await InspectAsync();
        Assert.Equal(0, clean!.PathCount);
        Assert.Empty(clean.Entries);

        Assert.Null(await InspectAsync(includeFingerprint: false));
        File.Delete(Path.Combine(_worktree, ".git"));
        Assert.Null(await InspectAsync());
    }

    /// <summary>A second reading could name another state than the fingerprint stands for.</summary>
    [Fact]
    public async Task Fingerprint_and_entries_come_from_one_status()
    {
        Write(_worktree, "notes/a.md", "a");
        _git.Clear();
        await InspectAsync();
        Assert.Equal(1, _git.CountOf("status"));
        Assert.Equal(1, _git.CountOf("ls-files"));

        // Which folders have tracked files is only asked when a new file lies in a folder.
        TestDirectory.Delete(Path.Combine(_worktree, "notes"));
        Write(_worktree, "changed.txt", "changed");
        _git.Clear();
        await InspectAsync();
        Assert.Equal(0, _git.CountOf("ls-files"));
    }

    [Fact]
    public async Task A_renamed_file_that_was_also_edited_is_one_entry()
    {
        GitConfigTestSupport.Git(_worktree, "mv changed.txt moved.txt");
        File.AppendAllText(Path.Combine(_worktree, "moved.txt"), "line four\n");

        var uncommitted = await InspectAsync();

        Assert.Equal(1, uncommitted!.PathCount);
        Assert.Equal(["moved.txt renamed 1 from changed.txt"], uncommitted.Entries.Select(Text));
    }

    [Fact]
    public async Task A_changed_submodule_is_one_modified_entry()
    {
        var library = Path.Combine(_root, "library");
        GitScenarios.CommittedRepository(library);
        GitConfigTestSupport.Git(_worktree, $"-c protocol.file.allow=always submodule add -q \"{library}\" lib");
        GitConfigTestSupport.Git(_worktree, "commit -q -m submodule");
        Write(_worktree, "lib/README.md", "changed inside");
        Write(_worktree, "lib/new.txt", "new inside");

        var uncommitted = await InspectAsync();

        Assert.Equal(1, uncommitted!.PathCount);
        Assert.Equal(["lib modified 1"], uncommitted.Entries.Select(Text));
    }

    /// <summary>Without the folders the list could call new files in an old folder a new folder, so there is none.</summary>
    [Fact]
    public async Task A_failed_listing_leaves_the_fingerprint_and_says_that_the_list_is_missing()
    {
        Write(_worktree, "notes/a.md", "a");
        var index = Path.Combine(GitDirectoryLocator.TryReadGitDirFromWorkTree(_worktree)!, "index");
        _git.BeforeRun = arguments =>
        {
            if (arguments.Contains("ls-files", StringComparison.Ordinal))
                File.WriteAllText(index, "damaged");
        };

        var response = await RespondAsync(includeFingerprint: true);

        Assert.NotNull(response.WorkingTreeFingerprint);
        Assert.Null(response.Uncommitted);
        Assert.StartsWith("The uncommitted changes could not be listed.", response.Error);
        Assert.Equal(1, response.UntrackedCount);
    }

    [Fact]
    public void Names_are_safe_to_show()
    {
        // Not through a real folder: Windows has no files with such names.
        string[] names = ["a\nb\t\u0007.txt", "caf\u00e9 \ud83d\ude80.txt", "cod\u202egnp.exe"];
        var entries = names.Select(n => new WorkingTreeFingerprint.Entry(n, $"? {n}", WorkingTreeFingerprint.WorkingTreeSide.Differs)).ToList();

        var shown = UncommittedChangeReader.Read(entries, new HashSet<string>()).Entries.Select(e => e.Path);

        Assert.Equal([@"a\u000ab\u0009\u0007.txt", "caf\u00e9 \ud83d\ude80.txt", @"cod\u202egnp.exe"], shown);
    }

    [Fact]
    public void The_json_has_the_agreed_names_and_an_older_answer_is_not_known()
    {
        var json = JsonSerializer.Serialize(
            new InspectWorktreeResponse
            {
                Uncommitted = new UncommittedChangesResponse { PathCount = 3, Entries = [new() { Path = "n/", Kind = "untrackedFolder", FileCount = 3 }] },
            },
            WorkerJsonOptions.SerializerOptions);

        using var parsed = JsonDocument.Parse(json);
        var uncommitted = parsed.RootElement.GetProperty("uncommitted");
        Assert.Equal(3, uncommitted.GetProperty("pathCount").GetInt32());
        var entry = uncommitted.GetProperty("entries")[0];
        Assert.Equal("n/", entry.GetProperty("path").GetString());
        Assert.Equal("untrackedFolder", entry.GetProperty("kind").GetString());
        Assert.Equal(3, entry.GetProperty("fileCount").GetInt32());

        Assert.Null(JsonSerializer.Deserialize<InspectWorktreeResponse>("""{"isRegistered":true,"exists":true}""", WorkerJsonOptions.SerializerOptions)!.Uncommitted);
    }

    private static string Text(UncommittedChangeResponse e) => $"{e.Path} {e.Kind} {e.FileCount}" + (e.OldPath is null ? "" : $" from {e.OldPath}");

    private static void Write(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task<UncommittedChangesResponse?> InspectAsync(bool includeFingerprint = true) => (await RespondAsync(includeFingerprint)).Uncommitted;

    private Task<InspectWorktreeResponse> RespondAsync(bool includeFingerprint)
        => new InspectWorktreeCommand(_worktrees).ExecuteAsync(new InspectWorktreeRequest
        {
            MainRepositoryPath = _main, WorktreePath = _worktree, IncludeWorkingTreeFingerprint = includeFingerprint,
        });
}
