using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Manifest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Sync;

/// <summary>
/// Issue 590: a repository the Workspace definition lists and the Workspace does not have is added when GrayMoon can
/// reach it, and otherwise stays on the drift banner with the reason. Every test starts from the seeded Workspace
/// "ws" (Source repositories Api and Web, Workspace repository ws-root, connector github.com).
/// </summary>
public sealed class WorkspaceIncomingRepositoriesTests
{
    private const string ExtraUrl = "https://github.com/acme/Extra.git";
    private const string GitHubUrl = "https://github.com";

    [Fact]
    public async Task A_known_repository_is_linked_with_the_read_only_state_of_the_definition_and_without_a_fetch()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var extra = await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Extra", ExtraUrl);
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl, Reference: true));
        var refresher = new FakeRefresher();

        var result = await Create(fixture, refresher).AddAsync(workspace.WorkspaceId);

        Assert.Equal([extra.RepositoryId], result.AddedRepositoryIds);
        Assert.Equal(["acme/Extra"], result.AddedNames);
        Assert.Empty(result.NotAdded);
        Assert.Empty(result.Warnings);
        Assert.Equal(0, refresher.Calls);

        var link = await LinkAsync(fixture, workspace, extra.RepositoryId);
        Assert.NotNull(link);
        Assert.Equal(WorkspaceRepositoryRole.Source, link.Role);
        Assert.True(link.IsReference);
        Assert.Equal(RepoSyncStatus.NeedsSync, link.SyncStatus);

        // The new folder is ignored by the Workspace repository; graymoon.json itself is never written.
        var written = fixture.Bridge.Sent
            .Where(sent => sent.Command == "WriteRepositoryFile")
            .Select(sent => ManifestTestFixture.ToJson(sent.Args).GetProperty("filePath").GetString())
            .ToList();
        Assert.Equal([".gitignore"], written);

        // The file and the Workspace agree again, so the banner goes.
        Assert.Null(await fixture.GetDriftTimestampAsync(workspace.WorkspaceId));
    }

    [Fact]
    public async Task When_only_one_of_two_listed_repositories_can_be_added_the_other_stays_in_the_shared_files()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var extra = await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Extra", ExtraUrl);
        var built = await fixture.CreateService().BuildFromDatabaseAsync(workspace.WorkspaceId);
        var disk = new SharedFilesDisk(fixture.Bridge);
        disk.Seed(ManifestTestFixture.WorkspaceFolder, built with
        {
            Repositories =
            [
                .. built.Repositories,
                new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl),
                new WorkspaceManifestRepository("Other", "https://github.com/acme/Other.git", GitHubUrl),
            ],
        });
        var before = disk.Snapshot();

        var result = await Create(fixture, new FakeRefresher()).AddAsync(workspace.WorkspaceId);

        Assert.Equal([extra.RepositoryId], result.AddedRepositoryIds);
        Assert.Equal(["acme/Other"], result.NotAdded.Select(n => n.Name));
        Assert.Equal(["Api", "Extra", "Other", "Web"], disk.IgnoredNames());
        Assert.Equal(before, disk.Files);
    }

    [Fact]
    public async Task An_unknown_repository_is_fetched_and_then_linked()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var github = await GitHubConnectorAsync(fixture);
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl));
        var refresher = new FakeRefresher
        {
            OnRefresh = async progress =>
            {
                await fixture.AddRepositoryAsync(github, "Extra", ExtraUrl);
                progress?.Report(4);
            },
        };
        var progress = new RecordingProgress();

        var result = await Create(fixture, refresher).AddAsync(workspace.WorkspaceId, progress: progress);

        Assert.Equal(1, refresher.Calls);
        var addedId = Assert.Single(result.AddedRepositoryIds);
        var link = await LinkAsync(fixture, workspace, addedId);
        Assert.NotNull(link);
        Assert.False(link.IsReference);
        Assert.Equal(
            [WorkspaceIncomingRepositories.FetchingMessage, "Fetched 4 repositories", "Adding missing repositories..."],
            progress.Messages);
    }

    [Fact]
    public async Task Without_a_connector_for_the_host_nothing_is_fetched_or_added_and_the_banner_says_why()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await DefinitionListsAsync(fixture, workspace,
            new WorkspaceManifestRepository("Extra", "https://ghe.example.com/acme/Extra.git", "https://ghe.example.com"));
        var refresher = new FakeRefresher();
        var service = Create(fixture, refresher);

        var result = await service.AddAsync(workspace.WorkspaceId);

        Assert.Equal(0, refresher.Calls);
        Assert.Empty(result.AddedRepositoryIds);
        var notAdded = Assert.Single(result.NotAdded);
        Assert.Equal("acme/Extra", notAdded.Name);
        Assert.Equal(WorkspaceIncomingRepositories.NoConnectorReason("ghe.example.com"), notAdded.Reason);

        // The Workspace keeps what it had, nothing was written to disk, and the banner stays.
        Assert.Equal(3, await LinkCountAsync(fixture, workspace));
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
        Assert.NotNull(await fixture.GetDriftTimestampAsync(workspace.WorkspaceId));

        var drift = await fixture.CreateService().DetectDriftAsync(workspace.WorkspaceId);
        Assert.Equal(
            "acme/Extra could not be added: no active connector for ghe.example.com is configured.",
            await service.DescribeAsync(workspace.WorkspaceId, drift));
    }

    [Fact]
    public async Task A_repository_the_connector_does_not_return_is_not_added()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl));
        var refresher = new FakeRefresher();

        var result = await Create(fixture, refresher).AddAsync(workspace.WorkspaceId);

        Assert.Equal(1, refresher.Calls);
        Assert.Empty(result.AddedRepositoryIds);
        Assert.Equal(WorkspaceIncomingRepositories.NotReturnedReason("github.com"), Assert.Single(result.NotAdded).Reason);
        Assert.Equal(3, await LinkCountAsync(fixture, workspace));
    }

    [Fact]
    public async Task A_connector_that_failed_in_the_fetch_is_named_as_the_reason()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var github = await GitHubConnectorAsync(fixture);
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl));
        var refresher = new FakeRefresher
        {
            OnRefresh = async _ =>
            {
                await using var db = new AppDbContext(fixture.Options);
                await db.Connectors
                    .Where(c => c.ConnectorId == github.ConnectorId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.Status, "Error")
                        .SetProperty(c => c.LastError, "Bad credentials."));
            },
        };

        var result = await Create(fixture, refresher).AddAsync(workspace.WorkspaceId);

        Assert.Equal(
            WorkspaceIncomingRepositories.ConnectorErrorReason("github", "Bad credentials"),
            Assert.Single(result.NotAdded).Reason);
    }

    [Fact]
    public async Task A_fetch_that_throws_is_the_reason_and_does_not_fail_the_step()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl));
        var refresher = new FakeRefresher { OnRefresh = _ => throw new HttpRequestException("No such host is known.") };

        var result = await Create(fixture, refresher).AddAsync(workspace.WorkspaceId);

        Assert.Equal(
            WorkspaceIncomingRepositories.FetchFailedReason("No such host is known"),
            Assert.Single(result.NotAdded).Reason);
        Assert.Equal(3, await LinkCountAsync(fixture, workspace));
    }

    [Fact]
    public async Task While_a_Feature_exists_nothing_is_fetched_or_added()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var extra = await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Extra", ExtraUrl);
        await DefinitionListsAsync(fixture, workspace,
            new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl),
            new WorkspaceManifestRepository("Other", "https://github.com/acme/Other.git", GitHubUrl));
        await using (var db = new AppDbContext(fixture.Options))
        {
            db.WorkspaceFeatures.Add(new WorkspaceFeature
            {
                WorkspaceId = workspace.WorkspaceId,
                Name = "feature-y",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var refresher = new FakeRefresher();
        var service = Create(fixture, refresher);

        var result = await service.AddAsync(workspace.WorkspaceId);

        Assert.Equal(0, refresher.Calls);
        Assert.Empty(result.AddedRepositoryIds);
        Assert.Equal(["acme/Extra", "acme/Other"], result.NotAdded.Select(n => n.Name));
        Assert.All(result.NotAdded, n => Assert.Equal(WorkspaceIncomingRepositories.FeatureExistsReason, n.Reason));
        Assert.Null(await LinkAsync(fixture, workspace, extra.RepositoryId));

        var drift = await fixture.CreateService().DetectDriftAsync(workspace.WorkspaceId);
        Assert.Equal(
            $"acme/Extra, acme/Other could not be added: {WorkspaceIncomingRepositories.FeatureExistsReason}",
            await service.DescribeAsync(workspace.WorkspaceId, drift));
    }

    [Fact]
    public async Task The_Workspace_repository_listed_as_its_own_Source_is_never_added_or_named()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await DefinitionListsAsync(fixture, workspace,
            new WorkspaceManifestRepository("ws-root", "https://github.com/acme/ws-root.git", GitHubUrl));
        var refresher = new FakeRefresher();
        var service = Create(fixture, refresher);

        var result = await service.AddAsync(workspace.WorkspaceId);

        Assert.Equal(0, refresher.Calls);
        Assert.Empty(result.AddedRepositoryIds);
        Assert.Empty(result.NotAdded);
        Assert.Equal(3, await LinkCountAsync(fixture, workspace));
        var drift = await fixture.CreateService().DetectDriftAsync(workspace.WorkspaceId);
        Assert.Null(await service.DescribeAsync(workspace.WorkspaceId, drift));
    }

    [Fact]
    public async Task A_folder_name_that_is_taken_is_not_added_a_second_time()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var fork = await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Api", "https://github.com/other/Api.git");
        await DefinitionListsAsync(fixture, workspace,
            new WorkspaceManifestRepository("Api", "https://github.com/other/Api.git", GitHubUrl));

        var result = await Create(fixture, new FakeRefresher()).AddAsync(workspace.WorkspaceId);

        Assert.Empty(result.AddedRepositoryIds);
        Assert.Equal(WorkspaceIncomingRepositories.FolderNameTakenReason("Api"), Assert.Single(result.NotAdded).Reason);
        Assert.Null(await LinkAsync(fixture, workspace, fork.RepositoryId));
    }

    [Fact]
    public async Task An_operation_that_did_not_handle_the_Workspace_repository_does_not_read_the_definition()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var extra = await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Extra", ExtraUrl);
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl));
        int apiId;
        await using (var db = new AppDbContext(fixture.Options))
            apiId = await db.Repositories.Where(r => r.RepositoryName == "Api").Select(r => r.RepositoryId).SingleAsync();
        fixture.Bridge.Sent.Clear();

        var result = await Create(fixture, new FakeRefresher()).AddAsync(workspace.WorkspaceId, handledRepositoryIds: [apiId]);

        Assert.Same(IncomingRepositoriesResult.None, result);
        Assert.Empty(fixture.Bridge.Sent);
        Assert.Null(await LinkAsync(fixture, workspace, extra.RepositoryId));
    }

    [Fact]
    public async Task The_version_files_of_an_added_repository_are_imported()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var extra = await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Extra", ExtraUrl);
        await DefinitionListsAsync(
            fixture,
            workspace,
            [new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl)],
            [new WorkspaceManifestVersionFile("Extra", "build/versions.env", ["API={Api}"])]);

        var result = await Create(fixture, new FakeRefresher()).AddAsync(workspace.WorkspaceId);

        Assert.Equal([extra.RepositoryId], result.AddedRepositoryIds);
        await using var db = new AppDbContext(fixture.Options);
        var config = await db.WorkspaceFileVersionConfigs.Include(c => c.File).SingleAsync();
        Assert.Equal(extra.RepositoryId, config.File!.RepositoryId);
        Assert.Equal("API={Api}", config.VersionPattern);
    }

    [Fact]
    public async Task The_banner_names_a_known_repository_that_the_next_Sync_adds()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var extra = await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Extra", ExtraUrl);
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl));
        var service = Create(fixture, new FakeRefresher());

        var drift = await fixture.CreateService().DetectDriftAsync(workspace.WorkspaceId);
        var text = await service.DescribeAsync(workspace.WorkspaceId, drift);

        Assert.Equal("Sync adds acme/Extra.", text);
        // Describing changes nothing.
        Assert.Null(await LinkAsync(fixture, workspace, extra.RepositoryId));
    }

    [Fact]
    public async Task Drift_lists_the_incoming_repository_with_its_read_only_state()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl, Reference: true));

        var drift = await fixture.CreateService().DetectDriftAsync(workspace.WorkspaceId);

        var incoming = Assert.Single(drift.IncomingRepositories);
        Assert.Equal(new WorkspaceManifestIncomingRepository("Extra", ExtraUrl, GitHubUrl, IsReference: true), incoming);
        Assert.Equal(["Extra"], drift.AddedRepositories);
    }

    /// <summary>The pull before a Feature is removed adds nothing; it only says that Sync would, when it pulled the definition.</summary>
    [Fact]
    public async Task What_the_definition_lists_more_is_named_without_adding_it()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await fixture.AddRepositoryAsync(await GitHubConnectorAsync(fixture), "Extra", ExtraUrl);
        await DefinitionListsAsync(fixture, workspace, new WorkspaceManifestRepository("Extra", ExtraUrl, GitHubUrl));
        await using var db = new AppDbContext(fixture.Options);
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspace.WorkspaceId).ToListAsync();
        var root = links.Single(l => l.Role == WorkspaceRepositoryRole.Workspace).RepositoryId;
        var other = links.First(l => l.Role != WorkspaceRepositoryRole.Workspace).RepositoryId;
        var refresher = new FakeRefresher();
        var incoming = Create(fixture, refresher);

        var said = await incoming.DescribeMissingAsync(workspace.WorkspaceId, [root]);

        Assert.StartsWith("The Workspace definition now also lists ", said, StringComparison.Ordinal);
        Assert.Contains("Extra. Run Sync to add it.", said, StringComparison.Ordinal);
        // The definition did not change when another repository was pulled.
        Assert.Null(await incoming.DescribeMissingAsync(workspace.WorkspaceId, [other]));
        Assert.Equal(links.Count, await db.WorkspaceRepositories.CountAsync(l => l.WorkspaceId == workspace.WorkspaceId));
        Assert.Equal(0, refresher.Calls);
    }

    private static WorkspaceIncomingRepositories Create(ManifestTestFixture fixture, FakeRefresher refresher) =>
        new(fixture.Factory, fixture.CreateService(), refresher, NullLogger<WorkspaceIncomingRepositories>.Instance);

    private static async Task<Connector> GitHubConnectorAsync(ManifestTestFixture fixture)
    {
        await using var db = new AppDbContext(fixture.Options);
        return await db.Connectors.AsNoTracking().SingleAsync(c => c.ConnectorName == "github");
    }

    private static Task DefinitionListsAsync(ManifestTestFixture fixture, Workspace workspace, params WorkspaceManifestRepository[] extra) =>
        DefinitionListsAsync(fixture, workspace, extra, versionFiles: null);

    /// <summary>
    /// The Worker answers every read of <c>graymoon.json</c> with the Workspace's own definition plus
    /// <paramref name="extra"/>, and every read of another file with an empty one.
    /// </summary>
    private static async Task DefinitionListsAsync(
        ManifestTestFixture fixture,
        Workspace workspace,
        IReadOnlyList<WorkspaceManifestRepository> extra,
        IReadOnlyList<WorkspaceManifestVersionFile>? versionFiles)
    {
        var file = new WorkspaceManifestFile();
        var database = await fixture.CreateService().BuildFromDatabaseAsync(workspace.WorkspaceId);
        var content = file.Serialize(database with
        {
            SchemaVersion = file.CurrentSchemaVersion,
            Repositories = [.. database.Repositories, .. extra],
            VersionFiles = versionFiles,
        });
        fixture.Bridge.Handler = (command, args) =>
        {
            if (command != "GetFileContents")
                return new WorkerCommandResponse(true, new { success = true, written = true }, null);

            var path = JsonSerializer.SerializeToElement(args).GetProperty("filePath").GetString();
            return new WorkerCommandResponse(true, new { content = path == "graymoon.json" ? content : string.Empty }, null);
        };
    }

    private static async Task<WorkspaceRepositoryLink?> LinkAsync(ManifestTestFixture fixture, Workspace workspace, int repositoryId)
    {
        await using var db = new AppDbContext(fixture.Options);
        return await db.WorkspaceRepositories.AsNoTracking()
            .SingleOrDefaultAsync(l => l.WorkspaceId == workspace.WorkspaceId && l.RepositoryId == repositoryId);
    }

    private static async Task<int> LinkCountAsync(ManifestTestFixture fixture, Workspace workspace)
    {
        await using var db = new AppDbContext(fixture.Options);
        return await db.WorkspaceRepositories.CountAsync(l => l.WorkspaceId == workspace.WorkspaceId);
    }

    private sealed class FakeRefresher : IRepositoryCatalogRefresher
    {
        public int Calls { get; private set; }

        public Func<IProgress<int>?, Task>? OnRefresh { get; init; }

        public async Task<RefreshRepositoriesResult> RefreshRepositoriesAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (OnRefresh is not null)
                await OnRefresh(progress);
            return new RefreshRepositoriesResult();
        }
    }

    /// <summary>Records in the caller's order; <see cref="Progress{T}"/> posts and would not.</summary>
    private sealed class RecordingProgress : IProgress<OperationProgress>
    {
        public List<string> Messages { get; } = [];

        public void Report(OperationProgress value) => Messages.Add(value.Message);
    }
}
