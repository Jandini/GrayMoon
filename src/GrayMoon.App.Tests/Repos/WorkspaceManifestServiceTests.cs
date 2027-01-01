using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.Application.Features;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Common.Manifest;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using WorkspaceRepositoryTagPinChange = GrayMoon.Application.WorkspaceManifest.WorkspaceRepositoryTagPinChange;
using WorkspaceVersionFilesStatus = GrayMoon.Application.WorkspaceManifest.WorkspaceVersionFilesStatus;

namespace GrayMoon.App.Tests.Repos;

public sealed class WorkspaceManifestServiceTests
{
    [Fact]
    public async Task Build_excludes_workspace_role_repository_and_nuget_connectors()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var github = await fixture.AddConnectorAsync("github", ConnectorType.GitHub, "https://api.github.com");
        var ghe = await fixture.AddConnectorAsync("ghe", ConnectorType.GitHub, "https://ghe.example.com/api/v3");
        await fixture.AddConnectorAsync("nuget", ConnectorType.NuGet, "https://api.nuget.org/v3/index.json");
        var workspace = await fixture.AddWorkspaceAsync("ws");
        var api = await fixture.AddRepositoryAsync(github, "Api", "https://github.com/acme/Api.git");
        var web = await fixture.AddRepositoryAsync(github, "Web", "https://github.com/acme/Web.git");
        var root = await fixture.AddRepositoryAsync(ghe, "ws-root", "https://ghe.example.com/acme/ws-root.git");
        await fixture.LinkAsync(workspace, api, WorkspaceRepositoryRole.Source);
        await fixture.LinkAsync(workspace, web, WorkspaceRepositoryRole.Source);
        await fixture.LinkAsync(workspace, root, WorkspaceRepositoryRole.Workspace);

        var manifest = await fixture.CreateService().BuildFromDatabaseAsync(workspace.WorkspaceId);

