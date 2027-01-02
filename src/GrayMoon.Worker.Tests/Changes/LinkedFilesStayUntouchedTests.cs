using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// Git for Windows takes a junction for a plain folder: it deletes, overwrites and stages the files that it leads to. Whatever a
/// person discards, stages or commits here, the folder outside of the repository is the same afterwards, to the byte and the time.
/// On Linux Git takes a link for a link, and nothing is refused.
/// </summary>
[Trait("Category", "Slow")]
public sealed class LinkedFilesStayUntouchedTests : IDisposable
{
    private const string Reason = "leaves the repository through a link";
    private static readonly DateTime Earlier = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Directory.CreateTempSubdirectory("gm-links-").FullName;
    private readonly string _outside;
    private readonly TempGitRepositoryFixture _repo;
    private readonly WorktreeTestServices _services = new();
    private readonly List<string> _links = [];

    public LinkedFilesStayUntouchedTests()
    {
        _outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        _repo = new TempGitRepositoryFixture(Path.Combine(_root, "ws", "repo"));
        _repo.WriteFile("a.txt", "a\n");
        _repo.WriteFile("src/s.txt", "s\n");
        _repo.WriteFile("lib/x.txt", "ours\n");
        _repo.WriteFile("lib/gone.txt", "ours too\n");
        CommitAll("base");
        WriteOutside("x.txt", "theirs\n");
        WriteOutside("sub/y.txt", "theirs too\n");
    }

    public void Dispose()
    {
        // Each one as a link: a recursive delete must not get to what it leads to.
        foreach (var link in _links.Where(IsLink))
        {
            if (OperatingSystem.IsWindows())
                Directory.Delete(link);
            else
                File.Delete(link);
        }

        _repo.Dispose();
        TestDirectory.Delete(_root);
    }

    private string InRepo(string name) => Path.Combine(_repo.RepositoryPath, name);

