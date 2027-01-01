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
using GrayMoon.Worker.Services.Documents;
using GrayMoon.Worker.Services.GitChanges;
using GrayMoon.Worker.Services.GitEvidence;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Changes;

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

    /// <summary>Only in a test with <see cref="FileLinkFactAttribute"/>, or on Linux.</summary>
    private void FileLink(string link, string target)
    {
        File.CreateSymbolicLink(link, target);
        _links.Add(link);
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

    [FileLinkFact]
    public async Task The_file_read_refuses_a_file_that_is_itself_a_link_out()
    {
        FileLink(InRepo("graymoon.json"), Path.Combine(_outside, "secret.txt"));
        // Nothing is there now. "File not found" would invite the App to write a new one.
        FileLink(InRepo("nowhere.txt"), Path.Combine(_outside, "nothing.txt"));

        foreach (var asBase64 in new[] { false, true })
        {
            AssertRefused(await ContentsAsync("graymoon.json", asBase64));
            AssertRefused(await ContentsAsync("nowhere.txt", asBase64));
        }

        AssertRefused(await UnstagedAsync("graymoon.json"));
    }

    [FileLinkFact]
    public async Task A_link_to_a_file_inside_is_read_as_before()
    {
        FileLink(InRepo("link.txt"), InRepo("a.txt"));

        Assert.Equal("a\n", (await ContentsAsync("link.txt", false)).Content);
    }

    /// <summary>The first link stays inside and leads to a second one that leaves.</summary>
    [Fact]
    public async Task A_link_to_a_link_that_leaves_is_refused()
    {
        await FolderLinkAsync(InRepo("second"), _outside);
        await FolderLinkAsync(InRepo("first"), InRepo("second"));
        await FolderLinkAsync(InRepo("whole"), _repo.RepositoryPath);

        AssertRefused(await ContentsAsync("first/secret.txt", false));
        AssertRefused(await ContentsAsync("whole/second/secret.txt", false));
        Assert.Equal("a\n", (await ContentsAsync("whole/a.txt", false)).Content);
    }

    /// <summary>A junction always has a full path, so on Windows this needs a symbolic link too.</summary>
    [FileLinkFact]
    public async Task A_link_with_a_relative_target_is_judged_from_the_folder_it_is_in()
    {
        _repo.WriteFile("deep/er/b.txt", "b\n");
        Directory.CreateSymbolicLink(InRepo("deep/in"), "er");
        _links.Add(InRepo("deep/in"));
        Directory.CreateSymbolicLink(InRepo("deep/out"), Path.Combine("..", "..", "..", "outside"));
        _links.Add(InRepo("deep/out"));

        Assert.Equal("b\n", (await ContentsAsync("deep/in/b.txt", false)).Content);
        AssertRefused(await ContentsAsync("deep/out/secret.txt", false));
    }

    /// <summary>The root of a drive ends with the separator that every other folder has not.</summary>
    [Fact]
    public void A_repository_at_the_root_of_a_drive_has_its_files_inside()
    {
        var drive = Path.GetPathRoot(_root)!;

        Assert.Null(RepositoryPathContainment.GetEscapeReason(drive, InRepo("a.txt")));
        Assert.Null(RepositoryPathContainment.GetEscapeReason(drive, Path.Combine(drive, "not-there.txt")));
        Assert.Null(RepositoryPathContainment.GetEscapeReason(drive, drive));
    }

    [Fact]
    public async Task A_link_that_stays_inside_is_read_as_before()
    {
        _repo.WriteFile("inside/b.txt", "b\n");
        await FolderLinkAsync(InRepo("in"), InRepo("inside"));

        Assert.Equal(("b\n", null), ((await ContentsAsync("in/b.txt", false)).Content, (await ContentsAsync("in/b.txt", false)).ErrorMessage));
        Assert.Equal("b\n", Encoding.UTF8.GetString(Convert.FromBase64String((await ContentsAsync("in/b.txt", true)).ContentBase64!)));
        Assert.Equal((GitDiffContentState.NewFile, "b\n"), ((await UnstagedAsync("in/b.txt")).State, (await UnstagedAsync("in/b.txt")).ModifiedContent));
    }

    /// <summary>The Workspace folder has many repositories in it, and the Documents page shows all of them.</summary>
    [Fact]
    public async Task A_document_behind_a_link_into_a_repository_of_the_Workspace_is_read_as_before()
    {
        _repo.WriteFile("docs/b.md", "b\n");
        await FolderLinkAsync(Path.Combine(_root, "ws", "notes"), InRepo("docs"));
        var coordinator = new DocumentCatalogCoordinator(
            _services.Access, new DocumentDiscoveryService(new DocumentFileSystem()), TimeProvider.System, NullLogger<DocumentCatalogCoordinator>.Instance);

        var answer = await new ReadDocumentFileCommand(coordinator, _services.Access).ExecuteAsync(new ReadDocumentFileRequest
        {
            WorkspaceRoot = _root, WorkspaceName = "ws", RelativePath = "notes/b.md",
        });

        Assert.Equal("b\n", answer.Content);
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
    }

    /// <summary>The folder was in the last commit and is a link now. The binary file is the one whose length was asked.</summary>
    [Fact]
    public async Task A_folder_of_the_last_commit_that_became_a_link_shows_nothing_of_its_target()
    {
        _repo.WriteFile("lib/caf\u00e9 1.txt", "ours\n");
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(InRepo("lib")).FullName, "x.bin"), [0, 1, 2]);
        _repo.WriteFile("lib/x.txt", "ours\n");
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-q", "-m", "lib");
        Directory.Delete(InRepo("lib"), recursive: true);
        File.WriteAllBytes(Path.Combine(_outside, "x.bin"), new byte[4321]);
        File.WriteAllText(Path.Combine(_outside, "x.txt"), Secret + "\nsecond\nthird\n");
        File.WriteAllText(Path.Combine(_outside, "caf\u00e9 1.txt"), Secret + "\nsecond\n");
        foreach (var file in Directory.GetFiles(_outside))
            File.SetLastWriteTimeUtc(file, Earlier);
        await FolderLinkAsync(InRepo("lib"), _outside);
        _repo.WriteFile("a.txt", "a\nb\n");

        AssertRefused(await UnstagedAsync("lib/x.bin"));
        AssertRefused(await UnstagedAsync("lib/x.txt"));

        var status = (await Changes().GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true)).Snapshot!;
        Assert.Equal(1, status.Insertions);
        // Git on Linux has the files as deleted, and their lines are of the last commit.
        Assert.Equal(OperatingSystem.IsWindows() ? 0 : 2, status.Deletions);
        if (OperatingSystem.IsWindows())
            Assert.Null(status.Changes.Single(c => c.Path == "lib/x.txt").Stamp);
        Assert.DoesNotContain(status.Changes, c => c.Stamp?.WriteTicks == Earlier.Ticks);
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

    [FileLinkFact]
    public async Task A_file_that_is_a_link_out_adds_no_lines()
    {
        FileLink(InRepo("link.txt"), Path.Combine(_outside, "secret.txt"));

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

    [FileLinkFact]
    public async Task A_definition_that_is_a_link_out_is_named_and_not_read_when_a_folder_is_added()
    {
        var workspace = Path.Combine(_root, "ws");
        FileLink(Path.Combine(workspace, "graymoon.json"), Path.Combine(_outside, "secret.txt"));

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
            FileLink(InRepo("one"), InRepo("two"));
            FileLink(InRepo("two"), InRepo("one"));
        }

        var answer = await ContentsAsync("one/x.txt", false);

        Assert.Null(answer.Content);
        Assert.NotNull(answer.ErrorMessage);
    }

    /// <summary>Whatever stands after the prefix of the pattern is the value, so this would send any line of the file.</summary>
    [Fact]
    public async Task The_check_of_version_files_neither_sends_nor_logs_a_value_of_a_file_outside()
    {
        File.WriteAllText(Path.Combine(_outside, "app.env"), $"TOKEN={Secret}\n");
        await FolderLinkAsync(InRepo("cfg"), _outside);
        _repo.WriteFile("own.env", "TOKEN=1.0.0\n");
        var log = new CapturingLogger<CheckFileVersionsCommand>();
        CheckFileVersionsItem Item(string path) => new()
        {
            RepositoryName = "repo", FilePath = path, Pattern = "TOKEN={@repo}",
            ExpectedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["@repo"] = "9.9.9" },
        };

        var answer = await new CheckFileVersionsCommand(log).ExecuteAsync(new CheckFileVersionsRequest
        {
            WorkspaceRoot = _root, WorkspaceName = "ws", Files = [Item("cfg/app.env"), Item("cfg/nothing.env"), Item("own.env")],
        });

        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(answer));
        Assert.DoesNotContain(Secret, string.Join("\n", log.Entries));
        foreach (var refused in answer.Files!.Take(2))
        {
            Assert.Contains($"\"errorMessage\":\"{Refusal}\"", JsonSerializer.Serialize(refused));
            Assert.Equal((false, 0, 0), (refused.FileMissing, refused.TotalMatchedLines, refused.OutOfDateLines!.Count));
        }

        Assert.Contains("\"errorMessage\":null", JsonSerializer.Serialize(answer.Files![2]));
        Assert.Equal("1.0.0", Assert.Single(answer.Files![2].OutOfDateLines!).CurrentValue);
    }

    [Fact]
    public async Task The_packages_of_a_project_outside_are_not_named()
    {
        File.WriteAllText(Path.Combine(_outside, "P.csproj"), $"""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="{Secret}" Version="1.0.0" /></ItemGroup></Project>""");
        await FolderLinkAsync(InRepo("out"), _outside);

        var answer = await new ResolveGeneratedPackageReferencesCommand(new CsProjFileParser(), NullLogger<ResolveGeneratedPackageReferencesCommand>.Instance).ExecuteAsync(new ResolveGeneratedPackageReferencesRequest
        {
            WorkspaceRoot = _root, WorkspaceName = "ws",
            Files = [new ResolveGeneratedPackageReferencesItem { RepositoryName = "repo", FilePath = "out/P.csproj", Pattern = "Version=\"{Other}\" />" }],
        });

        Assert.Empty(Assert.Single(answer.Files!).Packages);
    }

    /// <summary>A shared file above several repositories, linked into one of them, would change for all.</summary>
    [FileLinkFact]
    public async Task The_update_of_dependencies_does_not_write_central_versions_outside()
    {
        const string props = """<Project><ItemGroup><PackageVersion Include="Some.Package" Version="1.0.0" /></ItemGroup></Project>""";
        const string project = """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Some.Package" Version="1.0.0" /></ItemGroup></Project>""";
        var shared = Path.Combine(_outside, "Directory.Packages.props");
        File.WriteAllText(shared, props);
        FileLink(InRepo("Directory.Packages.props"), shared);
        _repo.WriteFile("src/P.csproj", project);
        var command = new SyncRepositoryDependenciesCommand(
            new CsProjFileService(new CsProjFileParser(), new LibGit2SharpGitIgnoreService(), new GrayMoon.Common.Manifest.WorkspaceManifestFile(), _services.Access, NullLogger<CsProjFileService>.Instance),
            NullLogger<SyncRepositoryDependenciesCommand>.Instance);

        var error = await Record.ExceptionAsync(() => command.ExecuteAsync(new SyncRepositoryDependenciesRequest
        {
            WorkspaceRoot = _root, WorkspaceName = "ws", RepositoryName = "repo",
            ProjectUpdates = [new SyncRepositoryDependenciesProjectUpdate { ProjectPath = "src/P.csproj", PackageUpdates = [new PackageVersionUpdate { PackageId = "Some.Package", NewVersion = "9.9.9" }] }],
        }));

        Assert.Equal(props, File.ReadAllText(shared));
        Assert.Equal(project, _repo.ReadFile("src/P.csproj"));
        Assert.Contains(Refusal, error?.Message);
        Assert.Contains("Directory.Packages.props", error?.Message);
    }

    private async Task<InspectWorkspaceFolderResponse> InspectAsync() =>
        await new InspectWorkspaceFolderCommand(new GitCliRepositoryReader(_services.Runner, NullLogger<GitCliRepositoryReader>.Instance)).ExecuteAsync(
            new InspectWorkspaceFolderRequest { WorkspaceRoot = _root, WorkspaceName = "ws" });
}