        Assert.Equal(["Api", "Web"], manifest.Repositories.Select(r => r.Name).ToArray());
        var connector = Assert.Single(manifest.Connectors);
        Assert.Equal("github", connector.Type);
        Assert.Equal("https://github.com", connector.Url);
        Assert.Equal("basic", manifest.Workspace.Profile.Type);
    }

    [Fact]
    public async Task Build_connector_url_derived_from_api_base_url()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var github = await fixture.AddConnectorAsync("github", ConnectorType.GitHub, "https://api.github.com/");
        var ghe = await fixture.AddConnectorAsync("ghe", ConnectorType.GitHub, "https://GHE.example.com/api/v3/");
        var workspace = await fixture.AddWorkspaceAsync("ws");
        var api = await fixture.AddRepositoryAsync(github, "Api", "https://github.com/acme/Api.git");
        var internalRepo = await fixture.AddRepositoryAsync(ghe, "Internal", "https://ghe.example.com/acme/Internal.git");
        await fixture.LinkAsync(workspace, api, WorkspaceRepositoryRole.Source);
        await fixture.LinkAsync(workspace, internalRepo, WorkspaceRepositoryRole.Source);

        var manifest = await fixture.CreateService().BuildFromDatabaseAsync(workspace.WorkspaceId);

        Assert.Equal(
            ["https://ghe.example.com", "https://github.com"],
            manifest.Connectors.Select(c => c.Url).ToArray());
        Assert.Equal("https://github.com", manifest.Repositories.Single(r => r.Name == "Api").ConnectorUrl);
        Assert.Equal("https://ghe.example.com", manifest.Repositories.Single(r => r.Name == "Internal").ConnectorUrl);
    }

    [Fact]
    public async Task Write_manifest_sends_WriteRepositoryFile_to_workspace_repository_root()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        fixture.Bridge.RespondWithoutFile();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();

        var result = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var sent = Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
        Assert.Equal("WriteRepositoryFile", sent.Command);
        var args = ManifestTestFixture.ToJson(sent.Args);
        Assert.Equal("graymoon.json", args.GetProperty("filePath").GetString());
        Assert.Equal("ws-root", args.GetProperty("repositoryName").GetString());
        Assert.Equal("ws-root", args.GetProperty("workspaceRepositoryName").GetString());
        Assert.Equal(ManifestTestFixture.WorkspaceRoot, args.GetProperty("workspaceRoot").GetString());
        Assert.Equal(ManifestTestFixture.WorkspaceFolder, args.GetProperty("workspaceName").GetString());
        Assert.True(args.GetProperty("onlyIfChanged").GetBoolean());

        var expected = new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId));
        Assert.Equal(expected, args.GetProperty("content").GetString());
        using var written = JsonDocument.Parse(expected);
        Assert.False(written.RootElement.GetProperty("workspace").TryGetProperty("name", out _));
    }

    [Fact]
    public async Task Write_manifest_drops_a_leftover_workspace_name()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var canonical = new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId));
        var withName = canonical.Replace(
            "\"workspace\": {",
            "\"workspace\": {\n    \"name\": \"OtherMachine\",",
            StringComparison.Ordinal);
        fixture.Bridge.RespondWithFile(withName);

        var result = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var content = ManifestTestFixture.ToJson(
            Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile").Args)
            .GetProperty("content").GetString()!;
        using var written = JsonDocument.Parse(content);
        Assert.False(written.RootElement.GetProperty("workspace").TryGetProperty("name", out _));
        Assert.Contains("\"name\": \"Api\"", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Write_manifest_keeps_tag_pins_already_in_the_file()
    {
        const string sha = "0123456789abcdef0123456789abcdef01234567";
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var databaseManifest = await service.BuildFromDatabaseAsync(workspace.WorkspaceId);
        var pinned = databaseManifest with
        {
            Repositories = databaseManifest.Repositories
                .Select(repository => repository.Name == "Api" ? repository with { Tag = "v1.0.0", Commit = sha } : repository)
                .ToList()
        };
        fixture.Bridge.RespondWithFile(ScriptedWorkerBridge.WithOtherProfile(new WorkspaceManifestFile().Serialize(pinned)));

        var result = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var written = ManifestTestFixture.ToJson(
            Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile").Args);
        var content = written.GetProperty("content").GetString();
        Assert.Contains("\"tag\": \"v1.0.0\"", content);
        Assert.Contains($"\"commit\": \"{sha}\"", content);
    }

    [Fact]
    public async Task Set_tag_pin_writes_the_tag_and_full_commit_and_a_repeat_does_not_write_again()
    {
        const string sha = "0123456789abcdef0123456789abcdef01234567";
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId)));
        var change = new WorkspaceRepositoryTagPinChange("https://github.com/acme/Api.git", "v1.0.0", sha);

        var result = await service.SetRepositoryTagPinsAsync(workspace.WorkspaceId, [change]);

        Assert.True(result.Success, result.Error);
        var written = ManifestTestFixture.ToJson(
            Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile").Args);
        var content = written.GetProperty("content").GetString()!;
        Assert.Contains("\"tag\": \"v1.0.0\"", content);
        Assert.Contains($"\"commit\": \"{sha}\"", content);
        Assert.Equal("Api", new WorkspaceManifestFile().TryParse(content, out var parsed, out var error) ? parsed!.Repositories.Single(r => r.Tag != null).Name : null);
        Assert.True(string.IsNullOrEmpty(error));

        fixture.Bridge.Sent.Clear();
        fixture.Bridge.RespondWithFile(content);
        var repeat = await service.SetRepositoryTagPinsAsync(workspace.WorkspaceId, [change]);

        Assert.True(repeat.Success, repeat.Error);
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
    }

    [Fact]
    public async Task Set_tag_pin_clear_removes_the_tag_and_commit()
    {
        const string sha = "0123456789abcdef0123456789abcdef01234567";
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var pinned = (await service.BuildFromDatabaseAsync(workspace.WorkspaceId)) with
        {
            Repositories = (await service.BuildFromDatabaseAsync(workspace.WorkspaceId)).Repositories
                .Select(repository => repository.Name == "Api" ? repository with { Tag = "v1.0.0", Commit = sha } : repository)
                .ToList()
        };
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(pinned));

        var result = await service.SetRepositoryTagPinsAsync(
            workspace.WorkspaceId,
            [new WorkspaceRepositoryTagPinChange("https://github.com/acme/Api.git", null, null)]);

        Assert.True(result.Success, result.Error);
        var content = ManifestTestFixture.ToJson(
            Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile").Args)
            .GetProperty("content").GetString();
        Assert.DoesNotContain("\"tag\"", content);
        Assert.DoesNotContain("\"commit\"", content);
    }

    [Fact]
    public async Task Set_tag_pin_fails_when_the_repository_is_not_in_the_file_and_does_not_write()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId)));

        var result = await service.SetRepositoryTagPinsAsync(
            workspace.WorkspaceId,
            [new WorkspaceRepositoryTagPinChange(
                "https://github.com/acme/Missing.git",
                "v1.0.0",
                "0123456789abcdef0123456789abcdef01234567")]);

        Assert.False(result.Success);
        Assert.Contains("Missing.git", result.Error);
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
    }

    [Fact]
    public async Task Set_tag_pin_is_noop_without_workspace_repository()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.AddWorkspaceAsync("ws");

        var result = await fixture.CreateService().SetRepositoryTagPinsAsync(
            workspace.WorkspaceId,
            [new WorkspaceRepositoryTagPinChange("https://github.com/acme/Api.git", "v1.0.0", "0123456789abcdef0123456789abcdef01234567")]);

        Assert.True(result.Success);
        Assert.Equal("No Workspace repository", result.Error);
        Assert.Empty(fixture.Bridge.Sent);
    }

    [Fact]
    public async Task Write_manifest_is_noop_without_workspace_repository()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.AddWorkspaceAsync("ws");

        var manifestResult = await fixture.CreateService().WriteAuthoritativeManifestAsync(workspace.WorkspaceId);
        var gitIgnoreResult = await fixture.CreateService().WriteManagedGitIgnoreAsync(workspace.WorkspaceId);

        Assert.True(manifestResult.Success);
        Assert.Equal("No Workspace repository", manifestResult.Error);
        Assert.True(gitIgnoreResult.Success);
        Assert.Empty(fixture.Bridge.Sent);
    }

    [Fact]
    public async Task Detect_drift_false_when_file_equals_database()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId)));

        var drift = await service.DetectDriftAsync(workspace.WorkspaceId);

        Assert.False(drift.HasDrift);
        Assert.Null(drift.ParseError);
        Assert.Null(await fixture.GetDriftTimestampAsync(workspace.WorkspaceId));
    }

    [Fact]
    public async Task Detect_drift_true_when_repository_added_in_file()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var databaseManifest = await service.BuildFromDatabaseAsync(workspace.WorkspaceId);
        var withExtra = databaseManifest with
        {
            Repositories = [.. databaseManifest.Repositories,
                new WorkspaceManifestRepository("Extra", "https://github.com/acme/Extra.git", "https://github.com")]
        };
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(withExtra));

        var drift = await service.DetectDriftAsync(workspace.WorkspaceId);

        Assert.True(drift.HasDrift);
        Assert.Equal(["Extra"], drift.AddedRepositories.ToArray());
        Assert.Empty(drift.RemovedRepositories);
        Assert.NotNull(await fixture.GetDriftTimestampAsync(workspace.WorkspaceId));
    }

    [Fact]
    public async Task Detect_drift_true_on_parse_error_with_reason()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        fixture.Bridge.RespondWithFile("{ this is not json");

        var drift = await fixture.CreateService().DetectDriftAsync(workspace.WorkspaceId);

        Assert.True(drift.HasDrift);
        Assert.False(string.IsNullOrWhiteSpace(drift.ParseError));
        Assert.NotNull(await fixture.GetDriftTimestampAsync(workspace.WorkspaceId));
    }

    [Fact]
    public async Task Detect_drift_refuses_feature_context()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync(contextIsSpecialWorkspace: false);
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.CreateService().DetectDriftAsync(workspace.WorkspaceId));

        Assert.Empty(fixture.Bridge.Sent);
    }

    [Fact]
    public async Task Detect_drift_ignores_url_formatting_differences()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var databaseManifest = await service.BuildFromDatabaseAsync(workspace.WorkspaceId);
        var reformatted = databaseManifest with
        {
            Connectors = [new WorkspaceManifestConnector("github", "https://GitHub.com/")],
            Repositories = databaseManifest.Repositories
                .Select(r => new WorkspaceManifestRepository(r.Name, "git@GitHub.com:acme/" + r.Name + ".git", "https://GitHub.com/"))
                .ToList()
        };
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(reformatted));

        var drift = await service.DetectDriftAsync(workspace.WorkspaceId);

        Assert.False(drift.HasDrift);
    }

    [Fact]
    public async Task Detect_drift_ignores_a_leftover_tools_property()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var definition = new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId));
        var withTools = definition.TrimEnd();
        var inserted = withTools.Insert(withTools.Length - 1, ",\"tools\":[\"vsCode\"]");
        fixture.Bridge.RespondWithFile(inserted + "\n");

        var drift = await service.DetectDriftAsync(workspace.WorkspaceId);

        Assert.False(drift.HasDrift);
        Assert.Null(drift.ParseError);
    }

    [Fact]
    public async Task Build_includes_configured_version_files_of_linked_repositories_only()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await fixture.AddVersionFileAsync(workspace, "Api", "src\\Directory.Packages.props", "  A={web}\r\n\r\nB={ws-root}");
        await fixture.AddVersionFileAsync(workspace, "ws-root", "tools.json", "C={api}");
        await fixture.AddVersionFileAsync(workspace, "Web", "unconfigured.txt", pattern: null);

        var manifest = await fixture.CreateService().BuildFromDatabaseAsync(workspace.WorkspaceId);

        Assert.NotNull(manifest.VersionFiles);
        Assert.Equal(
            ["Api:src/Directory.Packages.props", "ws-root:tools.json"],
            manifest.VersionFiles.Select(f => $"{f.Repository}:{f.Path}").ToArray());
        Assert.Equal(["A={web}", "B={ws-root}"], manifest.VersionFiles[0].Pattern.ToArray());
    }

    [Fact]
    public async Task Build_has_no_version_files_when_none_are_configured()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();

        var manifest = await fixture.CreateService().BuildFromDatabaseAsync(workspace.WorkspaceId);

        Assert.Null(manifest.VersionFiles);
    }

    [Fact]
    public async Task Write_version_files_changes_only_version_files_and_a_repeat_does_not_write_again()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        // The file lists a repository the database does not have: it must survive, only versionFiles is replaced.
        var databaseManifest = await service.BuildFromDatabaseAsync(workspace.WorkspaceId);
        var fileManifest = databaseManifest with
        {
            Repositories = [.. databaseManifest.Repositories,
                new WorkspaceManifestRepository("Extra", "https://github.com/acme/Extra.git", "https://github.com")],
            VersionFiles = [new WorkspaceManifestVersionFile("Web", "old.props", ["OLD={api}"])],
        };
        var onDisk = new WorkspaceManifestFile().Serialize(fileManifest);
        fixture.Bridge.RespondWithFile(onDisk);
        await fixture.AddVersionFileAsync(workspace, "Api", "src/a.props", "A={web}");

        var result = await service.WriteVersionFilesAsync(workspace.WorkspaceId, WorkspaceLocalSettings.Hash(onDisk));

        Assert.True(result.Success, result.Error);
        var content = ManifestTestFixture.ToJson(
            Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile").Args)
            .GetProperty("content").GetString()!;
        Assert.True(new WorkspaceManifestFile().TryParse(content, out var written, out _));
        Assert.Contains(written!.Repositories, r => r.Name == "Extra");
        var file = Assert.Single(written.VersionFiles!);
        Assert.Equal("src/a.props", file.Path);

        fixture.Bridge.Sent.Clear();
        fixture.Bridge.RespondWithFile(content);
        var repeat = await service.WriteVersionFilesAsync(workspace.WorkspaceId, WorkspaceLocalSettings.Hash(content));

        Assert.True(repeat.Success, repeat.Error);
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
    }

    [Fact]
    public async Task Write_version_files_fails_without_a_definition_and_is_noop_without_workspace_repository()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var bare = await fixture.AddWorkspaceAsync("bare");

        var noRepository = await fixture.CreateService().WriteVersionFilesAsync(bare.WorkspaceId, expectedSha256: null);

        Assert.True(noRepository.Success);
        Assert.Empty(fixture.Bridge.Sent);

        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        fixture.Bridge.Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { errorMessage = "File not found: graymoon.json" }, null)
            : new WorkerCommandResponse(true, new { success = true }, null);

        var missing = await fixture.CreateService().WriteVersionFilesAsync(workspace.WorkspaceId, expectedSha256: null);

        Assert.False(missing.Success);
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
    }

    [Fact]
    public async Task Merge_version_files_adds_files_replaces_patterns_keeps_others_and_skips_unknown_repositories()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await fixture.AddVersionFileAsync(workspace, "Api", "src/a.props", "A={old}");
        await fixture.AddVersionFileAsync(workspace, "Web", "kept.props", "K={api}");

        var skipped = await fixture.CreateService().MergeVersionFilesIntoDatabaseAsync(
            workspace.WorkspaceId,
            [
                new WorkspaceManifestVersionFile("Api", "src/a.props", ["A={web}"]),
                new WorkspaceManifestVersionFile("ws-root", "tools/versions.json", ["T={api}", "U={web}"]),
                new WorkspaceManifestVersionFile("Missing", "x.props", ["X={api}"]),
            ]);

        Assert.Equal(["Missing/x.props"], skipped.ToArray());
        await using var db = new AppDbContext(fixture.Options);
        var configs = await db.WorkspaceFileVersionConfigs
            .AsNoTracking()
            .Include(c => c.File).ThenInclude(f => f!.Repository)
            .ToListAsync();
        var byPath = configs.ToDictionary(c => $"{c.File!.Repository!.RepositoryName}:{c.File.FilePath}", c => c.VersionPattern);
        Assert.Equal(3, byPath.Count);
        Assert.Equal("A={web}", byPath["Api:src/a.props"]);
        Assert.Equal("K={api}", byPath["Web:kept.props"]);
        Assert.Equal("T={api}\nU={web}", byPath["ws-root:tools/versions.json"]);
        Assert.Equal("versions.json", configs.Single(c => c.File!.FilePath == "tools/versions.json").File!.FileName);
    }

    [Fact]
    public async Task Merge_from_definition_reads_only_the_workspace_repository_and_imports_its_version_files()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var fileManifest = (await service.BuildFromDatabaseAsync(workspace.WorkspaceId)) with
        {
            VersionFiles = [new WorkspaceManifestVersionFile("Api", "src/a.props", ["A={web}"])],
        };
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(fileManifest));

        var result = await service.MergeVersionFilesFromDefinitionAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var read = Assert.Single(fixture.Bridge.Sent);
        Assert.Equal("GetFileContents", read.Command);
        var args = ManifestTestFixture.ToJson(read.Args);
        Assert.Equal("ws-root", args.GetProperty("repositoryName").GetString());
        Assert.Equal("graymoon.json", args.GetProperty("filePath").GetString());
        await using var db = new AppDbContext(fixture.Options);
        var config = Assert.Single(await db.WorkspaceFileVersionConfigs.AsNoTracking().ToListAsync());
        Assert.Equal("A={web}", config.VersionPattern);
    }

    [Fact]
    public async Task Merge_from_definition_does_nothing_without_workspace_repository_or_definition()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var bare = await fixture.AddWorkspaceAsync("bare");

        var noRepository = await fixture.CreateService().MergeVersionFilesFromDefinitionAsync(bare.WorkspaceId);

        Assert.True(noRepository.Success);
        Assert.Empty(fixture.Bridge.Sent);

        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        fixture.Bridge.Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { errorMessage = "File not found: graymoon.json" }, null)
            : new WorkerCommandResponse(true, new { success = true }, null);

        var missing = await fixture.CreateService().MergeVersionFilesFromDefinitionAsync(workspace.WorkspaceId);

        Assert.True(missing.Success, missing.Error);
        await using var db = new AppDbContext(fixture.Options);
        Assert.Empty(await db.WorkspaceFileVersionConfigs.ToListAsync());
    }

    [Fact]
    public async Task Write_manifest_keeps_the_version_files_of_an_existing_definition_as_they_are_on_disk()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var fileManifest = (await service.BuildFromDatabaseAsync(workspace.WorkspaceId)) with
        {
            VersionFiles =
            [
                new WorkspaceManifestVersionFile("Missing", "x.props", ["X={api}"]),
                new WorkspaceManifestVersionFile("Api", "src/a.props", ["EDITED={web}"]),
            ],
        };
        // GrayMoon still has the old pattern; a repository or profile change must not put it back over the edit.
        await fixture.AddVersionFileAsync(workspace, "Api", "src/a.props", "A={web}");
        fixture.Bridge.RespondWithFile(ScriptedWorkerBridge.WithOtherProfile(new WorkspaceManifestFile().Serialize(fileManifest)));

        var result = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var content = ManifestTestFixture.ToJson(
            Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile").Args)
            .GetProperty("content").GetString()!;
        Assert.True(new WorkspaceManifestFile().TryParse(content, out var written, out _));
        Assert.Equal(["Api:EDITED={web}", "Missing:X={api}"], written!.VersionFiles!.Select(f => $"{f.Repository}:{f.PatternText()}").ToArray());
    }

    [Fact]
    public async Task Check_version_files_names_what_differs_and_ignores_unlinked_repositories_order_and_line_endings()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        await fixture.AddVersionFileAsync(workspace, "Api", "src\\same.props", "S={web}\r\nT={web}");
        await fixture.AddVersionFileAsync(workspace, "Api", "changed.props", "A={web}");
        await fixture.AddVersionFileAsync(workspace, "Web", "gone.props", "G={api}");
        var onDisk = await fixture.SerializeWithVersionFilesAsync(
            service, workspace,
            new WorkspaceManifestVersionFile("Web", "new.props", ["N={api}"]),
            new WorkspaceManifestVersionFile("Missing", "x.props", ["X={api}"]),
            new WorkspaceManifestVersionFile("Api", "changed.props", ["B={web}"]),
            new WorkspaceManifestVersionFile("Api", "src/same.props", ["S={web}", "T={web}"]));
        fixture.Bridge.RespondWithFile(onDisk);

        var state = await service.CheckVersionFilesAsync(workspace.WorkspaceId);

        Assert.Equal(WorkspaceVersionFilesStatus.Differs, state.Status);
        Assert.False(state.AllowsChanges);
        Assert.Equal(["Api/changed.props"], state.Changed.ToArray());
        Assert.Equal(["Web/new.props"], state.OnlyOnDisk.ToArray());
        Assert.Equal(["Web/gone.props"], state.OnlyInGrayMoon.ToArray());
        Assert.Equal(WorkspaceLocalSettings.Hash(onDisk), state.Sha256);
        Assert.Equal(
            "Changed: Api/changed.props. Only on disk: Web/new.props. Only in GrayMoon: Web/gone.props.",
            state.DescribeDifferences());
    }

    [Fact]
    public async Task Check_version_files_reports_no_repository_a_missing_and_an_invalid_definition()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var bare = await fixture.AddWorkspaceAsync("bare");
        Assert.True((await fixture.CreateService().CheckVersionFilesAsync(bare.WorkspaceId)).AllowsChanges);

        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        fixture.Bridge.Handler = (_, _) => new WorkerCommandResponse(true, new { errorMessage = "File not found: graymoon.json" }, null);
        var missing = await fixture.CreateService().CheckVersionFilesAsync(workspace.WorkspaceId);
        Assert.Equal(WorkspaceVersionFilesStatus.Missing, missing.Status);

        fixture.Bridge.RespondWithFile("{ not json");
        var invalid = await fixture.CreateService().CheckVersionFilesAsync(workspace.WorkspaceId);
        Assert.Equal(WorkspaceVersionFilesStatus.Unreadable, invalid.Status);
        Assert.False(string.IsNullOrWhiteSpace(invalid.Error));
        Assert.False(invalid.AllowsChanges);
    }

    [Fact]
    public async Task Reload_version_files_applies_additions_changes_and_removals_and_keeps_the_files()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        await fixture.AddVersionFileAsync(workspace, "Api", "changed.props", "A={web}");
        await fixture.AddVersionFileAsync(workspace, "Web", "gone.props", "G={api}");
        fixture.Bridge.RespondWithFile(await fixture.SerializeWithVersionFilesAsync(
            service, workspace,
            new WorkspaceManifestVersionFile("Api", "changed.props", ["B={web}"]),
            new WorkspaceManifestVersionFile("Web", "new.props", ["N={api}"])));

        var result = await service.ReloadVersionFilesFromDefinitionAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        Assert.Equal(WorkspaceVersionFilesStatus.InSync, (await service.CheckVersionFilesAsync(workspace.WorkspaceId)).Status);
        await using var db = new AppDbContext(fixture.Options);
        Assert.Equal(
            ["B={web}", "N={api}"],
            await db.WorkspaceFileVersionConfigs.Select(c => c.VersionPattern).OrderBy(p => p).ToArrayAsync());
        Assert.Contains(await db.WorkspaceFiles.ToListAsync(), f => f.FilePath == "gone.props");
    }

    [Fact]
    public async Task Reload_version_files_removes_every_configuration_when_the_definition_lists_none()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(await fixture.SerializeWithVersionFilesAsync(service, workspace));
        await fixture.AddVersionFileAsync(workspace, "Api", "a.props", "A={web}");

        var result = await service.ReloadVersionFilesFromDefinitionAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        await using var db = new AppDbContext(fixture.Options);
        Assert.Empty(await db.WorkspaceFileVersionConfigs.ToListAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ not json")]
    public async Task Reload_version_files_removes_nothing_when_the_definition_cannot_be_read(string? content)
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await fixture.AddVersionFileAsync(workspace, "Api", "a.props", "A={web}");
        fixture.Bridge.Handler = (_, _) => content is null
            ? new WorkerCommandResponse(true, new { errorMessage = "File not found: graymoon.json" }, null)
            : new WorkerCommandResponse(true, new { content }, null);

        var result = await fixture.CreateService().ReloadVersionFilesFromDefinitionAsync(workspace.WorkspaceId);

        Assert.False(result.Success);
        await using var db = new AppDbContext(fixture.Options);
        Assert.Equal("A={web}", Assert.Single(await db.WorkspaceFileVersionConfigs.ToListAsync()).VersionPattern);
    }

    [Fact]
    public async Task Write_version_files_does_not_overwrite_an_edit_made_after_the_check()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(await fixture.SerializeWithVersionFilesAsync(service, workspace));
        var check = await service.CheckVersionFilesAsync(workspace.WorkspaceId);
        await fixture.AddVersionFileAsync(workspace, "Api", "a.props", "A={web}");

        // Edited before the write reads the file.
        var edited = await fixture.SerializeWithVersionFilesAsync(
            service, workspace, new WorkspaceManifestVersionFile("Web", "outside.props", ["O={api}"]));
        fixture.Bridge.RespondWithFile(edited);
        var beforeRead = await service.WriteVersionFilesAsync(workspace.WorkspaceId, check.Sha256);

        Assert.False(beforeRead.Success);
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");

        // Edited between the read and the write: the Worker compares the hash it is sent and refuses.
        fixture.Bridge.Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { content = edited }, null)
            : new WorkerCommandResponse(false, new { success = false, conflict = true, currentSha256 = "other" }, "conflict");
        var afterRead = await service.WriteVersionFilesAsync(workspace.WorkspaceId, WorkspaceLocalSettings.Hash(edited));

        Assert.False(afterRead.Success);
        Assert.Equal(WorkspaceManifestService.DefinitionChangedOnDiskMessage, afterRead.Error);
        var write = Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
        Assert.Equal(WorkspaceLocalSettings.Hash(edited), ManifestTestFixture.ToJson(write.Args).GetProperty("expectedSha256").GetString());
    }

    [Fact]
    public async Task Write_version_files_accepts_a_definition_with_a_byte_order_mark()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var onDisk = await fixture.SerializeWithVersionFilesAsync(service, workspace);
        await fixture.AddVersionFileAsync(workspace, "Api", "a.props", "A={web}");
        // The Worker hashes the bytes with the mark, and returns the text without it.
        var bytesSha = WorkspaceLocalSettings.Hash("\uFEFF" + onDisk);
        fixture.Bridge.Handler = (command, args) =>
            command == "GetFileContents"
                ? new WorkerCommandResponse(true, new { content = onDisk }, null)
                : ManifestTestFixture.ToJson(args).GetProperty("expectedSha256").GetString() == bytesSha
                    ? new WorkerCommandResponse(true, new { success = true, written = true }, null)
                    : new WorkerCommandResponse(false, new { success = false, conflict = true, currentSha256 = bytesSha }, "conflict");

        var result = await service.WriteVersionFilesAsync(workspace.WorkspaceId, WorkspaceLocalSettings.Hash(onDisk));

        Assert.True(result.Success, result.Error);
    }

    [Fact]
    public async Task Write_manifest_does_not_store_recent_open_in_tools()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        fixture.Bridge.RespondWithoutFile();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();

        var result = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var write = Assert.Single(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
        var content = ManifestTestFixture.ToJson(write.Args).GetProperty("content").GetString();
        using var doc = JsonDocument.Parse(content!);
        Assert.False(doc.RootElement.TryGetProperty("tools", out _));
        Assert.False(doc.RootElement.TryGetProperty("Tools", out _));
    }
}

