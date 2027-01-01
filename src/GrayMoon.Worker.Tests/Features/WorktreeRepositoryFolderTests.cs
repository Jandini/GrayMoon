using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// The worktree of the Workspace repository holds the folders of the other repositories, and its <c>.gitignore</c> lists them,
/// so <c>git worktree remove</c> deletes what is in them without a word. They are checked once more right before git runs.
/// </summary>
public sealed class WorktreeRepositoryFolderTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("repo-folders");
    private readonly GitProcessCounter _git = new(WorktreeTestServices.NewCommandLine());
    private readonly GitWorktreeService _worktrees;
    private readonly RemoveGitWorktreeCommand _remove;
    private readonly string _main;
    private readonly string _worktree;
    private readonly string _api;

    public WorktreeRepositoryFolderTests()
    {
        _worktrees = new WorktreeTestServices(_git).Worktrees;
        _remove = new RemoveGitWorktreeCommand(_worktrees);
        _main = Path.Combine(_root, "ws");
        _worktree = Path.Combine(_root, "features", "ABC-1");
        _api = Path.Combine(_worktree, "Api");
        GitScenarios.CommittedRepository(_main);
        File.WriteAllText(Path.Combine(_main, ".gitignore"), "/Api/\n/Web/\n");
        GitConfigTestSupport.Git(_main, "add .gitignore");
        GitConfigTestSupport.Git(_main, "commit -q -m ignore");
        GitConfigTestSupport.Git(_main, $"worktree add -q -b ABC-1 \"{_worktree}\"");
    }

    public void Dispose() => TestDirectory.Delete(_root);

    /// <summary>The file appears after the App asked, and even after the Worker compared the reviewed changes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_written_after_the_question_keeps_the_worktree(bool force)
    {
        var inspected = await _worktrees.InspectWorktreeAsync(_main, _api, null, null, CancellationToken.None);
        Assert.False(inspected.Exists);
        var fingerprint = await WorkingTreeReview.FingerprintAsync(_worktrees, _main, _worktree);
        var late = Path.Combine(_api, "notes.txt");
        var last = force ? "status" : "worktree list";
        _git.BeforeRun = arguments =>
        {
            if (!arguments.Contains(last, StringComparison.Ordinal))
                return;
            Directory.CreateDirectory(_api);
            File.WriteAllText(late, "work");
        };

        var removed = await RemoveAsync(force, fingerprint, [_api]);

        Assert.True(File.Exists(late), "The file was never written, or it was deleted.");
        Assert.False(removed.Success);
        Assert.Equal("DisconnectedFolder", removed.ErrorCode);
        Assert.Equal("DisconnectedFolder", removed.FailureKind);
        Assert.StartsWith("Api: ", removed.ErrorMessage);
        Assert.Equal("work", File.ReadAllText(late));
        Assert.True(File.Exists(Path.Combine(_worktree, "README.md")));
        Assert.Equal(0, _git.CountOf("worktree remove"));
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("empty")]
    [InlineData("leftover")]
    [InlineData("leftover with its .git file")]
    [InlineData("not named")]
    public async Task A_folder_that_may_go_does_not_stop_the_removal(string state)
    {
        if (state != "gone")
            Directory.CreateDirectory(Path.Combine(_api, "bin"));
        if (state.StartsWith("leftover", StringComparison.Ordinal) || state == "not named")
            File.WriteAllText(Path.Combine(_api, "bin", "open.dll"), "x");
        if (state == "leftover with its .git file")
            File.WriteAllText(Path.Combine(_api, ".git"), "gitdir: " + Path.Combine(_root, "Api", ".git", "worktrees", "Api"));
        if (state.StartsWith("leftover", StringComparison.Ordinal))
            File.WriteAllText(Path.Combine(_api, PendingDeleteMarker.FileName), new PendingDeleteMarker(_api, "Shop", "ABC-1", DateTime.UtcNow).Render());

        var removed = await RemoveAsync(force: false, null, state == "not named" ? null : [_api, Path.Combine(_worktree, "Web")]);

        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.False(Directory.Exists(_worktree));
    }

    /// <summary>
    /// A folder that a person renamed or copied to keep it lies beside its old place, in the worktree of the Workspace repository.
    /// Left there, it stops that removal, and a consent to discard would take it along; so the refusal says to move it out.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_renamed_repository_folder_survives_the_removal_of_the_whole_Feature_when_it_is_moved_out(bool movedOut)
    {
        var apiMain = Path.Combine(_root, "Api");
        GitScenarios.CommittedRepository(apiMain);
        GitConfigTestSupport.Git(apiMain, $"worktree add -q -b ABC-1 \"{_api}\"");
        File.WriteAllText(Path.Combine(_api, "staged.txt"), "s");
        GitConfigTestSupport.Git(_api, "add staged.txt");
        var kept = _api + "-old";
        Directory.Move(_api, kept);
        var request = new RemoveGitWorktreeRequest { MainRepositoryPath = apiMain, WorktreePath = _api };

        var refused = await _remove.ExecuteAsync(request);
        Assert.Equal("WorktreeMoved", refused.ErrorCode);
        Assert.Contains("delete its '.git' file and move it out of the Feature folder", refused.ErrorMessage);

        File.Delete(Path.Combine(kept, ".git"));
        if (movedOut)
        {
            var outside = Path.Combine(_root, "kept", "Api-old");
            Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
            Directory.Move(kept, outside);
            kept = outside;
        }

        var api = await _remove.ExecuteAsync(request);
        Assert.True(api.Success, api.ErrorMessage);
        var workspace = await RemoveAsync(force: false, null, [_api, Path.Combine(_worktree, "Web")]);

        Assert.Equal(movedOut ? null : "UncommittedChanges", workspace.ErrorCode);
        Assert.Equal(movedOut, workspace.Success);
        Assert.Equal(movedOut, !Directory.Exists(_worktree));
        Assert.Equal("s", File.ReadAllText(Path.Combine(kept, "staged.txt")));
        Assert.True(File.Exists(Path.Combine(kept, "README.md")));
    }

    [Theory]
    [InlineData("repository", "NestedRepository")]
    [InlineData("disconnected worktree", "DisconnectedFolder")]
    [InlineData("file", "DisconnectedFolder")]
    public async Task Unknown_content_is_named(string content, string code)
    {
        if (content == "repository")
            GitScenarios.CommittedRepository(_api);
        else if (content == "file")
            File.WriteAllText(_api, "not a folder");
        else
        {
            Directory.CreateDirectory(_api);
            File.WriteAllText(Path.Combine(_api, "Program.cs"), "work");
        }

        // The ignore rule "/Api/" is for a folder, so a file of that name is a change of its own; the force needs its review.
        var fingerprint = await WorkingTreeReview.FingerprintAsync(_worktrees, _main, _worktree);
        var removed = await RemoveAsync(force: true, fingerprint, [Path.Combine(_worktree, "Web"), _api]);

        Assert.False(removed.Success);
        Assert.Equal(code, removed.ErrorCode);
        Assert.Contains("Api", removed.ErrorMessage);
        Assert.True(Path.Exists(_api));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../ABC-10/Api")]
    [InlineData("Api/../../ABC-2")]
    [InlineData(".")]
    [InlineData("relative")]
    [InlineData("")]
    public async Task A_path_outside_the_worktree_is_an_invalid_request(string path)
    {
        var sent = path is "relative" or "" ? path : _worktree + "/" + path;

        var removed = await RemoveAsync(force: false, null, [_api, sent]);

        Assert.False(removed.Success);
        Assert.Equal("InvalidRepositoryFolder", removed.ErrorCode);
        Assert.True(File.Exists(Path.Combine(_worktree, "README.md")));
        Assert.Equal(0, _git.Count);
    }

    /// <summary>
    /// Not in <c>.gitignore</c>, so git lists each as untracked. Roll back was refused for more than the 20 entries that are shown,
    /// and a consent was void as soon as the folders were gone.
    /// </summary>
    [Fact]
    public async Task The_repository_folders_of_the_Feature_are_not_changes_of_its_root()
    {
        var folders = Enumerable.Range(1, 21).Select(i => Path.Combine(_worktree, i == 1 ? "deep/\u00e9 1" : $"Team{i}")).ToList();
        folders.ForEach(f => GitScenarios.CommittedRepository(f));

        var before = await InspectAsync(folders);
        folders.ForEach(TestDirectory.Delete);
        var after = await InspectAsync(folders);

        Assert.Null(before.Error);
        Assert.False(before.IsDirty);
        Assert.Equal(0, before.UntrackedCount);
        Assert.Equal(0, before.Uncommitted!.PathCount);
        Assert.Empty(before.Uncommitted.Entries!);
        Assert.Equal(after.WorkingTreeFingerprint, before.WorkingTreeFingerprint);
        var removed = await RemoveAsync(force: false, null, folders);
        Assert.True(removed.Success, removed.ErrorMessage);
    }

    [Fact]
    public async Task A_consent_to_discard_a_change_of_the_root_holds_when_its_repository_folders_are_gone()
    {
        var folder = Path.Combine(_worktree, "Team");
        GitScenarios.CommittedRepository(folder);
        File.WriteAllText(Path.Combine(_worktree, "notes.md"), "mine");
        var reviewed = await InspectAsync([folder]);
        Assert.True(reviewed.IsDirty);
        Assert.Equal("notes.md", Assert.Single(reviewed.Uncommitted!.Entries!).Path);

        // The other half: while the repository is there, no consent covers it.
        var refused = await RemoveAsync(force: true, reviewed.WorkingTreeFingerprint, [folder]);
        Assert.Equal("NestedRepository", refused.ErrorCode);
        TestDirectory.Delete(folder);

        var removed = await RemoveAsync(force: true, reviewed.WorkingTreeFingerprint, [folder]);

        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.False(Directory.Exists(_worktree));
    }

    [Fact]
    public async Task Only_a_repository_at_exactly_that_path_is_left_out()
    {
        var plain = Path.Combine(_worktree, "Plain");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "notes.md"), "mine");
        GitScenarios.CommittedRepository(Path.Combine(_worktree, "Team"));
        GitScenarios.CommittedRepository(Path.Combine(_worktree, "Team2"));

        var inspected = await InspectAsync([plain, Path.Combine(_worktree, "Team")]);

        Assert.True(inspected.IsDirty);
        Assert.Equal(2, inspected.UntrackedCount);
        Assert.Equal(["Plain/notes.md", "Team2/"], inspected.Uncommitted!.Entries!.Select(e => e.Path));

        // Also without the fingerprint, where git would name the plain folder like a repository.
        var short_ = await InspectAsync([plain, Path.Combine(_worktree, "Team")], fingerprint: false);
        Assert.Equal(2, short_.UntrackedCount);
        Assert.Null(short_.WorkingTreeFingerprint);

        var outside = await InspectAsync([_main]);
        Assert.Contains(_main, outside.Error);
        Assert.Null(outside.IsDirty);
        Assert.Null(outside.WorkingTreeFingerprint);
    }

    private Task<InspectWorktreeResponse> InspectAsync(List<string> folders, bool fingerprint = true)
        => new InspectWorktreeCommand(_worktrees).ExecuteAsync(new InspectWorktreeRequest
        {
            MainRepositoryPath = _main,
            WorktreePath = _worktree,
            IncludeWorkingTreeFingerprint = fingerprint,
            RepositoryFolderPaths = folders,
        });

    private Task<RemoveGitWorktreeResponse> RemoveAsync(bool force, string? fingerprint, List<string>? folders)
        => _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = _main,
            WorktreePath = _worktree,
            Force = force,
            ExpectedHeadSha = GitConfigTestSupport.Git(_main, "rev-parse HEAD").Trim(),
            ExpectedWorkingTreeFingerprint = fingerprint,
            RepositoryFolderPaths = folders,
        });
}
