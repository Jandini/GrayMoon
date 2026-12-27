using System.Text;
using System.Text.Json;
using GrayMoon.Common;
using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using GrayMoon.Worker.Services.GitEvidence;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// A link in a repository can lead to a file somewhere else on the computer. No answer of the Worker has the content, the length or the
/// time of that file. The links are junctions on Windows, which every account can make, and symbolic links on Linux.
/// </summary>
public sealed class LinkedFilesStayUnreadTests : IDisposable
{
    private const string Refusal = "The path leaves the repository through a link.";
    private const string Secret = "secret-of-another-folder";
    private static readonly DateTime Earlier = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Directory.CreateTempSubdirectory("gm-links-").FullName;
    private readonly string _outside;
    private readonly TempGitRepositoryFixture _repo;
    private readonly WorktreeTestServices _services = new();
    private readonly List<string> _links = [];

    public LinkedFilesStayUnreadTests()
    {
        _outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        _repo = new TempGitRepositoryFixture(Directory.CreateDirectory(Path.Combine(_root, "ws", "repo")).FullName);
        _repo.CommitInitial("a.txt", "a\n");
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), Secret + "\nsecond\n");
        File.SetLastWriteTimeUtc(Path.Combine(_outside, "secret.txt"), Earlier);
    }

    public void Dispose()
    {
        // The links first and each one as a link: a recursive delete must not get to what they lead to.
        foreach (var link in _links)
        {
            var attributes = new FileInfo(link).Attributes;
            if (attributes == (FileAttributes)(-1))
                continue;
            Assert.True(attributes.HasFlag(FileAttributes.ReparsePoint), link);
            if (OperatingSystem.IsWindows() && attributes.HasFlag(FileAttributes.Directory))
                Directory.Delete(link);
            else
                File.Delete(link);
        }

        Assert.True(File.Exists(Path.Combine(_outside, "secret.txt")));
        _repo.Dispose();
        TestDirectory.Delete(_root);
    }

    private string InRepo(string name) => Path.Combine(_repo.RepositoryPath, name);

    private async Task FolderLinkAsync(string link, string target)
    {
        if (OperatingSystem.IsWindows())
            Assert.Equal(0, (await WorktreeTestServices.NewCommandLine().RunAsync("cmd", ["/c", "mklink", "/J", link, target])).ExitCode);
        else
            Directory.CreateSymbolicLink(link, target);
        _links.Add(link);
    }

    /// <summary>False when this Windows account may not make a link to a file; on Linux every account may.</summary>
    private bool TryFileLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        _links.Add(link);
        return true;
    }

    private Task<GetFileContentsResponse> ContentsAsync(string path, bool asBase64) =>
        new GetFileContentsCommand(_services.Access).ExecuteAsync(new GetFileContentsRequest
        {
            WorkspaceRoot = _root, WorkspaceName = "ws", RepositoryName = "repo", FilePath = path, AsBase64 = asBase64,
        });

    private GitCliRepositoryGitChangesService Changes() => new(
        _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: _services.Access);

    private Task<GitDiffDocument> UnstagedAsync(string path) =>
        Changes().GetDiffAsync(_repo.RepositoryPath, new GitDiffRequest(path, GitDiffComparison.Unstaged), CancellationToken.None);

    private static void AssertRefused(GetFileContentsResponse answer) =>
        Assert.Equal((null, null, null, Refusal), (answer.Content, answer.ContentBase64, answer.ContentType, answer.ErrorMessage));

    private static void AssertRefused(GitDiffDocument answer)
    {
        Assert.Equal((GitDiffContentState.Error, Refusal), (answer.State, answer.ErrorMessage));
        Assert.Equal((null, null, null, null), (answer.OriginalContent, answer.ModifiedContent, answer.OriginalSizeBytes, answer.ModifiedSizeBytes));
    }

    /// <summary>No caller has to ask for the check, so none can forget it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_file_read_refuses_a_file_behind_a_folder_link_that_leaves(bool asBase64)
    {
        await FolderLinkAsync(InRepo("out"), _outside);

        AssertRefused(await ContentsAsync("out/secret.txt", asBase64));
        // Not even whether the file is there.
        AssertRefused(await ContentsAsync("out/nothing.txt", asBase64));
        Assert.Null(typeof(GetFileContentsRequest).GetProperty("InsideRepositoryOnly"));
    }

    /// <summary>An App of the version before still sends the flag: the Worker does not mind and checks in any case.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(", \"insideRepositoryOnly\": false")]
    [InlineData(", \"insideRepositoryOnly\": true")]
    public async Task A_request_of_an_older_App_is_checked_too(string flag)
    {
        await FolderLinkAsync(InRepo("out"), _outside);
        var json = $$"""{ "workspaceRoot": {{JsonSerializer.Serialize(_root)}}, "workspaceName": "ws", "repositoryName": "repo", "filePath": "out/secret.txt"{{flag}} }""";
        var request = JsonSerializer.Deserialize(json, WorkerJsonContext.Default.GetFileContentsRequest)!;

        AssertRefused(await new GetFileContentsCommand(_services.Access).ExecuteAsync(request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_file_read_refuses_a_file_that_is_itself_a_link_out(bool asBase64)
    {
        if (!TryFileLink(InRepo("graymoon.json"), Path.Combine(_outside, "secret.txt")))
            return;
        // Nothing is there now. "File not found" would invite the App to write a new one.
        Assert.True(TryFileLink(InRepo("nowhere.txt"), Path.Combine(_outside, "nothing.txt")));

        AssertRefused(await ContentsAsync("graymoon.json", asBase64));
        AssertRefused(await ContentsAsync("nowhere.txt", asBase64));
    }

    [Fact]
    public async Task A_link_that_stays_inside_is_read_as_before()
    {
        _repo.WriteFile("inside/b.txt", "b\n");
        await FolderLinkAsync(InRepo("in"), InRepo("inside"));

        Assert.Equal(("b\n", null), ((await ContentsAsync("in/b.txt", false)).Content, (await ContentsAsync("in/b.txt", false)).ErrorMessage));
        Assert.Equal("b\n", Encoding.UTF8.GetString(Convert.FromBase64String((await ContentsAsync("in/b.txt", true)).ContentBase64!)));
        Assert.Equal((GitDiffContentState.NewFile, "b\n"), ((await UnstagedAsync("in/b.txt")).State, (await UnstagedAsync("in/b.txt")).ModifiedContent));
        if (TryFileLink(InRepo("b-link.txt"), InRepo("inside/b.txt")))
            Assert.Equal("b\n", (await ContentsAsync("b-link.txt", false)).Content);
    }

    [Fact]
    public async Task A_repository_that_is_reached_through_a_link_is_read_as_before()
    {
        await FolderLinkAsync(Path.Combine(_root, "alias"), Path.Combine(_root, "ws"));
        _repo.WriteFile("new.txt", "one\ntwo\n");
        var alias = Path.Combine(_root, "alias", "repo");

        var answer = await new GetFileContentsCommand(_services.Access).ExecuteAsync(new GetFileContentsRequest
        {
            WorkspaceRoot = _root, WorkspaceName = "alias", RepositoryName = "repo", FilePath = "a.txt",
        });
        var status = (await Changes().GetStatusAsync(alias, 1, CancellationToken.None, includeLineStats: true)).Snapshot!;

        Assert.Equal("a\n", answer.Content);
        Assert.Equal(8, Assert.Single(status.Changes).Stamp!.Length);
        Assert.Equal(2, status.Insertions);
    }

    [Fact]
    public async Task The_unstaged_change_of_a_file_behind_a_link_that_leaves_is_refused()
    {
        File.WriteAllBytes(Path.Combine(_outside, "secret.bin"), [1, 0, 2, 0]);
        await FolderLinkAsync(InRepo("out"), _outside);

        AssertRefused(await UnstagedAsync("out/secret.txt"));
        AssertRefused(await UnstagedAsync("out/secret.bin"));
        if (TryFileLink(InRepo("link.txt"), Path.Combine(_outside, "secret.txt")))
            AssertRefused(await UnstagedAsync("link.txt"));
    }

    /// <summary>The folder was in the last commit and is a link now. The binary file is the one whose length was asked.</summary>
    [Fact]
    public async Task A_folder_of_the_last_commit_that_became_a_link_shows_nothing_of_its_target()
    {
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(InRepo("lib")).FullName, "x.bin"), [0, 1, 2]);
        _repo.WriteFile("lib/x.txt", "ours\n");
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-q", "-m", "lib");
        Directory.Delete(InRepo("lib"), recursive: true);
        File.WriteAllBytes(Path.Combine(_outside, "x.bin"), new byte[4321]);
        File.WriteAllText(Path.Combine(_outside, "x.txt"), Secret + "\n");
        await FolderLinkAsync(InRepo("lib"), _outside);

        AssertRefused(await UnstagedAsync("lib/x.bin"));
        AssertRefused(await UnstagedAsync("lib/x.txt"));
    }

    [Fact]
    public async Task The_list_of_changes_has_no_time_no_length_and_no_line_of_a_file_outside()
    {
        await FolderLinkAsync(InRepo("out"), _outside);
        _repo.WriteFile("new.txt", "one\n");

        var status = (await Changes().GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true)).Snapshot!;

        // Git for Windows lists the files below a junction, Git on Linux has the link as one file.
        Assert.Equal(OperatingSystem.IsWindows() ? ["new.txt", "out/secret.txt"] : ["new.txt", "out"], status.Changes.Select(c => c.Path).Order(StringComparer.Ordinal));
        Assert.Equal(4, status.Changes.Single(c => c.Path == "new.txt").Stamp!.Length);
        Assert.NotEqual(Earlier.Ticks, status.Changes.Single(c => c.Path != "new.txt").Stamp?.WriteTicks);
        if (OperatingSystem.IsWindows())
            Assert.Null(status.Changes.Single(c => c.Path == "out/secret.txt").Stamp);
        Assert.Equal(1, status.Insertions);
    }

    [Fact]
    public async Task A_file_that_is_a_link_out_adds_no_lines()
    {
        if (!TryFileLink(InRepo("link.txt"), Path.Combine(_outside, "secret.txt")))
            return;

        var status = (await Changes().GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true)).Snapshot!;

        Assert.NotEqual(Earlier.Ticks, Assert.Single(status.Changes).Stamp!.WriteTicks);
        Assert.Equal(0, status.Insertions);
    }

    /// <summary>These texts go to an AI provider.</summary>
    [Fact]
    public async Task The_text_for_the_AI_names_the_file_and_has_nothing_of_it()
    {
        await FolderLinkAsync(InRepo("out"), _outside);
        File.WriteAllText(Path.Combine(_outside, "Service.cs"), $"class {Secret.Replace('-', '_')}\n{{\n}}\n");
        _repo.WriteFile("src/Ours.cs", "class Ours\n{\n}\n");
        var collector = new GitEvidenceCollector(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance));

        var evidence = await collector.CollectCommitAsync(
            _repo.RepositoryPath, new GitEvidenceRepositoryScope { RepositoryId = 7, RepositoryName = "repo" }, GitCommitEvidenceMode.All, new GitEvidenceLimits(), CancellationToken.None);

        Assert.True(evidence.Success, evidence.ErrorMessage);
        Assert.Contains("+class Ours", evidence.Files.Single(f => f.Path == "src/Ours.cs").Patch);
        var linked = evidence.Files.Where(f => f.Path.StartsWith("out", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(linked);
        Assert.All(linked, f => Assert.Equal((true, null, null, null), (f.IsSymlink, f.Added, f.Deleted, f.Patch)));
        Assert.DoesNotContain("secret_of", JsonSerializer.Serialize(evidence));
    }

    /// <summary>Git for Windows reads through the junction by itself, so its own diff has the lines.</summary>
    [Fact]
    public async Task The_text_for_the_AI_has_nothing_of_a_link_that_replaced_a_folder_of_the_last_commit()
    {
        _repo.WriteFile("lib/Service.cs", "class Service\n");
        _repo.WriteFile("lib/Gone.cs", "class Gone\n");
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-q", "-m", "lib");
        Directory.Delete(InRepo("lib"), recursive: true);
        File.WriteAllText(Path.Combine(_outside, "Service.cs"), $"class {Secret.Replace('-', '_')}\n");
        await FolderLinkAsync(InRepo("lib"), _outside);
        _repo.WriteFile("a.txt", "changed\n");
        var collector = new GitEvidenceCollector(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance));

        var evidence = await collector.CollectCommitAsync(
            _repo.RepositoryPath, new GitEvidenceRepositoryScope { RepositoryId = 7, RepositoryName = "repo" }, GitCommitEvidenceMode.All, new GitEvidenceLimits(), CancellationToken.None);

        Assert.True(evidence.Success, evidence.ErrorMessage);
        Assert.DoesNotContain("secret_of", JsonSerializer.Serialize(evidence));
        Assert.Contains("+changed", evidence.Files.Single(f => f.Path == "a.txt").Patch);
        // What the last commit had is of this repository.
        Assert.Contains("-class Gone", evidence.Files.Single(f => f.Path == "lib/Gone.cs").Patch);
        var service = evidence.Files.Single(f => f.Path == "lib/Service.cs");
        Assert.Equal(OperatingSystem.IsWindows(), service.IsSymlink);
        Assert.Equal(OperatingSystem.IsWindows() ? null : 1, service.Deleted);
    }

    [Fact]
    public async Task A_definition_that_is_a_link_out_is_named_and_not_read_when_a_folder_is_added()
    {
        var workspace = Path.Combine(_root, "ws");
        if (!TryFileLink(Path.Combine(workspace, "graymoon.json"), Path.Combine(_outside, "secret.txt")))
            return;

        var answer = await InspectAsync();

        Assert.Equal((true, null, Refusal), (answer.DefinitionFound, answer.DefinitionContent, answer.DefinitionError));
        File.Delete(Path.Combine(workspace, "graymoon.json"));
        _links.Clear();
        File.WriteAllText(Path.Combine(workspace, "graymoon.json"), "{}");
        Assert.Equal((true, "{}", null), ((await InspectAsync()).DefinitionFound, (await InspectAsync()).DefinitionContent, (await InspectAsync()).DefinitionError));
    }

    /// <summary>Two folders whose names differ only in case are two folders on Linux.</summary>
    [Fact]
    public void Another_folder_with_the_name_in_other_letters_is_outside()
    {
        if (OperatingSystem.IsWindows())
            return;
        var sibling = Directory.CreateDirectory(Path.Combine(_root, "ws", "REPO")).FullName;
        File.WriteAllText(Path.Combine(sibling, "secret.txt"), Secret);
        Directory.CreateSymbolicLink(InRepo("out"), sibling);
        _links.Add(InRepo("out"));

        Assert.Equal(Refusal, RepositoryPathContainment.GetEscapeReason(_repo.RepositoryPath, InRepo("out/secret.txt")));
    }

    /// <summary>Folders on Windows are the same in every case of their names.</summary>
    [Fact]
    public async Task On_Windows_the_case_of_a_name_does_not_matter()
    {
        if (!OperatingSystem.IsWindows())
            return;
        _repo.WriteFile("inside/b.txt", "b\n");
        await FolderLinkAsync(InRepo("in"), InRepo("inside").ToUpperInvariant());

        Assert.Null(RepositoryPathContainment.GetEscapeReason(_repo.RepositoryPath, InRepo("in/b.txt")));
        Assert.Null(RepositoryPathContainment.GetEscapeReason(_repo.RepositoryPath.ToUpperInvariant(), InRepo("inside/b.txt")));
    }

    [Fact]
    public async Task A_link_in_a_circle_ends_with_a_refusal()
    {
        if (OperatingSystem.IsWindows())
        {
            await FolderLinkAsync(InRepo("one"), InRepo("two"));
            await FolderLinkAsync(InRepo("two"), InRepo("one"));
        }
        else
        {
            Assert.True(TryFileLink(InRepo("one"), InRepo("two")) && TryFileLink(InRepo("two"), InRepo("one")));
        }

        var answer = await ContentsAsync("one/x.txt", false);

        Assert.Null(answer.Content);
        Assert.NotNull(answer.ErrorMessage);
    }

    private async Task<InspectWorkspaceFolderResponse> InspectAsync() =>
        await new InspectWorkspaceFolderCommand(new GitCliRepositoryReader(_services.Runner, NullLogger<GitCliRepositoryReader>.Instance)).ExecuteAsync(
            new InspectWorkspaceFolderRequest { WorkspaceRoot = _root, WorkspaceName = "ws" });
}