/// <summary>Records every Worker command and answers from a script; shared by the Workspace repository tests.</summary>
internal sealed class ScriptedWorkerBridge : IWorkerBridge
{
    public bool IsWorkerConnected { get; set; } = true;

    /// <summary>Simulates a Worker that cannot run normal commands (for example a version mismatch).</summary>
    public string? UnavailableReason { get; set; }

    public string? GetUnavailableReason() => UnavailableReason ?? (IsWorkerConnected ? null : "Worker not connected.");

    public List<(string Command, object Args)> Sent { get; } = [];

    /// <summary>The token of each command in <see cref="Sent"/>.</summary>
    public List<CancellationToken> Tokens { get; } = [];

    public Func<string, object, WorkerCommandResponse> Handler { get; set; } =
        (_, _) => new WorkerCommandResponse(true, new { success = true, removed = true }, null);

    public Task<WorkerCommandResponse> SendCommandAsync(string command, object args, CancellationToken cancellationToken = default)
    {
        Sent.Add((command, args));
        Tokens.Add(cancellationToken);
        return Task.FromResult(WorkerAnswers.AsSent(Handler(command, args)));
    }

    /// <summary>Answers every GetFileContents with <paramref name="content"/> and every other command with success.</summary>
    public void RespondWithFile(string content) =>
        Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { content }, null)
            : new WorkerCommandResponse(true, new { success = true, written = true, removed = true }, null);

    /// <summary>The checkout has no file; every write succeeds.</summary>
    public void RespondWithoutFile() =>
        Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { errorMessage = "File not found" }, null)
            : new WorkerCommandResponse(true, new { success = true, written = true }, null);

    /// <summary>
    /// <paramref name="definition"/> as it was before the profile of the seeded Workspace changed, so a write has something
    /// to do: a definition that is equal already is not written.
    /// </summary>
    public static string WithOtherProfile(string definition)
    {
        Assert.Contains("\"type\": \"basic\"", definition, StringComparison.Ordinal);
        return definition.Replace("\"type\": \"basic\"", "\"type\": \"dotnet\"", StringComparison.Ordinal);
    }
}

