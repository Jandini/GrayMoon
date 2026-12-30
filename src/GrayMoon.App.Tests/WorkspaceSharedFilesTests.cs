using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Manifest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests;

/// <summary>
/// graymoon.json, codegraph.json and the managed .gitignore section list what the definition of the same checkout lists.
/// A repository this computer does not have (Impact) stays, whatever is written. The Workspace has the Sources Api and Web.
/// </summary>
public sealed class WorkspaceSharedFilesTests
{
    private const string Main = ManifestTestFixture.WorkspaceFolder;
    private const string Feature = FeatureFolderPathResolver.FeatureFolder;
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string ApiUrl = "https://github.com/acme/Api.git";

    private static readonly WorkspaceManifestRepository Impact =
        new("Impact", "https://git.example.com/acme/Impact.git", "https://git.example.com", Tag: "v1", Commit: Sha);

    // --- Pending repositories stay (R1 to R4, AC2, AC4) ---

    [Theory]
    [InlineData(false, "\n")]
    [InlineData(false, "\r\n")]
    [InlineData(true, "\n")]
    [InlineData(true, "\r\n")]
    public async Task A_write_keeps_a_pending_repository_and_every_byte(bool inFeature, string newline)
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, With(s.Built, Impact), newline);
        s.Disk.Seed(Feature, With(s.Built, Impact), newline);
        var before = s.Disk.Snapshot();

        Assert.Null(await s.For(inFeature).SyncDefinitionToDiskAsync(s.WorkspaceId));

        Assert.Equal(before, s.Disk.Files);
        Assert.Empty(s.Disk.Written);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task A_changed_value_is_written_with_the_pending_repository_and_a_second_write_changes_no_byte(string newline)
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, WithOldProfile(With(s.Built, Impact)), newline);

        Assert.Null(await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId));

        var after = s.Disk.Snapshot();
        Assert.Equal([$"{Main}/{SharedFilesDisk.Definition}"], s.Disk.Written);
        Assert.Equal("basic", s.Disk.Parse().Workspace.Profile.Type);
        Assert.Contains(Impact, s.Disk.Parse().Repositories);
        Assert.Contains(s.Disk.Parse().Connectors, c => c.Url == Impact.ConnectorUrl);

        Assert.Null(await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId));

        Assert.Equal(after, s.Disk.Files);
        Assert.Single(s.Disk.Written);
    }

    [Fact]
    public async Task The_dependent_writers_take_their_names_from_the_definition()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, With(s.Built, Impact));
        s.Disk.Files.Remove($"{Main}/{SharedFilesDisk.GitIgnore}");
        s.Disk.Files.Remove($"{Main}/{SharedFilesDisk.CodeGraph}");

        Assert.True((await s.Service.WriteManagedGitIgnoreAsync(s.WorkspaceId)).Success);
        Assert.True((await s.Service.WriteCodeGraphConfigAsync(s.WorkspaceId)).Success);

        Assert.Equal(["Api", "Impact", "Web"], s.Disk.IgnoredNames());
        Assert.Equal(["Api", "Impact", "Web"], s.Disk.IncludedNames());
    }

    /// <summary>The workspace is Basic, so the project table says nothing: the folders on disk decide.</summary>
    [Fact]
    public async Task The_config_excludes_build_output_of_repositories_with_a_csproj_only()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, s.Built);
        s.Disk.DotNetFolders.Add("Api");

        Assert.True((await s.Service.WriteCodeGraphConfigAsync(s.WorkspaceId)).Success);

        var config = s.Disk[$"{Main}/{SharedFilesDisk.CodeGraph}"];
        Assert.Contains("Api/**/bin/", config);
        Assert.Contains("Api/**/obj/", config);
        Assert.DoesNotContain("Web/**", config);
    }

    // --- The list of the checkout (R8, R10, AC11, AC13, AC14) ---

    [Fact]
    public async Task A_Source_that_the_definition_does_not_list_is_not_added()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, WithOldProfile(Without(s.Built, "Web")));

        Assert.Null(await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId));

        AssertListed(s.Disk, Main, "Api");
        Assert.Equal("basic", s.Disk.Parse().Workspace.Profile.Type);
        // It stays in the Workspace, and the difference is known.
        var drift = await s.Service.DetectDriftAsync(s.WorkspaceId);
        Assert.Equal(["Web"], drift.RemovedRepositories);
        Assert.Equal((false, "The Workspace definition does not have Web."), (drift.HasOnlyPendingDifferences, drift.DescribeUnlistedRepositories()));
    }

    [Fact]
    public async Task A_Feature_uses_its_own_definition_and_leaves_the_main_checkout_alone()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, With(s.Built, Impact));
        s.Disk.Seed(Feature, WithOldProfile(Without(s.Built, "Web")));
        var main = s.Disk.Snapshot().Where(f => f.Key.StartsWith(Main + "/", StringComparison.Ordinal)).ToList();

        Assert.Null(await s.For(inFeature: true).SyncDefinitionToDiskAsync(s.WorkspaceId));

        AssertListed(s.Disk, Feature, "Api");
        Assert.All(main, file => Assert.Equal(file.Value, s.Disk[file.Key]));
        Assert.All(s.Disk.Written, key => Assert.StartsWith(Feature + "/", key, StringComparison.Ordinal));
    }

    /// <summary>Which repositories have a worktree in the Feature decides nothing: the names are those of its definition (R10, AC14).</summary>
    [Fact]
    public async Task A_Feature_with_worktrees_for_only_some_Sources_keeps_every_repository_of_its_definition()
    {
        await using var s = await CreateAsync();
        await SeedFeatureWithOnlyApiAsync(s);
        s.Disk.Seed(Main, s.Built);
        // Every file has to be written, so nothing here is right only because it was right before.
        s.Disk.Seed(Feature, WithOldProfile(With(s.Built, Impact)));
        s.Disk.Files[$"{Feature}/{SharedFilesDisk.GitIgnore}"] = "bin/\n";
        s.Disk.Files[$"{Feature}/{SharedFilesDisk.CodeGraph}"] = "{}";

        Assert.Null(await s.For(inFeature: true).SyncDefinitionToDiskAsync(s.WorkspaceId));
        AssertListed(s.Disk, Feature, "Api", "Impact", "Web");
        Assert.Equal(3, s.Disk.Written.Count);

        // The write before the index of a Feature.
        s.Disk.Files[$"{Feature}/{SharedFilesDisk.CodeGraph}"] = "{}";
        Assert.Null((await s.Service.WriteCodeGraphConfigAsync(s.WorkspaceId, FeatureFolderPathResolver.Feature)).Error);
        AssertListed(s.Disk, Feature, "Api", "Impact", "Web");
    }

    private static async Task SeedFeatureWithOnlyApiAsync(Setup s)
    {
        await using var db = await s.Fixture.Factory.CreateDbContextAsync();
        db.WorkspaceFeatureContexts.Add(new WorkspaceFeatureContext
        {
            WorkspaceFeatureContextId = FeatureFolderPathResolver.Feature.Value,
            WorkspaceId = s.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            WorkspaceFeature = new WorkspaceFeature { WorkspaceId = s.WorkspaceId, Name = Feature, LifecycleState = WorkspaceFeatureLifecycleState.Ready },
            FeatureRepositories =
            [
                new WorkspaceFeatureRepository
                {
                    WorkspaceRepositoryId = await db.WorkspaceRepositories.Where(l => l.Repository!.RepositoryName == "Api").Select(l => l.WorkspaceRepositoryId).SingleAsync(),
                    WorktreePath = @"C:\work\feature-x\Api",
                    BaseCommitSha = Sha,
                    State = WorkspaceFeatureRepositoryState.Ready,
                },
            ],
        });
        await db.SaveChangesAsync();
    }

    // --- A definition that cannot be read (R12, AC15) ---

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("  \r\n")]
    [InlineData("{ \"version\": 99, \"workspace\": {} }")]
    public async Task A_definition_that_cannot_be_read_stops_every_write(string content)
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, With(s.Built, Impact));
        s.Disk.Files[$"{Main}/{SharedFilesDisk.Definition}"] = content;
        var before = s.Disk.Snapshot();

        string?[] problems =
        [
            await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId),
            (await s.Service.WriteAuthoritativeManifestAsync(s.WorkspaceId)).Error,
            (await s.Service.WriteManagedGitIgnoreAsync(s.WorkspaceId)).Error,
            (await s.Service.WriteCodeGraphConfigAsync(s.WorkspaceId)).Error,
        ];

        Assert.All(problems, problem => Assert.Contains("graymoon.json could not be read", problem, StringComparison.Ordinal));
        Assert.Equal(before, s.Disk.Files);
        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
    }

    // --- No definition (R13, AC16) ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_definition_the_files_are_created_from_the_Sources(bool inFeature)
    {
        await using var s = await CreateAsync();
        var folder = inFeature ? Feature : Main;

        Assert.Null(await s.For(inFeature).SyncDefinitionToDiskAsync(s.WorkspaceId));

        Assert.Equal(["Api", "Web"], s.Disk.DefinitionNames(folder));
        Assert.Equal(["Api", "Web"], s.Disk.IgnoredNames(folder));
        // The switch is not on in a new definition.
        Assert.Equal([$"{folder}/{SharedFilesDisk.Definition}", $"{folder}/{SharedFilesDisk.GitIgnore}"], s.Disk.Written);
    }

    // --- Two writers at the same time (R16, AC18) ---

    [Theory]
    [InlineData("")]
    [InlineData("\uFEFF")]
    public async Task A_tag_recorded_during_a_write_is_not_lost(string byteOrderMark)
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, WithOldProfile(With(s.Built, Impact)));
        var definition = $"{Main}/{SharedFilesDisk.Definition}";
        s.Disk.Files[definition] = byteOrderMark + s.Disk[definition];
        Task<OperationResult>? pin = null;
        s.Disk.AfterRead = key =>
        {
            if (key == definition)
            {
                s.Disk.AfterRead = null;
                pin = s.Service.SetRepositoryTagPinsAsync(s.WorkspaceId, [new WorkspaceRepositoryTagPinChange(ApiUrl, "v2", Sha)]);
            }
        };

        var problem = await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId);
        var pinned = await pin!;

        Assert.Null(problem);
        Assert.True(pinned.Success, pinned.Error);
        Assert.Equal("v2", s.Disk.Parse().Repositories.Single(r => r.Name == "Api").Tag);
        Assert.Equal("basic", s.Disk.Parse().Workspace.Profile.Type);
        Assert.Contains(Impact, s.Disk.Parse().Repositories);
    }

    [Fact]
    public async Task An_edit_made_outside_GrayMoon_during_a_write_is_not_overwritten()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, WithOldProfile(With(s.Built, Impact)));
        s.Disk.Files[$"{Main}/{SharedFilesDisk.GitIgnore}"] = "bin/\n";
        var definition = $"{Main}/{SharedFilesDisk.Definition}";
        var edited = s.Disk[definition].Replace("Impact", "Renamed", StringComparison.Ordinal);
        s.Disk.AfterRead = key =>
        {
            if (key == definition)
                s.Disk.Files[definition] = edited;
        };

        var problem = await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId);

        Assert.Contains(WorkspaceManifestService.DefinitionChangedOnDiskMessage, problem, StringComparison.Ordinal);
        Assert.Equal(edited, s.Disk[definition]);
        Assert.Empty(s.Disk.Written);
    }

    // --- An abort (AC22) ---

    [Fact]
    public async Task An_abort_before_the_definition_is_sent_writes_nothing()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, WithOldProfile(With(s.Built, Impact)));
        using var abort = new CancellationTokenSource();
        s.Disk.AfterRead = _ => abort.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.WriteSharedFilesAsync(s.WorkspaceId, WorkspaceDefinitionEdit.None, abort.Token));

        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == "WriteRepositoryFile");
    }

    [Fact]
    public async Task An_abort_during_the_definition_write_stops_none_of_the_three_files()
    {
        await using var s = await CreateAsync();
        s.Disk.Files[$"{Main}/{SharedFilesDisk.Definition}"] = new WorkspaceManifestFile().Serialize(WithOldProfile(With(s.Built, Impact)));
        using var abort = new CancellationTokenSource();
        s.Disk.BeforeWrite = _ => abort.Cancel();

        var result = await s.Service.WriteSharedFilesAsync(s.WorkspaceId, WorkspaceDefinitionEdit.None, abort.Token);

        Assert.Null(result.Describe());
        AssertListed(s.Disk, Main, "Api", "Impact", "Web");
        Assert.Equal(3, s.Disk.Written.Count);
        Assert.All(
            s.Fixture.Bridge.Sent.Zip(s.Fixture.Bridge.Tokens).Where(sent => sent.First.Command == "WriteRepositoryFile"),
            sent => Assert.False(sent.Second.CanBeCanceled));
    }

    [Fact]
    public async Task Both_dependent_files_are_tried_and_each_failure_is_named()
    {
        await using var s = await CreateAsync();
        s.Disk.Files[$"{Main}/{SharedFilesDisk.Definition}"] = new WorkspaceManifestFile().Serialize(s.Built);
        s.Disk.WriteError = key => key.EndsWith(SharedFilesDisk.Definition, StringComparison.Ordinal) ? null : "locked";

        var result = await s.Service.WriteSharedFilesAsync(s.WorkspaceId, WorkspaceDefinitionEdit.None);

        Assert.Equal(WorkspaceDefinitionOutcome.WrittenOrEqual, result.Definition);
        Assert.Equal([SharedFilesDisk.GitIgnore, SharedFilesDisk.CodeGraph], result.FailedFiles.Select(f => f.FileName));
    }

    [Fact]
    public async Task Write_back_adds_what_the_definition_does_not_list_and_keeps_what_only_it_lists()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, With(Without(s.Built, "Web"), Impact));

        var result = await s.Service.WriteSharedFilesAsync(s.WorkspaceId, new WorkspaceDefinitionEdit { AddAllUnlisted = true });

        Assert.Null(result.Describe());
        AssertListed(s.Disk, Main, "Api", "Impact", "Web");
        Assert.Contains(Impact, s.Disk.Parse().Repositories);
    }

    // --- Names from the file ---

    [Theory]
    [InlineData("Impact/\n!/secrets")]
    [InlineData("..")]
    [InlineData("a/../../b")]
    [InlineData("*")]
    public async Task A_name_that_is_not_one_folder_name_reaches_no_dependent_file(string name)
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, With(s.Built, Impact));
        s.Disk.Files[$"{Main}/{SharedFilesDisk.Definition}"] = new WorkspaceManifestFile().Serialize(With(s.Built, Impact with { Name = name }));
        var before = s.Disk.Snapshot();

        var problem = await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId);

        Assert.Contains(".gitignore", problem, StringComparison.Ordinal);
        Assert.Contains("codegraph.json", problem, StringComparison.Ordinal);
        Assert.Contains("is not a folder name", problem, StringComparison.Ordinal);
        Assert.Equal(before, s.Disk.Files);
    }

    private static void AssertListed(SharedFilesDisk disk, string folder, params string[] names)
    {
        Assert.Equal(names, disk.DefinitionNames(folder));
        Assert.Equal(names, disk.IgnoredNames(folder));
        Assert.Equal(names, disk.IncludedNames(folder));
    }

    // --- Which differences are only pending repositories (R15, AC17) ---

    public enum Difference { None, OwnConnector, Unlisted, Profile, Default, ReadOnly, UnusedConnector, ConnectorOfASource, WorkspaceRepository, MissingConnector, NoDefinition, NotReadable }

    [Theory]
    [InlineData(Difference.None, true)]
    [InlineData(Difference.OwnConnector, true)]
    [InlineData(Difference.Unlisted, false)]
    [InlineData(Difference.Profile, false)]
    [InlineData(Difference.Default, false)]
    [InlineData(Difference.ReadOnly, false)]
    [InlineData(Difference.UnusedConnector, false)]
    [InlineData(Difference.ConnectorOfASource, false)]
    [InlineData(Difference.WorkspaceRepository, false)]
    [InlineData(Difference.MissingConnector, false)]
    [InlineData(Difference.NoDefinition, false)]
    [InlineData(Difference.NotReadable, false)]
    public async Task Only_a_pending_repository_and_its_connector_are_pending_differences(Difference other, bool isOnlyPending)
    {
        await using var s = await CreateAsync();
        // Impact has a connector of its own; the other pending repository uses the one of the Sources.
        var shared = new WorkspaceManifestRepository("Docs", "https://github.com/acme/Docs.git", s.Built.Repositories[0].ConnectorUrl);
        var own = With(s.Built, Impact);
        s.Disk.Seed(Main, other switch
        {
            Difference.None => With(s.Built, shared),
            Difference.OwnConnector => own,
            Difference.Unlisted => Without(own, "Web"),
            Difference.Profile => WithOldProfile(own),
            Difference.Default => own with { Workspace = own.Workspace with { Reference = true }, Repositories = [.. own.Repositories.Select(r => r with { Reference = false })] },
            Difference.ReadOnly => Edit(own, "Web", r => r with { Reference = true }),
            Difference.UnusedConnector => own with { Connectors = [.. own.Connectors, own.Connectors[0] with { Url = "https://unused.example.com" }] },
            Difference.ConnectorOfASource => Edit(own, "Web", r => r with { ConnectorUrl = Impact.ConnectorUrl }),
            Difference.WorkspaceRepository => With(own, new("ws-root", "https://github.com/acme/ws-root", s.Built.Repositories[0].ConnectorUrl)),
            Difference.MissingConnector => own with { Connectors = [.. own.Connectors.Where(c => c.Url == Impact.ConnectorUrl)] },
            _ => own,
        });
        if (other == Difference.NoDefinition)
            s.Disk.Files.Remove($"{Main}/graymoon.json");
        if (other == Difference.NotReadable)
            s.Disk.Files[$"{Main}/graymoon.json"] = "{ this is not json";

        var drift = await s.Service.DetectDriftAsync(s.WorkspaceId);

        Assert.True(drift.HasDrift);
        Assert.Equal(isOnlyPending, drift.HasOnlyPendingDifferences);
        Assert.Equal(await s.Fixture.GetDriftTimestampAsync(s.WorkspaceId), drift.DetectedAt);
    }

    /// <summary>What write-back leaves is pending, so it is not offered a second time.</summary>
    [Fact]
    public async Task After_write_back_only_the_pending_repository_differs()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, With(Without(s.Built, "Web"), Impact));
        Assert.Equal("The Workspace definition does not have Web.", (await s.Service.DetectDriftAsync(s.WorkspaceId)).DescribeUnlistedRepositories());

        await s.Service.WriteSharedFilesAsync(s.WorkspaceId, new WorkspaceDefinitionEdit { AddAllUnlisted = true });

        var drift = await s.Service.DetectDriftAsync(s.WorkspaceId);
        Assert.True(drift.HasOnlyPendingDifferences);
        Assert.Null(drift.DescribeUnlistedRepositories());
        Assert.Equal(["Impact"], drift.AddedRepositories);
    }

    [Fact]
    public async Task A_definition_that_agrees_has_no_pending_difference()
    {
        await using var s = await CreateAsync();
        s.Disk.Seed(Main, s.Built);

        var drift = await s.Service.DetectDriftAsync(s.WorkspaceId);

        Assert.Equal((false, false, (DateTime?)null), (drift.HasDrift, drift.HasOnlyPendingDifferences, drift.DetectedAt));
    }

    private static WorkspaceManifest Edit(WorkspaceManifest manifest, string name, Func<WorkspaceManifestRepository, WorkspaceManifestRepository> change) =>
        manifest with { Repositories = [.. manifest.Repositories.Select(r => r.Name == name ? change(r) : r)] };

    private static WorkspaceManifest With(WorkspaceManifest manifest, WorkspaceManifestRepository repository) => manifest with
    {
        Connectors = [.. manifest.Connectors, new WorkspaceManifestConnector("github", repository.ConnectorUrl)],
        Repositories = [.. manifest.Repositories, repository],
    };

    private static WorkspaceManifest Without(WorkspaceManifest manifest, string name) =>
        manifest with { Repositories = manifest.Repositories.Where(r => r.Name != name).ToList() };

    private static WorkspaceManifest WithOldProfile(WorkspaceManifest manifest) =>
        manifest with { Workspace = new WorkspaceManifestWorkspace(new WorkspaceManifestProfile("dotnet", "none", "none")) };

    private static async Task<Setup> CreateAsync()
    {
        var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = new WorkspaceManifestService(
            fixture.Factory,
            new WorkspaceManifestFile(),
            fixture.Bridge,
            new FeatureFolderPathResolver(),
            new FakeFeatureContextResolver(),
            NullLogger<WorkspaceManifestService>.Instance);
        var built = await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = true };
        return new Setup(fixture, workspace.WorkspaceId, service, new SharedFilesDisk(fixture.Bridge), built);
    }

    /// <param name="Built">The definition of the Sources Api and Web, with CodeGraph on.</param>
    private sealed record Setup(
        ManifestTestFixture Fixture, int WorkspaceId, WorkspaceManifestService Service, SharedFilesDisk Disk, WorkspaceManifest Built) : IAsyncDisposable
    {
        public IWorkspaceManifestService For(bool inFeature) =>
            inFeature ? Service.ForContext(FeatureFolderPathResolver.Feature) : Service;

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }
}