    private static bool IsLink(string path) =>
        new FileInfo(path).Attributes is var attributes && attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReparsePoint);

    private void WriteOutside(string path, string content)
    {
        var file = Path.Combine(_outside, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        File.SetLastWriteTimeUtc(file, Earlier);
    }

    /// <summary>Every file and folder of the folder outside, with its content and its time.</summary>
    private string Outside() => string.Join("\n", Directory.EnumerateFileSystemEntries(_outside, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(e => Path.GetRelativePath(_outside, e) + (Directory.Exists(e) ? "/" : $" {Convert.ToHexString(File.ReadAllBytes(e))} {File.GetLastWriteTimeUtc(e).Ticks}")));

    private string Index() => _repo.RunGit("ls-files", "-s").Stdout + _repo.RunGit("rev-parse", "HEAD").Stdout;

    private void CommitAll(string message)
    {
        Assert.Equal(0, _repo.RunGit("add", "--all").ExitCode);
        Assert.Equal(0, _repo.RunGit("commit", "-q", "-m", message).ExitCode);
    }

    private async Task LinkAsync(string link, string target)
    {
        // mklink takes a slash for a switch.
        (link, target) = (Path.GetFullPath(link), Path.GetFullPath(target));
        if (OperatingSystem.IsWindows())
            Assert.Equal(0, (await WorktreeTestServices.NewCommandLine().RunAsync("cmd", ["/c", "mklink", "/J", link, target])).ExitCode);
        else
            Directory.CreateSymbolicLink(link, target);
        _links.Add(link);
    }

    /// <summary><c>lib</c> of the last commit is a link now.</summary>
    private Task ReplaceFolderAsync()
    {
        Directory.Delete(InRepo("lib"), recursive: true);
        return LinkAsync(InRepo("lib"), _outside);
    }

    private GitCliRepositoryGitChangesService Changes() => new(
        _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: _services.Access);

    private GitService Git() => new(
        Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, _services.Runner, _services.Reader, new LibGit2SharpGitIgnoreService());

    private static GitStageOperationRequest All => new(GitChangeOperationScope.Repository, []);

    private static GitStageOperationRequest Paths(string[] paths) =>
        paths.Length == 0 ? All : new(GitChangeOperationScope.ExplicitPaths, paths);

    /// <summary>What a discard names: files by themselves, or folders with everything below them.</summary>
    private static GitStageOperationRequest Discarded(string[] paths) =>
        paths.Length == 0 ? All : new(paths.All(Path.HasExtension) ? GitChangeOperationScope.ExplicitPaths : GitChangeOperationScope.Folder, paths);

    private static void AssertRefused(bool success, string? message, string path, string nothing)
    {
        Assert.False(success);
        Assert.Contains(path, message, StringComparison.Ordinal);
        Assert.Contains(Reason, message, StringComparison.Ordinal);
        Assert.Contains(nothing, message, StringComparison.Ordinal);
        Assert.Contains("Remove the link", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("lib/x.txt", "lib/x.txt")]
    [InlineData("lib/gone.txt", "lib/gone.txt")]
    [InlineData("lib/sub/y.txt", "lib/sub/y.txt")]
    [InlineData("lib/", "lib")]
    [InlineData("lib/", "a.txt", "lib")]
    [InlineData("lib/")]
    public async Task Discard_below_a_link_that_replaced_a_folder_is_refused_before_anything_changes(string named, params string[] paths)
    {
        await ReplaceFolderAsync();
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("new.txt", "new\n");
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Discarded(paths), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(result.Success, result.ErrorMessage, named, "Nothing was discarded.");
        Assert.True(IsLink(InRepo("lib")));
        Assert.Equal(("changed\n", "new\n"), (_repo.ReadFile("a.txt"), _repo.ReadFile("new.txt")));
    }

    [Theory]
    [InlineData("src/link", "src/link/x.txt")]
    [InlineData("src/link", "src")]
    [InlineData("deep/er/link", "deep/er/link/sub/y.txt")]
    [InlineData("deep/er/link", "deep")]
    public async Task Discard_of_a_file_or_folder_below_an_untracked_link_is_refused(string link, params string[] paths)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(InRepo(link))!);
        await LinkAsync(InRepo(link), _outside);
        _repo.WriteFile("src/s.txt", "changed\n");
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Discarded(paths), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(result.Success, result.ErrorMessage, link + "/", "Nothing was discarded.");
        Assert.True(IsLink(InRepo(link)));
        Assert.Equal("changed\n", _repo.ReadFile("src/s.txt"));
    }

    /// <summary>
    /// Git clean removes such a link by itself, but not when it would leave something in the folder, as an ignored file. Then it goes
    /// into the folder and deletes the rest one by one.
    /// </summary>
    [Theory]
    [InlineData("nothing special")]
    [InlineData("ignored file")]
    [InlineData("repository")]
    public async Task Discard_of_everything_removes_an_untracked_link_and_leaves_what_it_leads_to(string inside)
    {
        _repo.WriteFile(".gitignore", "*.log\n");
        CommitAll("ignore");
        if (inside == "ignored file")
            WriteOutside("keep.log", "log\n");
        if (inside == "repository")
            GitScenarios.CommittedRepository(Directory.CreateDirectory(Path.Combine(_outside, "inner")).FullName);
        await LinkAsync(InRepo("one"), _outside);
        await LinkAsync(InRepo("src/two"), _outside);
        Directory.CreateDirectory(InRepo("deep/er"));
        await LinkAsync(InRepo("deep/er/three"), _outside);
        _repo.WriteFile("deep/new.txt", "new\n");
        _repo.WriteFile("a.txt", "changed\n");
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.Snapshot!.Changes);
        Assert.DoesNotContain(_links, IsLink);
        Assert.False(Directory.Exists(InRepo("deep")));
        Assert.Equal("a\n", _repo.ReadFile("a.txt"));
    }

    /// <summary>A link that came after the question is not on the list, so it stays.</summary>
    [Fact]
    public async Task Discard_of_confirmed_files_removes_only_the_link_that_holds_them()
    {
        await LinkAsync(InRepo("one"), _outside);
        await LinkAsync(InRepo("late"), _outside);
        _repo.WriteFile("new.txt", "new\n");
        var before = Outside();
        // On Linux the link itself is the entry.
        string[] confirmed = OperatingSystem.IsWindows() ? ["one/x.txt", "one/sub/y.txt", "new.txt"] : ["one", "new.txt"];

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All with { ConfirmedPaths = confirmed }, 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((before, false, true, false), (Outside(), IsLink(InRepo("one")), IsLink(InRepo("late")), File.Exists(InRepo("new.txt"))));
    }

    /// <summary>The files outside equal those of the last commit, so Git lists only the one it does not know.</summary>
    [Fact]
    public async Task Discard_of_everything_does_not_take_a_link_for_untracked_that_stands_for_a_committed_folder()
    {
        WriteOutside("x.txt", "ours\n");
        WriteOutside("gone.txt", "ours too\n");
        await ReplaceFolderAsync();
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        if (OperatingSystem.IsWindows())
            AssertRefused(result.Success, result.ErrorMessage, "lib/", "Nothing was discarded.");
    }

    /// <summary>
    /// Git status says nothing about the folder, because its files are those of the last commit. Restoring everything would still write
    /// each of them anew, as their times are not the ones that Git remembers.
    /// </summary>
    [Theory]
    [InlineData("false", "\n")]
    [InlineData("true", "\n")]
    [InlineData("true", "\r\n")]
    public async Task Discard_of_everything_does_not_write_files_outside_that_equal_the_last_commit(string autocrlf, string newLine)
    {
        _repo.RunGit("config", "core.autocrlf", autocrlf);
        Directory.Delete(Path.Combine(_outside, "sub"), recursive: true);
        WriteOutside("x.txt", "ours" + newLine);
        WriteOutside("gone.txt", "ours too" + newLine);
        // Git remembers the size of these files, so that only their times are different then.
        _repo.WriteFile("lib/x.txt", "ours" + newLine);
        _repo.WriteFile("lib/gone.txt", "ours too" + newLine);
        _repo.RunGit("add", "lib");
        await ReplaceFolderAsync();
        _repo.WriteFile("a.txt", "changed" + newLine);
        _repo.DeleteFile("src/s.txt");
        var (before, ids) = (Outside(), await FileIdsAsync());

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        Assert.Equal(ids, await FileIdsAsync());
        if (!OperatingSystem.IsWindows())
            return;
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.Snapshot!.Changes);
        Assert.Equal(("a", "s"), (_repo.ReadFile("a.txt").TrimEnd(), _repo.ReadFile("src/s.txt").TrimEnd()));
    }

    public static TheoryData<string, string, string[]> ReplacedEntries()
    {
        var cases = new TheoryData<string, string, string[]>();
        foreach (var entry in new[] { "file", "link", "file with a folder above the link" })
        {
            foreach (var target in new[] { "repository", "ignored files", "empty", "inside" })
            {
                foreach (var paths in new string[][] { ["src/shared"], ["src"], [] })
                    cases.Add(entry, target, paths);
            }
        }

        return cases;
    }

    /// <summary>
    /// Git lists only the entry, as deleted or as another type, and nothing of what is behind the link. To write the file again it
    /// deletes the folder that is in its place, and Git for Windows does that through the junction, <c>.git</c> included.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReplacedEntries))]
    public async Task Discard_of_an_entry_with_a_link_in_its_place_deletes_nothing_behind_the_link(string entry, string target, string[] paths)
    {
        var folder = await ReplaceEntryAsync(entry, target);
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("new.txt", "new\n");
        var before = Files(folder);

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Discarded(paths), 1, CancellationToken.None);

        Assert.Equal(before, Files(folder));
        if (!OperatingSystem.IsWindows())
            return;
        Assert.False(result.Success);
        Assert.StartsWith((entry.Contains("above") ? "src/shared/deep/link" : "src/shared") + ": ", result.ErrorMessage);
        Assert.Contains("src/shared, ", result.ErrorMessage);
        Assert.Contains("Nothing was discarded. Remove the link and try again.", result.ErrorMessage);
        Assert.Equal((true, "changed\n", "new\n"), (IsLink(_links[^1]), _repo.ReadFile("a.txt"), _repo.ReadFile("new.txt")));
    }

    /// <summary>
    /// Staging deletes nothing. What it takes into the index is what the list shows: the entry is gone, or a repository is in its place,
    /// of which Git takes the id of the commit and no file.
    /// </summary>
    [Theory]
    [InlineData("file", "repository", "src/shared")]
    [InlineData("file", "ignored files")]
    [InlineData("link", "repository")]
    [InlineData("link", "ignored files", "src/shared")]
    [InlineData("link", "empty")]
    [InlineData("file", "inside")]
    public async Task Stage_of_an_entry_with_a_link_in_its_place_takes_no_file_behind_the_link(string entry, string target, params string[] paths)
    {
        var folder = await ReplaceEntryAsync(entry, target);
        var before = Files(folder);

        var result = await Changes().StageAsync(_repo.RepositoryPath, Paths(paths), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(before, Files(folder));
        Assert.True(IsLink(_links[^1]));
        Assert.DoesNotContain("src/shared/", _repo.RunGit("ls-files").Stdout);
    }

    /// <summary>A submodule has its own repository in its place, and Git does not delete that. Links in it are its own matter.</summary>
    [Fact]
    public async Task Discard_with_a_changed_submodule_that_has_a_link_in_it_works_as_before()
    {
        GitScenarios.CommittedRepository(InRepo("sub"));
        CommitAll("submodule");
        File.WriteAllText(InRepo("sub/more.txt"), "more\n");
        await LinkAsync(InRepo("sub/link"), _outside);
        _repo.WriteFile("a.txt", "changed\n");
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(("a\n", "more\n", before), (_repo.ReadFile("a.txt"), _repo.ReadFile("sub/more.txt"), Outside()));
    }

    /// <summary>Git leaves a folder in the place of a submodule alone, so nothing is deleted, but the submodule does not come back.</summary>
    [WindowsTheory]
    [InlineData("discard")]
    [InlineData("undo")]
    public async Task A_link_in_the_place_of_a_submodule_is_refused_with_the_true_reason(string action)
    {
        GitScenarios.CommittedRepository(InRepo("sub"));
        CommitAll("submodule");
        TestDirectory.Delete(InRepo("sub"));
        GitScenarios.CommittedRepository(_outside);
        await LinkAsync(InRepo("sub"), _outside);
        CommitAhead();
        var before = Files(_outside);

        var (success, message) = await DropAsync(action);

        Assert.Equal((false, before), (success, Files(_outside)));
        Assert.StartsWith("sub: This link to a folder is in the place of a submodule, and Git cannot put the submodule back there. Nothing was ", message);
        Assert.DoesNotContain("delete", message);
    }

    /// <summary>The list marks the file as a submodule, because the last commit has one there.</summary>
    [WindowsTheory]
    [InlineData]
    [InlineData("sub")]
    public async Task Discard_of_a_file_that_is_staged_in_the_place_of_a_submodule_deletes_nothing_behind_a_link(params string[] paths)
    {
        GitScenarios.CommittedRepository(InRepo("sub"));
        CommitAll("submodule");
        _repo.RunGit("rm", "-q", "--cached", "sub");
        var blob = _repo.RunGit("hash-object", "-w", "a.txt").Stdout.Trim();
        Assert.Equal(0, _repo.RunGit("update-index", "--add", "--cacheinfo", $"100644,{blob},sub").ExitCode);
        TestDirectory.Delete(InRepo("sub"));
        Directory.CreateDirectory(InRepo("sub/deep"));
        GitScenarios.CommittedRepository(_outside);
        await LinkAsync(InRepo("sub/deep/link"), _outside);
        var before = Files(_outside);

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Discarded(paths), 1, CancellationToken.None);

        Assert.Equal((false, before), (result.Success, Files(_outside)));
        Assert.StartsWith("sub/deep/link: ", result.ErrorMessage);
    }

    [WindowsTheory]
    [InlineData("discard", "Nothing was discarded.")]
    [InlineData("undo", "Nothing was undone.")]
    public async Task A_folder_in_the_place_of_a_file_that_cannot_be_read_is_refused_by_its_path(string action, string nothing)
    {
        _repo.DeleteFile("src/s.txt");
        var deep = Directory.CreateDirectory(InRepo("src/s.txt/deep"));
        File.WriteAllText(InRepo("src/s.txt/deep/mine.txt"), "mine\n");
        CommitAhead();
        _repo.WriteFile("a.txt", "changed\n");
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var access = deep.GetAccessControl();
        access.AddAccessRule(rule);
        deep.SetAccessControl(access);
        try
        {
            var (success, message) = await DropAsync(action);

            Assert.False(success);
            Assert.Equal($"src/s.txt/deep: This folder is in the place of src/s.txt and could not be read, so a link in it would not be seen. {nothing} Allow access to it and try again.", message);
        }
        finally
        {
            access.RemoveAccessRule(rule);
            deep.SetAccessControl(access);
        }

        Assert.Equal(("changed\n", "mine\n"), (_repo.ReadFile("a.txt"), File.ReadAllText(InRepo("src/s.txt/deep/mine.txt"))));
    }

    /// <summary>Windows takes the dot or space at the end of a name away when it is asked for a path, and finds another folder or none.</summary>
    [WindowsTheory]
    [InlineData("dot.")]
    [InlineData("space ")]
    [InlineData("dot.", "below")]
    public async Task A_link_below_a_folder_whose_name_Windows_shortens_is_found(string name, string below = "")
    {
        _repo.DeleteFile("src/s.txt");
        Directory.CreateDirectory(InRepo("src/s.txt/plain"));
        var inPlain = Path.GetFullPath(Directory.CreateDirectory(Path.Combine(InRepo("src/s.txt/plain"), below)).FullName);
        await LinkAsync(Path.Combine(inPlain, "link"), _outside);
        var renamed = @"\\?\" + Path.GetFullPath(InRepo("src/s.txt")) + @"\" + name;
        Directory.Move(@"\\?\" + Path.GetFullPath(InRepo("src/s.txt/plain")), renamed);
        _links[^1] = Path.Combine(renamed, below, "link");
        Assert.True(IsLink(_links[^1]));
        var before = Outside();

        var (success, message) = await DropAsync("discard");

        Assert.Equal((false, before), (success, Outside()));
        Assert.StartsWith($"src/s.txt/{name}/{(below == "" ? "" : below + "/")}link: ", message);
        // By its own name, as nothing else can delete it.
        Directory.Delete(_links[^1]);
        Directory.Delete(renamed, recursive: true);
    }

    [Theory]
    [InlineData("deep")]
    [InlineData]
    public async Task Discard_of_an_untracked_folder_leaves_a_repository_behind_a_link_deeper_in_it(params string[] paths)
    {
        GitScenarios.CommittedRepository(_outside);
        Directory.CreateDirectory(InRepo("deep/er/still"));
        _repo.WriteFile("deep/new.txt", "new\n");
        await LinkAsync(InRepo("deep/er/still/link"), _outside);
        var before = Files(_outside);

        await Changes().DiscardAsync(_repo.RepositoryPath, Discarded(paths), 1, CancellationToken.None);

        Assert.Equal(before, Files(_outside));
        Assert.True(File.Exists(Path.Combine(_outside, ".git", "HEAD")));
    }

    /// <summary>The commit that is undone, on top of the one that the remote has.</summary>
    private string CommitAhead()
    {
        var branch = _repo.RunGit("branch", "--show-current").Stdout.Trim();
        Assert.Equal(0, _repo.RunGit("update-ref", $"refs/remotes/origin/{branch}", "HEAD").ExitCode);
        Assert.Equal(0, _repo.RunGit("commit", "-q", "--allow-empty", "-m", "mine").ExitCode);
        return branch;
    }

    private async Task<(bool Success, string? Message)> DropAsync(string action)
    {
        if (action == "undo")
            return await UndoAsync(keepChanges: false);
        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);
        return (result.Success, result.ErrorMessage);
    }

    /// <summary>What the Undo Push Commits dialog runs, with "Keep changes" or without.</summary>
    private Task<(bool Success, string? ErrorMessage)> UndoAsync(bool keepChanges) => Git().ResetToRemoteAsync(
        _repo.RepositoryPath, _repo.RunGit("branch", "--show-current").Stdout.Trim(), keepChanges, CancellationToken.None);

    private string Head() => _repo.RunGit("rev-parse", "HEAD").Stdout.Trim();

    public static TheoryData<string, string> UndoneEntries()
    {
        var cases = new TheoryData<string, string>();
        foreach (var entry in new[] { "file", "link", "file with a folder above the link" })
        {
            foreach (var target in new[] { "repository", "ignored files", "empty", "inside" })
                cases.Add(entry, target);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(UndoneEntries))]
    public async Task Undo_with_a_link_in_the_place_of_an_entry_deletes_nothing_behind_the_link(string entry, string target)
    {
        var folder = await ReplaceEntryAsync(entry, target);
        CommitAhead();
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Files(folder), Index());

        var (success, message) = await UndoAsync(keepChanges: false);

        Assert.Equal(before, Files(folder));
        if (!OperatingSystem.IsWindows())
            return;
        Assert.False(success);
        Assert.StartsWith((entry.Contains("above") ? "src/shared/deep/link" : "src/shared") + ": ", message);
        Assert.Contains("src/shared, and Git would delete what it leads to. Nothing was undone. Remove the link and try again, or undo with \"Keep changes\".", message);
        Assert.Equal((true, "changed\n", index), (IsLink(_links[^1]), _repo.ReadFile("a.txt"), Index()));
    }

    /// <summary>
    /// The undone commit deleted the file, so that nothing lists what is in its place now, and Git deletes that also when it is ignored.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Undo_of_a_commit_that_deleted_a_file_deletes_nothing_behind_a_link_in_its_place(bool deeper, bool ignored)
    {
        _repo.DeleteFile("src/s.txt");
        var branch = CommitAhead();
        if (ignored)
            _repo.WriteFile(".gitignore", "s.txt\n");
        CommitAll("delete");
        GitScenarios.CommittedRepository(_outside);
        Directory.CreateDirectory(InRepo(deeper ? "src/s.txt" : "src"));
        await LinkAsync(InRepo(deeper ? "src/s.txt/link" : "src/s.txt"), _outside);
        var (before, head) = (Files(_outside), Head());

        var (success, message) = await UndoAsync(keepChanges: false);

        Assert.Equal(before, Files(_outside));
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal((false, head), (success, Head()));
        Assert.StartsWith((deeper ? "src/s.txt/link" : "src/s.txt") + ": ", message);
        Assert.Equal("## " + branch, _repo.RunGit("status", "--branch", "--porcelain").Stdout.Split('\n')[0].Split("...")[0]);
    }

    [Theory]
    [InlineData("in both")]
    [InlineData("only in the undone commit")]
    [InlineData("only before the undone commit")]
    [InlineData("only staged")]
    public async Task Undo_with_a_link_in_the_place_of_a_committed_folder_changes_nothing_outside(string committed)
    {
        // Equal to what the link leads to, where Git deletes a file whose content it knows.
        _repo.WriteFile("lib/x.txt", "theirs\n");
        if (committed.StartsWith("only", StringComparison.Ordinal) && !committed.Contains("before"))
        {
            _repo.RunGit("rm", "-r", "-q", "--cached", "lib");
            CommitAll("theirs");
            _repo.RunGit("rm", "-r", "-q", "--cached", "lib");
            _repo.RunGit("commit", "-q", "-m", "without");
        }
        else
            CommitAll("theirs");
        CommitAhead();
        if (committed != "in both")
            _repo.RunGit(committed.Contains("before") ? ["rm", "-r", "-q", "--cached", "lib"] : ["add", "lib"]);
        if (committed is "only in the undone commit" or "only before the undone commit")
            _repo.RunGit("commit", "-q", "-m", "mine");
        await ReplaceFolderAsync();
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Outside(), Index());

        var (success, message) = await UndoAsync(keepChanges: false);

        Assert.Equal(before, Outside());
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(success, message, "lib/", "Nothing was undone.");
        Assert.Contains("\"Keep changes\"", message);
        Assert.Equal((true, "changed\n", index), (IsLink(InRepo("lib")), _repo.ReadFile("a.txt"), Index()));
    }

    /// <summary>Git lists nothing then, and a reset writes each of the files anew all the same.</summary>
    [Theory]
    [InlineData("false", "\n")]
    [InlineData("true", "\n")]
    [InlineData("true", "\r\n")]
    public async Task Undo_does_not_write_files_outside_that_equal_the_last_commit(string autocrlf, string newLine)
    {
        _repo.RunGit("config", "core.autocrlf", autocrlf);
        Directory.Delete(Path.Combine(_outside, "sub"), recursive: true);
        WriteOutside("x.txt", "ours" + newLine);
        WriteOutside("gone.txt", "ours too" + newLine);
        _repo.WriteFile("lib/x.txt", "ours" + newLine);
        _repo.WriteFile("lib/gone.txt", "ours too" + newLine);
        _repo.RunGit("add", "lib");
        CommitAhead();
        await ReplaceFolderAsync();
        var (before, ids, head) = (Outside(), await FileIdsAsync(), Head());
        if (OperatingSystem.IsWindows())
            Assert.Equal("", _repo.RunGit("--no-optional-locks", "status", "--porcelain").Stdout);

        var (success, message) = await UndoAsync(keepChanges: false);

        Assert.Equal((before, ids), (Outside(), await FileIdsAsync()));
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(success, message, "lib/", "Nothing was undone.");
        Assert.Equal(head, Head());
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("file")]
    [InlineData("link")]
    [InlineData("file with a folder above the link")]
    public async Task Undo_that_keeps_the_changes_moves_the_branch_and_touches_no_file(string replaced)
    {
        var folder = _outside;
        if (replaced == "folder")
            await ReplaceFolderAsync();
        else
            folder = await ReplaceEntryAsync(replaced, "repository");
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("new.txt", "new\n");
        CommitAhead();
        _repo.WriteFile("src/s.txt", "committed\n");
        _repo.RunGit("commit", "-q", "-m", "mine too", "--", "src/s.txt");
        // Of the repository without .git, and of what is behind the link.
        string Tree() => string.Join("\n", Directory.EnumerateFileSystemEntries(_repo.RepositoryPath, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Where(e => !Path.GetRelativePath(_repo.RepositoryPath, e).StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(e))
            .Order(StringComparer.Ordinal).Select(e => $"{e} {Convert.ToHexString(File.ReadAllBytes(e))} {File.GetLastWriteTimeUtc(e).Ticks}"));
        var (before, tree) = (Files(folder), Tree());

        var (success, message) = await UndoAsync(keepChanges: true);

        Assert.True(success, message);
        Assert.Equal((before, tree, true), (Files(folder), Tree(), IsLink(_links[^1])));
        Assert.Equal(_repo.RunGit("rev-parse", "HEAD~0").Stdout, _repo.RunGit("rev-parse", "origin/" + _repo.RunGit("branch", "--show-current").Stdout.Trim()).Stdout);
    }

    /// <summary>
    /// A Workspace and its Features share the branches of the remote, and each has a write lock of its own. A fetch in another one can
    /// move the branch after the check, to a commit that has files where the link is.
    /// </summary>
    [WindowsFact]
    public async Task Undo_goes_to_the_commit_that_was_checked_when_a_fetch_moves_the_branch_meanwhile()
    {
        var withFolder = Head();
        _repo.RunGit("rm", "-r", "-q", "lib");
        CommitAll("without");
        var withoutFolder = Head();
        var branch = CommitAhead();
        await LinkAsync(InRepo("lib"), _outside);
        var isMoved = false;
        var services = new WorktreeTestServices(new AfterFirst("ls-tree", WorktreeTestServices.NewCommandLine(), () =>
        {
            isMoved = _repo.RunGit("update-ref", $"refs/remotes/origin/{branch}", withFolder).ExitCode == 0;
            return Task.CompletedTask;
        }));
        var git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, services.Runner, services.Reader, new LibGit2SharpGitIgnoreService());
        var before = Outside();

        var (success, message) = await git.ResetToRemoteAsync(_repo.RepositoryPath, branch, keepChanges: false, CancellationToken.None);

        Assert.True(isMoved);
        Assert.Equal(before, Outside());
        Assert.True(success, message);
        Assert.Equal(withoutFolder, Head());
    }

    [WindowsTheory]
    [InlineData("", "The repository folder could not be read")]
    [InlineData("src", "src/: This folder could not be read")]
    public async Task Undo_names_the_folder_that_cannot_be_read(string folder, string start)
    {
        CommitAhead();
        var head = Head();
        var unreadable = new DirectoryInfo(InRepo(folder));
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var access = unreadable.GetAccessControl();
        access.AddAccessRule(rule);
        unreadable.SetAccessControl(access);
        try
        {
            var (success, message) = await UndoAsync(keepChanges: false);

            Assert.False(success);
            Assert.Equal(start + ", so a link in it would not be seen. Nothing was undone. Allow access to it and try again.", message);
        }
        finally
        {
            access.RemoveAccessRule(rule);
            unreadable.SetAccessControl(access);
        }

        Assert.Equal(head, Head());
    }

    /// <summary>Links that Git does not get to: not tracked, or in the repository. A junction to a folder inside is written through.</summary>
    [Fact]
    public async Task Undo_works_as_before_with_a_link_that_is_not_in_the_place_of_anything_committed()
    {
        await LinkAsync(InRepo("src/link"), _outside);
        await LinkAsync(InRepo("in"), InRepo("src"));
        Directory.CreateDirectory(InRepo("folder"));
        await LinkAsync(InRepo("folder/link"), _outside);
        CommitAhead();
        _repo.WriteFile("src/s.txt", "mine\n");
        _repo.WriteFile("lib/new.txt", "new\n");
        _repo.RunGit("add", "src/s.txt", "lib/new.txt");
        _repo.RunGit("commit", "-q", "-m", "mine too");
        var before = Outside();

        var (success, message) = await UndoAsync(keepChanges: false);

        Assert.True(success, message);
        Assert.Equal((before, "s\n", false, true), (Outside(), _repo.ReadFile("src/s.txt"), File.Exists(InRepo("lib/new.txt")), IsLink(InRepo("src/link"))));
    }

    /// <summary>Such a link is how Git itself writes what was committed.</summary>
    [FileLinkFact]
    public async Task Undo_works_as_before_with_a_committed_link_to_a_folder()
    {
        _repo.RunGit("config", "core.symlinks", "true");
        Directory.CreateSymbolicLink(InRepo("shared"), Path.Combine("..", "..", "outside"));
        _links.Add(InRepo("shared"));
        CommitAll("shared");
        Assert.StartsWith("120000 ", _repo.RunGit("ls-files", "-s", "shared").Stdout);
        CommitAhead();
        _repo.WriteFile("a.txt", "changed\n");
        var before = Outside();

        var (success, message) = await UndoAsync(keepChanges: false);

        Assert.True(success, message);
        Assert.Equal((before, "a\n", true), (Outside(), _repo.ReadFile("a.txt"), IsLink(InRepo("shared"))));
    }

    /// <summary>What the App gets for one repository of the Undo Push Commits dialog.</summary>
    [WindowsFact]
    public async Task The_undo_command_answers_the_refusal_and_reports_no_new_state()
    {
        var branch = CommitAhead();
        await ReplaceFolderAsync();
        var isSent = false;
        var command = new UndoPushCommand(Git(), _services.Reader, CapabilityTestDoubles.RealFactory(Git()), new DisconnectedHubProvider(), NullLogger<UndoPushCommand>.Instance)
        {
            SendSyncOverride = (_, _) => { isSent = true; return Task.CompletedTask; },
        };

        var response = await command.ExecuteAsync(new UndoPushRequest
        {
            WorkspaceId = 1, RepositoryId = 2, WorkspaceRoot = _root, WorkspaceName = "ws", RepositoryName = "repo", BranchName = branch, KeepChanges = false,
        });

        AssertRefused(response.Success, response.ErrorMessage, "lib/", "Nothing was undone.");
        Assert.False(isSent);
    }

    /// <summary><c>src/shared</c> of the last commit is a link to a folder now, or a folder with such a link in it.</summary>
    private async Task<string> ReplaceEntryAsync(string entry, string target)
    {
        _repo.RunGit("config", "core.symlinks", "false");
        _repo.WriteFile(".gitignore", "node_modules\n*.log\n");
        _repo.WriteFile("src/shared", "../elsewhere");
        CommitAll("shared");
        if (entry == "link")
        {
            var blob = _repo.RunGit("hash-object", "src/shared").Stdout.Trim();
            Assert.Equal(0, _repo.RunGit("update-index", "--cacheinfo", $"120000,{blob},src/shared").ExitCode);
            Assert.Equal(0, _repo.RunGit("commit", "-q", "-m", "as a link").ExitCode);
        }

        var folder = Directory.CreateDirectory(target == "inside" ? InRepo("in") : Path.Combine(_root, "target")).FullName;
        if (target == "repository")
            GitScenarios.CommittedRepository(folder);
        else if (target != "empty")
        {
            Directory.CreateDirectory(Path.Combine(folder, "node_modules"));
            File.WriteAllText(Path.Combine(folder, "node_modules", "i.js"), "i\n");
            File.WriteAllText(Path.Combine(folder, "y.log"), "log\n");
        }

        File.Delete(InRepo("src/shared"));
        var link = InRepo("src/shared");
        if (entry.Contains("above"))
        {
            Directory.CreateDirectory(InRepo("src/shared/deep"));
            link = InRepo("src/shared/deep/link");
        }

        await LinkAsync(link, folder);
        return folder;
    }

    private static string Files(string folder) => string.Join("\n", Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(e => $"{e} {File.GetLastWriteTimeUtc(e).Ticks}"));

    /// <summary>A file that was deleted and written again has another one.</summary>
    private async Task<string> FileIdsAsync()
    {
        var ids = "";
        foreach (var file in new[] { "x.txt", "gone.txt" })
        {
            var answer = OperatingSystem.IsWindows()
                ? await WorktreeTestServices.NewCommandLine().RunAsync("fsutil", ["file", "queryfileid", Path.Combine(_outside, file)])
                : await WorktreeTestServices.NewCommandLine().RunAsync("stat", ["-c", "%i", Path.Combine(_outside, file)]);
            Assert.Equal(0, answer.ExitCode);
            ids += answer.Stdout;
        }

        return ids;
    }

    [WindowsFact]
    public async Task A_link_that_cannot_be_removed_is_named_with_those_that_are_gone()
    {
        await LinkAsync(InRepo("one"), _outside);
        await LinkAsync(InRepo("src/two"), _outside);
        _repo.WriteFile("a.txt", "changed\n");
        File.SetAttributes(InRepo("src/two"), FileAttributes.ReadOnly);
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);
        File.SetAttributes(InRepo("src/two"), FileAttributes.Normal);

        Assert.Equal((false, before), (result.Success, Outside()));
        Assert.Equal((false, true, "changed\n"), (IsLink(InRepo("one")), IsLink(InRepo("src/two")), _repo.ReadFile("a.txt")));
        Assert.Contains("The link src/two could not be removed", result.ErrorMessage);
        Assert.Contains("Already removed, as a link only: one.", result.ErrorMessage);
        Assert.Contains("No other change was discarded.", result.ErrorMessage);
    }

    [WindowsFact]
    public async Task A_link_that_comes_after_the_first_staging_is_refused_with_what_is_staged()
    {
        _repo.WriteFile("a.txt", "changed\n");
        var head = _repo.RunGit("rev-parse", "HEAD").Stdout;
        var launcher = new AfterFirst("add", WorktreeTestServices.NewCommandLine(), () => LinkAsync(InRepo("src/link"), _outside));
        var services = new WorktreeTestServices(launcher);
        var changes = new GitCliRepositoryGitChangesService(
            services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: services.Access);

        var result = await changes.CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("all", StageAllFirst: true), 1, CancellationToken.None);

        AssertRefused(result.Success, result.ErrorMessage, "src/link/", "Nothing was committed. Other changes are staged already.");
        Assert.DoesNotContain("Nothing was staged", result.ErrorMessage);
        Assert.Equal(("a.txt\n", head), (_repo.RunGit("diff", "--cached", "--name-only").Stdout, _repo.RunGit("rev-parse", "HEAD").Stdout));
        AssertNoneOfOutsideIsInTheIndex();
    }

    private sealed class AfterFirst(string command, ICommandLineLauncher inner, Func<Task> act) : ICommandLineLauncher
    {
        private bool _isDone;

        public Task<CommandLineResult> LaunchAsync(
            string fileName, string arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory, string? stdin,
            CancellationToken cancellationToken, bool streamStdout, bool streamStderr, TimeSpan? timeout, TimeSpan? idleTimeout) =>
            inner.LaunchAsync(fileName, arguments, environment, workingDirectory, stdin, cancellationToken, streamStdout, streamStderr, timeout, idleTimeout);

        public async Task<CommandLineResult> LaunchAsync(
            string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory, byte[]? stdin,
            CancellationToken cancellationToken, bool streamStdout, bool streamStderr, TimeSpan? timeout, TimeSpan? idleTimeout)
        {
            var result = await inner.LaunchAsync(
                fileName, arguments, environment, workingDirectory, stdin, cancellationToken, streamStdout, streamStderr, timeout, idleTimeout);
            if (!_isDone && arguments.Contains(command))
            {
                _isDone = true;
                await act();
            }

            return result;
        }
    }

    /// <summary>Programs make them by mistake, as with "> nul" in a shell that is not cmd. Windows takes the name for a device.</summary>
    [WindowsTheory]
    [InlineData("nul")]
    [InlineData("aux")]
    [InlineData("con")]
    [InlineData("src/nul")]
    public async Task A_file_with_the_name_of_a_device_is_not_taken_for_a_link(string name)
    {
        var file = @"\\?\" + Path.Combine(_repo.RepositoryPath, name.Replace('/', '\\'));
        File.WriteAllText(file, "x\n");
        _repo.WriteFile("a.txt", "changed\n");
        try
        {
            Assert.Contains(name, _repo.RunGit("status", "--porcelain", "-uall").Stdout);

            var staged = await Changes().StageAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);
            var discarded = await Changes().DiscardAsync(_repo.RepositoryPath, All, 2, CancellationToken.None);
            var named = await Changes().DiscardAsync(_repo.RepositoryPath, Discarded([name]), 3, CancellationToken.None);

            Assert.DoesNotContain(" link", staged.ErrorMessage + discarded.ErrorMessage + named.ErrorMessage);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>A Workspace repository has the other repositories in its own folder.</summary>
    [Theory]
    [InlineData(false, "other", "src")]
    [InlineData(true, "other", "src")]
    [InlineData(false, "deep/other", "src/more")]
    public async Task A_link_into_another_repository_inside_the_folder_leaves(bool isWorktree, string other, string below)
    {
        var folder = InRepo($"{other}/{below}");
        Directory.CreateDirectory(folder);
        if (isWorktree)
            File.WriteAllText(InRepo($"{other}/.git"), "gitdir: elsewhere\n");
        else
            GitScenarios.CommittedRepository(InRepo(other));
        var theirs = Path.Combine(folder, "x.txt");
        File.WriteAllText(theirs, "theirs\n");
        File.SetLastWriteTimeUtc(theirs, Earlier);
        _repo.WriteFile(".gitignore", $"/{other}/\n");
        CommitAll("ignore");
        await LinkAsync(InRepo("src/link"), folder);
        _repo.WriteFile("a.txt", "changed\n");
        var index = Index();

        var reason = RepositoryPathContainment.GetEscapeReason(_repo.RepositoryPath, InRepo("src/link/x.txt"));
        var stage = await Changes().StageAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);
        var one = await Changes().DiscardAsync(_repo.RepositoryPath, Discarded(["src/link/x.txt"]), 2, CancellationToken.None);

        Assert.Equal(RepositoryPathContainment.LeavesThroughLink, reason);
        Assert.Null(RepositoryPathContainment.GetEscapeReason(_repo.RepositoryPath, theirs));
        if (OperatingSystem.IsWindows())
        {
            AssertRefused(stage.Success, stage.ErrorMessage, "src/link/x.txt", "Nothing was staged.");
            AssertRefused(one.Success, one.ErrorMessage, "src/link/x.txt", "Nothing was discarded.");
            Assert.Equal(index, Index());
            var all = await Changes().DiscardAsync(_repo.RepositoryPath, All, 3, CancellationToken.None);
            Assert.True(all.Success, all.ErrorMessage);
            Assert.False(IsLink(InRepo("src/link")));
        }

        Assert.Equal(("theirs\n", Earlier), (File.ReadAllText(theirs), File.GetLastWriteTimeUtc(theirs)));
    }

    [Theory]
    [InlineData(true, "lib/x.txt")]
    [InlineData(true, "a.txt", "lib/x.txt")]
    [InlineData(true, "lib")]
    [InlineData(true)]
    [InlineData(false, "src/link/x.txt")]
    [InlineData(false, "src")]
    [InlineData(false)]
    public async Task Stage_through_a_link_that_leaves_is_refused_before_anything_is_staged(bool replaced, params string[] paths)
    {
        await (replaced ? ReplaceFolderAsync() : LinkAsync(InRepo("src/link"), _outside));
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Outside(), Index());

        var result = await Changes().StageAsync(_repo.RepositoryPath, Paths(paths), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        AssertNoneOfOutsideIsInTheIndex();
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(result.Success, result.ErrorMessage, replaced ? "lib/" : "src/link/", "Nothing was staged.");
        Assert.Contains(".gitignore", result.ErrorMessage);
        Assert.Equal(index, Index());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_that_stages_everything_is_refused_and_one_of_the_staged_files_is_not(bool replaced)
    {
        await (replaced ? ReplaceFolderAsync() : LinkAsync(InRepo("src/link"), _outside));
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Outside(), Index());

        var all = await Changes().CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("all", StageAllFirst: true), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        AssertNoneOfOutsideIsInTheIndex();
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(all.Success, all.ErrorMessage, replaced ? "lib/" : "src/link/", "Nothing was staged.");
        Assert.Equal(index, Index());

        _repo.RunGit("add", "a.txt");
        var staged = await Changes().CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("staged", StageAllFirst: false), 2, CancellationToken.None);
        Assert.True(staged.Success, staged.ErrorMessage);
        AssertNoneOfOutsideIsInTheIndex();
    }

    /// <summary>The commit of updated dependencies and version files.</summary>
    [Theory]
    [InlineData("lib/x.txt")]
    [InlineData("a.txt", "lib")]
    public async Task A_commit_of_named_files_is_refused_through_a_link_that_leaves(params string[] paths)
    {
        await ReplaceFolderAsync();
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Outside(), Index());

        var (success, committed, message) = await Git().StageAndCommitAsync(_repo.RepositoryPath, paths, "named", CancellationToken.None);

        Assert.Equal(before, Outside());
        AssertNoneOfOutsideIsInTheIndex();
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(success, message, "lib/", "Nothing was staged.");
        Assert.False(committed);
        Assert.Equal(index, Index());
    }

    [Fact]
    public async Task What_is_not_below_the_link_is_staged_committed_and_discarded_as_before()
    {
        await LinkAsync(InRepo("src/link"), _outside);
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("lib/x.txt", "changed\n");
        _repo.WriteFile("lib/new.txt", "new\n");
        var before = Outside();

        var staged = await Changes().StageAsync(_repo.RepositoryPath, Paths(["a.txt"]), 1, CancellationToken.None);
        var folder = await Changes().StageAsync(_repo.RepositoryPath, new(GitChangeOperationScope.Folder, ["lib"]), 2, CancellationToken.None);
        _repo.WriteFile("src/s.txt", "changed\n");
        var discarded = await Changes().DiscardAsync(_repo.RepositoryPath, Discarded(["src/s.txt"]), 3, CancellationToken.None);
        var (success, committed, message) = await Git().StageAndCommitAsync(_repo.RepositoryPath, ["a.txt"], "named", CancellationToken.None);

        Assert.Equal((null, null, null, null), (staged.ErrorMessage, folder.ErrorMessage, discarded.ErrorMessage, message));
        Assert.Equal((true, true), (success, committed));
        Assert.Equal(["a.txt", "lib/new.txt", "lib/x.txt"], _repo.RunGit("diff", "--name-only", "HEAD~1", "HEAD").Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(("s\n", before), (_repo.ReadFile("src/s.txt"), Outside()));
    }

    /// <summary>A link inside the repository, and a Workspace that is itself reached through one.</summary>
    [Fact]
    public async Task Links_that_do_not_leave_the_repository_change_nothing()
    {
        await LinkAsync(Path.Combine(_root, "alias"), Path.Combine(_root, "ws"));
        await LinkAsync(InRepo("in"), InRepo("src"));
        var path = Path.Combine(_root, "alias", "repo");
        _repo.WriteFile("src/new.txt", "new\n");

        var staged = await Changes().StageAsync(path, All, 1, CancellationToken.None);
        Assert.True(staged.Success, staged.ErrorMessage);
        Assert.Contains("src/new.txt", _repo.RunGit("diff", "--cached", "--name-only").Stdout);
        _repo.RunGit("reset", "-q");
        var discarded = await Changes().DiscardAsync(path, All, 2, CancellationToken.None);

        Assert.True(discarded.Success, discarded.ErrorMessage);
        Assert.Equal((false, "s\n"), (File.Exists(InRepo("src/new.txt")), _repo.ReadFile("src/s.txt")));
    }

    /// <summary>Git leaves the junction where it is, and what GrayMoon deletes after it is the link.</summary>
    [Theory]
    [InlineData("src/link")]
    [InlineData("lib")]
    [InlineData("packages")]
    public async Task The_removal_of_a_worktree_removes_the_link_only(string link)
    {
        _repo.WriteFile(".gitignore", "packages\n");
        CommitAll("ignore");
        var head = _repo.RunGit("rev-parse", "HEAD").Stdout.Trim();
        var storage = Path.Combine(_root, "features");
        var worktree = Path.Combine(storage, "next", "repo");
        var created = await new CreateGitWorktreeCommand(Git(), _services.Worktrees).ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = _repo.RepositoryPath, WorktreePath = worktree, BranchName = "next", BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);
        if (link == "lib")
            Directory.Delete(Path.Combine(worktree, link), recursive: true);
        await LinkAsync(Path.Combine(worktree, link), _outside);
        var before = Outside();

        var review = await new InspectWorktreeCommand(_services.Worktrees).ExecuteAsync(new InspectWorktreeRequest
        {
            MainRepositoryPath = _repo.RepositoryPath, WorktreePath = worktree, IncludeWorkingTreeFingerprint = true,
        });
        var removed = await new RemoveGitWorktreeCommand(_services.Worktrees).ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = _repo.RepositoryPath, WorktreePath = worktree, Force = true, ExpectedHeadSha = head,
            ExpectedWorkingTreeFingerprint = review.WorkingTreeFingerprint, FeatureRootPath = Path.GetDirectoryName(worktree), FeatureStorageRoot = storage,
        });

        Assert.Equal(before, Outside());
        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    private void AssertNoneOfOutsideIsInTheIndex()
    {
        var index = _repo.RunGit("ls-files", "-s").Stdout;
        foreach (var file in new[] { "x.txt", "sub/y.txt" })
            Assert.DoesNotContain(_repo.RunGit("hash-object", Path.Combine(_outside, file)).Stdout.Trim(), index);
    }
}