internal sealed class FakeFeatureContextResolver(bool isSpecialWorkspace = true) : IWorkspaceFeatureContextResolver
{
    public Task<WorkspaceFeatureContextId> GetOrCreateSpecialWorkspaceContextIdAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WorkspaceFeatureContextId(1));

    public Task<WorkspaceFeatureContextInfo> GetRequiredAsync(WorkspaceFeatureContextId contextId, int? expectedWorkspaceId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WorkspaceFeatureContextInfo
        {
            ContextId = contextId,
            WorkspaceId = expectedWorkspaceId ?? 0,
            IsSpecialWorkspace = isSpecialWorkspace,
        });

    public Task<IReadOnlyList<WorkspaceFeatureContextInfo>> ListForWorkspaceAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WorkspaceFeatureContextInfo>>(
            [new WorkspaceFeatureContextInfo { ContextId = new WorkspaceFeatureContextId(1), WorkspaceId = workspaceId, IsSpecialWorkspace = isSpecialWorkspace }]);
}

/// <summary>Path resolver that reads the Workspace-role repository name from the database like the real one.</summary>
internal sealed class FakeWorkspacePathResolver(IDbContextFactory<AppDbContext> dbContextFactory) : IWorkspaceContextPathResolver
{
    public Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public async Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // The fake has a single special context per test database, so the first Workspace-role link is the one.
        var name = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(l => l.Role == WorkspaceRepositoryRole.Workspace)
            .Select(l => l.Repository!.RepositoryName)
            .FirstOrDefaultAsync(cancellationToken);
        return new WorkerWorkspaceArgs(ManifestTestFixture.WorkspaceRoot, ManifestTestFixture.WorkspaceFolder, name);
    }
}

internal sealed class ManifestTestFixture : IAsyncDisposable
{
    public const string WorkspaceRoot = "C:\\work";
    public const string WorkspaceFolder = "ws";

    private readonly SqliteConnection _connection;
    private readonly bool _contextIsSpecialWorkspace;

    public DbContextOptions<AppDbContext> Options { get; }

    public IDbContextFactory<AppDbContext> Factory { get; }

    public ScriptedWorkerBridge Bridge { get; } = new();

    private ManifestTestFixture(SqliteConnection connection, DbContextOptions<AppDbContext> options, bool contextIsSpecialWorkspace)
    {
        _connection = connection;
        _contextIsSpecialWorkspace = contextIsSpecialWorkspace;
        Options = options;
        Factory = new GitChangesTestDbContext.TestDbContextFactory(options);
    }

    public static async Task<ManifestTestFixture> CreateAsync(bool contextIsSpecialWorkspace = true)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var db = new AppDbContext(options))
            await db.Database.CreateSchemaAsync();
        return new ManifestTestFixture(connection, options, contextIsSpecialWorkspace);
    }

    public WorkspaceManifestService CreateService() => new(
        Factory,
        new WorkspaceManifestFile(),
        Bridge,
        new FakeWorkspacePathResolver(Factory),
        new FakeFeatureContextResolver(_contextIsSpecialWorkspace),
        NullLogger<WorkspaceManifestService>.Instance);

    /// <summary>The service with this computer's settings (graymoon.local.json) wired to <paramref name="localSettings"/>.</summary>
    public WorkspaceManifestService CreateService(WorkspaceLocalSettings localSettings) => new(
        Factory,
        new WorkspaceManifestFile(),
        Bridge,
        new FakeWorkspacePathResolver(Factory),
        new FakeFeatureContextResolver(_contextIsSpecialWorkspace),
        NullLogger<WorkspaceManifestService>.Instance,
        localSettings);

    /// <summary>The definition of the Workspace with exactly these version files, as it would be on disk.</summary>
    public async Task<string> SerializeWithVersionFilesAsync(
        WorkspaceManifestService service, Workspace workspace, params WorkspaceManifestVersionFile[] versionFiles) =>
        new WorkspaceManifestFile().Serialize(
            (await service.BuildFromDatabaseAsync(workspace.WorkspaceId)) with { VersionFiles = versionFiles.Length > 0 ? versionFiles : null });

    public static JsonElement ToJson(object value) => JsonSerializer.SerializeToElement(value);

    public async Task<Connector> AddConnectorAsync(string name, ConnectorType type, string apiBaseUrl)
    {
        await using var db = new AppDbContext(Options);
        var connector = new Connector
        {
            ConnectorName = name,
            ConnectorType = type,
            ApiBaseUrl = apiBaseUrl,
            IsActive = true,
            IsHealthy = true,
        };
        db.Connectors.Add(connector);
        await db.SaveChangesAsync();
        return connector;
    }

    public async Task<Workspace> AddWorkspaceAsync(string name)
    {
        await using var db = new AppDbContext(Options);
        var workspace = new Workspace
        {
            Name = name,
            Type = WorkspaceType.Basic,
            VersioningMode = WorkspaceVersioningMode.None,
            CiProvider = WorkspaceCiProvider.None,
        };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync();
        return workspace;
    }

    public async Task<Repository> AddRepositoryAsync(Connector connector, string name, string cloneUrl)
    {
        await using var db = new AppDbContext(Options);
        var repository = new Repository
        {
            ConnectorId = connector.ConnectorId,
            RepositoryName = name,
            CloneUrl = cloneUrl,
        };
        db.Repositories.Add(repository);
        await db.SaveChangesAsync();
        return repository;
    }

    public async Task<WorkspaceRepositoryLink> LinkAsync(Workspace workspace, Repository repository, WorkspaceRepositoryRole role)
    {
        await using var db = new AppDbContext(Options);
        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = workspace.WorkspaceId,
            RepositoryId = repository.RepositoryId,
            Role = role,
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();
        return link;
    }

    /// <summary>Workspace "ws" with Source repositories Api and Web (github.com) and Workspace repository ws-root.</summary>
    public async Task<Workspace> SeedWorkspaceWithRootRepositoryAsync()
    {
        var github = await AddConnectorAsync("github", ConnectorType.GitHub, "https://api.github.com");
        var workspace = await AddWorkspaceAsync(WorkspaceFolder);
        var api = await AddRepositoryAsync(github, "Api", "https://github.com/acme/Api.git");
        var web = await AddRepositoryAsync(github, "Web", "https://github.com/acme/Web.git");
        var root = await AddRepositoryAsync(github, "ws-root", "https://github.com/acme/ws-root.git");
        await LinkAsync(workspace, api, WorkspaceRepositoryRole.Source);
        await LinkAsync(workspace, web, WorkspaceRepositoryRole.Source);
        await LinkAsync(workspace, root, WorkspaceRepositoryRole.Workspace);
        return workspace;
    }

    /// <summary>Adds a Workspace file of the named repository, with a version configuration unless <paramref name="pattern"/> is null.</summary>
    public async Task AddVersionFileAsync(Workspace workspace, string repositoryName, string filePath, string? pattern)
    {
        await using var db = new AppDbContext(Options);
        var repositoryId = await db.Repositories
            .Where(r => r.RepositoryName == repositoryName)
            .Select(r => r.RepositoryId)
            .SingleAsync();
        var file = new WorkspaceFile
        {
            WorkspaceId = workspace.WorkspaceId,
            RepositoryId = repositoryId,
            FileName = Path.GetFileName(filePath.Replace('\\', '/')),
            FilePath = filePath,
        };
        db.WorkspaceFiles.Add(file);
        if (pattern is not null)
            db.WorkspaceFileVersionConfigs.Add(new WorkspaceFileVersionConfig { File = file, VersionPattern = pattern });
        await db.SaveChangesAsync();
    }

    public async Task<DateTime?> GetDriftTimestampAsync(int workspaceId)
    {
        await using var db = new AppDbContext(Options);
        return await db.Workspaces
            .AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => w.ManifestDriftDetectedAt)
            .SingleAsync();
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}
