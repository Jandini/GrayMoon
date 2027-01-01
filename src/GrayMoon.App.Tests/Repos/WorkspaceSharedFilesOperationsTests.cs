using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Manifest;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.Repos;

/// <summary>
/// What a person does to the repository list (save, add, remove, Enable, Restore, Import) and what the three shared files
/// then hold. The Workspace has the Sources Api and Web; Impact is in the definition only, so it is pending.
/// </summary>
public sealed class WorkspaceSharedFilesOperationsTests
{
    private const string Main = ManifestTestFixture.WorkspaceFolder;
    private const string DefinitionKey = $"{Main}/{SharedFilesDisk.Definition}";
    private const string GitIgnoreKey = $"{Main}/{SharedFilesDisk.GitIgnore}";
    private const string GitHub = "https://github.com";

    private static readonly WorkspaceManifestRepository Impact = Entry("Impact");

    // --- Remove and add in one save (R5, R6, AC7, AC10, AC23) ---

    [Fact]
    public async Task One_save_removes_one_repository_adds_another_and_keeps_the_pending_one()
    {
        await using var s = await CreateAsync();

        var result = await s.SaveAsync("Web", "Docs");

        Assert.True(result.Success, result.Error);
        Assert.Empty(result.Warnings ?? []);
        AssertListed(s.Disk, "Docs", "Impact", "Web");
        Assert.Equal(["Docs", "Web"], await s.SourceNamesAsync());
    }

    [Fact]
    public async Task An_added_repository_that_the_definition_has_under_another_name_and_url_form_gets_no_second_entry()
    {
        await using var s = await CreateAsync(
            Entry("Api"), Entry("Web"), Entry("OldDocs") with { RepositoryUrl = "git@github.com:acme/docs.git" });

        var result = await s.SaveAsync("Api", "Web", "Docs");

        Assert.True(result.Success, result.Error);
        AssertListed(s.Disk, "Api", "Docs", "Web");
    }

    [Fact]
    public async Task The_add_operation_puts_the_repository_into_the_shared_files_once()
    {
        await using var s = await CreateAsync();

        var result = await s.Fixture.Operations.AddRepositoriesAsync(s.WorkspaceId, [await s.IdAsync("Docs"), await s.IdAsync("Api")]);

        Assert.True(result.Success, result.Refusal);
        Assert.Null(result.Warning);
        AssertListed(s.Disk, "Api", "Docs", "Impact", "Web");
    }

    [Fact]
    public async Task An_addition_whose_definition_cannot_be_written_is_a_warning_and_the_repository_is_unlisted()
    {
        await using var s = await CreateAsync();
        var before = s.Disk.Snapshot();
        s.Disk.WriteError = _ => "disk full";

        var saved = await s.SaveAsync("Api", "Web", "Docs");

        Assert.True(saved.Success, saved.Error);
        Assert.Contains("disk full", Assert.Single(saved.Warnings!), StringComparison.Ordinal);
        Assert.Equal(["Api", "Docs", "Web"], await s.SourceNamesAsync());
        Assert.Equal(before, s.Disk.Files);
        // The banner is up without a reload of the page that would look for it.
        Assert.NotNull(await s.Fixture.Seed.GetDriftTimestampAsync(s.WorkspaceId));

        // No later write adds it by itself (R8).
        s.Disk.WriteError = null;
        Assert.Null(await s.Manifest.SyncDefinitionToDiskAsync(s.WorkspaceId));
        AssertListed(s.Disk, "Api", "Impact", "Web");
        var drift = await s.Manifest.DetectDriftAsync(s.WorkspaceId);
        Assert.Equal(["Docs"], drift.RemovedRepositories);
        Assert.Equal((false, "The Workspace definition does not have Docs."), (drift.HasOnlyPendingDifferences, drift.DescribeUnlistedRepositories()));
    }

    [Fact]
    public async Task The_add_operation_warns_when_the_definition_cannot_be_written()
    {
        await using var s = await CreateAsync();
        s.Disk.WriteError = _ => "disk full";

        var result = await s.Fixture.Operations.AddRepositoriesAsync(s.WorkspaceId, [await s.IdAsync("Docs")]);

        Assert.True(result.Success, result.Refusal);
        Assert.Contains("disk full", result.Warning, StringComparison.Ordinal);
    }

    // --- A removal edits the definition first (R5, AC8, AC9, AC22) ---

    [Fact]
    public async Task A_removal_changes_the_definition_before_the_hooks_and_the_rows()
    {
        await using var s = await CreateAsync();
        string[]? listedAtDetach = null;
        s.Disk.Other = (command, args) =>
        {
            if (command == WorkerHubMethods.DetachRepositories)
                listedAtDetach = s.Disk.DefinitionNames();
            return DetachScript.Answer(command, args);
        };

        var result = await s.SaveAsync("Web");

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Impact", "Web"], listedAtDetach);
        AssertListed(s.Disk, "Impact", "Web");
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("invalid")]
    [InlineData("write")]
    [InlineData("conflict")]
    public async Task A_removal_is_refused_when_the_definition_cannot_be_read_or_written(string failure)
    {
        await using var s = await CreateAsync();
        switch (failure)
        {
            case "unreadable":
                s.Disk.ReadError = key => key == DefinitionKey ? "access denied" : null;
                break;
            case "invalid":
                s.Disk.Files[DefinitionKey] = "{ this is not json";
                break;
            case "write":
                s.Disk.WriteError = key => key == DefinitionKey ? "read only file" : null;
                break;
            case "conflict":
                s.Disk.AfterRead = key =>
                {
                    if (key == DefinitionKey)
                        s.Disk.Files[key] += "\n";
                };
                break;
        }

        var before = s.Disk.Snapshot();

        var result = await s.SaveAsync("Web");

        Assert.False(result.Success);
        Assert.StartsWith("Nothing was removed.", result.Error, StringComparison.Ordinal);
        var reason = failure switch
        {
            "unreadable" => "access denied",
            "invalid" => "could not be read",
            "write" => "read only file",
            _ => WorkspaceManifestService.DefinitionChangedOnDiskMessage,
        };
        Assert.Contains(reason, result.Error, StringComparison.Ordinal);
        Assert.Equal(["Api", "Web"], await s.SourceNamesAsync());
        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == WorkerHubMethods.DetachRepositories);
        if (failure != "conflict")
            Assert.Equal(before, s.Disk.Files);
        Assert.Empty(s.Disk.Written);
    }

    /// <summary>The flag only goes up: one that an earlier command raised must not turn a failed write into "nothing was removed".</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removal_whose_definition_write_has_no_answer_says_that_the_state_is_not_known(bool lostBeforeTheWrite)
    {
        await using var s = await CreateAsync();
        if (lostBeforeTheWrite)
        {
            s.Disk.AfterRead = _ => OperationAmbient.Current!.MarkReplyLost();
            s.Disk.WriteError = key => key == DefinitionKey ? "the connection closed" : null;
        }
        else
        {
            s.Disk.LostWrite = DefinitionKey;
        }

        var result = await s.SaveAsync("Web");

        Assert.False(result.Success);
        Assert.DoesNotContain("Nothing was removed", result.Error, StringComparison.Ordinal);
        Assert.Contains("does not know whether graymoon.json was changed", result.Error, StringComparison.Ordinal);
        Assert.Equal(["Api", "Web"], await s.SourceNamesAsync());
        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == WorkerHubMethods.DetachRepositories);
        // The check ran, so the banner tells what the file says now.
        Assert.NotNull(await s.Fixture.Seed.GetDriftTimestampAsync(s.WorkspaceId));
    }

    [Fact]
    public async Task A_removal_whose_hooks_cannot_be_removed_names_the_step_and_nothing_adds_the_repository_again()
    {
        await using var s = await CreateAsync();
        s.Disk.Other = (command, args) => DetachScript.Answer(command, args, repository =>
            DetachScript.Failed(repository, "WorkerBusy", @"C:\work\ws\Api", "A git process did not stop."));

        var result = await s.SaveAsync("Web");

        AssertStoppedAfterTheDefinition(result, "Git hooks");
        Assert.Contains("Api: the Worker is still working in", Assert.Single(result.RepoErrors!).Value, StringComparison.Ordinal);
        await AssertUnlistedAsync(s);

        // "Save again" completes it.
        s.Disk.Other = (command, args) => DetachScript.Answer(command, args);
        Assert.True((await s.SaveAsync("Web")).Success);
        Assert.Equal(["Web"], await s.SourceNamesAsync());
    }

    [Fact]
    public async Task A_removal_whose_rows_cannot_be_deleted_names_the_step_and_nothing_adds_the_repository_again()
    {
        await using var s = await CreateAsync();
        await using (var db = new AppDbContext(s.Fixture.Seed.Options))
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER refuse_delete BEFORE DELETE ON WorkspaceRepositories BEGIN SELECT RAISE(ABORT, 'the disk is full'); END;");
        }

        var result = await s.SaveAsync("Web");

        AssertStoppedAfterTheDefinition(result, "this Workspace");
        await AssertUnlistedAsync(s);
    }

    [Theory]
    [InlineData(SharedFilesDisk.GitIgnore)]
    [InlineData(SharedFilesDisk.CodeGraph)]
    public async Task A_dependent_file_that_fails_does_not_stop_a_removal_and_is_named(string file)
    {
        await using var s = await CreateAsync();
        s.Disk.WriteError = key => key == $"{Main}/{file}" ? "locked" : null;

        var result = await s.SaveAsync("Web");

        Assert.True(result.Success, result.Error);
        var warning = Assert.Single(result.Warnings!);
        Assert.Contains(file, warning, StringComparison.Ordinal);
        Assert.Contains("locked", warning, StringComparison.Ordinal);
        Assert.Equal(["Impact", "Web"], s.Disk.DefinitionNames());
        Assert.Equal(["Web"], await s.SourceNamesAsync());
        // The other file was still written.
        Assert.Equal(["Impact", "Web"], file == SharedFilesDisk.GitIgnore ? s.Disk.IncludedNames() : s.Disk.IgnoredNames());
    }

    [Fact]
    public async Task A_removal_that_is_aborted_before_the_definition_is_written_changes_nothing()
    {
        await using var s = await CreateAsync();
        var before = s.Disk.Snapshot();
        s.Disk.AfterRead = key =>
        {
            if (key == DefinitionKey)
                OperationAmbient.Current!.Abort();
        };

        var result = await s.SaveAsync("Web");

        Assert.False(result.Success);
        Assert.StartsWith("Nothing was removed.", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, s.Disk.Files);
        Assert.Equal(["Api", "Web"], await s.SourceNamesAsync());
    }

    /// <summary>The definition write is not interrupted, and the abort is then told as the step it stopped.</summary>
    [Fact]
    public async Task A_removal_that_is_aborted_during_the_definition_write_does_not_say_that_nothing_was_removed()
    {
        await using var s = await CreateAsync();
        s.Disk.BeforeWrite = key =>
        {
            if (key == DefinitionKey)
                OperationAmbient.Current!.Abort();
        };

        var result = await s.SaveAsync("Web");

        AssertStoppedAfterTheDefinition(result, "Git hooks");
        AssertListed(s.Disk, "Impact", "Web");
        Assert.Equal(["Api", "Web"], await s.SourceNamesAsync());
    }

    /// <summary>The hooks are gone when the abort arrives, so the rows go too: a Source without hooks would be left otherwise.</summary>
    [Fact]
    public async Task A_removal_that_is_aborted_when_the_hooks_are_removed_still_deletes_the_rows()
    {
        await using var s = await CreateAsync();
        var isAborted = false;
        s.Disk.Other = (command, args) =>
        {
            var answer = DetachScript.Answer(command, args);
            if (command == WorkerHubMethods.DetachRepositories)
            {
                OperationAmbient.Current!.Abort();
                isAborted = OperationAmbient.Current.CancellationToken.IsCancellationRequested;
            }

            return answer;
        };

        var result = await s.SaveAsync("Web", "Docs");

        Assert.True(isAborted);
        Assert.True(result.Success, result.Error);
        AssertListed(s.Disk, "Docs", "Impact", "Web");
        Assert.Equal(["Docs", "Web"], await s.SourceNamesAsync());
    }

    // --- Enable (R17, AC19, AC20, AC24) ---

    [Fact]
    public async Task Enable_adds_the_Sources_to_a_cloned_definition_and_keeps_its_other_repositories()
    {
        await using var s = await CreateWithoutRootAsync(Impact, Entry("ws-root"));

        var result = await s.Fixture.Operations.EnableWorkspaceRepositoryAsync(s.WorkspaceId, await s.IdAsync("ws-root"));

        Assert.True(result.Success, result.Error);
        AssertListed(s.Disk, "Api", "Impact", "Web");
    }

    /// <summary>The dialog that attaches the repository writes exclude afterwards, when Use CodeGraph is on.</summary>
    [Fact]
    public async Task Enable_leaves_exclude_of_the_cloned_config_to_the_dialog()
    {
        await using var s = await CreateWithoutRootAsync(Impact);
        s.Disk.Seed(ManifestTestFixture.WorkspaceFolder, s.Disk.Parse() with { CodeGraph = true, CodeGraphExcludeBuildOutput = true });
        var config = ManifestTestFixture.WorkspaceFolder + "/" + SharedFilesDisk.CodeGraph;
        s.Disk.Files[config] = """{ "exclude": ["docs/"] }""";

        var result = await s.Fixture.Operations.EnableWorkspaceRepositoryAsync(s.WorkspaceId, await s.IdAsync("ws-root"));

        Assert.True(result.Success, result.Error);
        AssertListed(s.Disk, "Api", "Impact", "Web");
        Assert.Contains("docs/", s.Disk[config]);
        Assert.DoesNotContain("**/bin/", s.Disk[config]);
    }

    [Fact]
    public async Task Enable_of_a_Source_takes_it_out_of_the_shared_files()
    {
        await using var s = await CreateWithoutRootAsync(Entry("Api"), Impact, Entry("Web"));

        var result = await s.Fixture.Operations.EnableWorkspaceRepositoryAsync(s.WorkspaceId, await s.IdAsync("Web"));

        Assert.True(result.Success, result.Error);
        AssertListed(s.Disk, "Api", "Impact");
    }

    [Fact]
    public async Task Enable_of_a_folder_that_already_is_the_repository_changes_no_byte()
    {
        await using var s = await CreateWithoutRootAsync(Impact);
        var before = s.Disk.Snapshot();
        s.Disk.Other = (command, args) => command == WorkerHubMethods.AttachWorkspaceRepository
            ? new WorkerCommandResponse(true, new { success = true, adoptedExisting = true, branch = "main" }, null)
            : DetachScript.Answer(command, args);

        var result = await s.Fixture.Operations.EnableWorkspaceRepositoryAsync(s.WorkspaceId, await s.IdAsync("ws-root"));

        Assert.True(result.Success, result.Error);
        Assert.Equal(before, s.Disk.Files);
    }

    // --- Restore and Import with a repository that is not on this computer (R3, AC6) ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_and_Import_keep_a_repository_that_this_computer_does_not_have(bool fromDisk)
    {
        await using var s = await CreateAsync();
        await s.Fixture.ConfigureRootAsync();
        // The path fake puts every Workspace in the same folder, so these are the files of the new Workspace.
        s.Disk.Files[GitIgnoreKey] = "bin/\n";
        var content = s.Disk[DefinitionKey];
        s.Fixture.Remote.Content = content;
        s.Fixture.FolderIs(exists: false, isEmpty: true);
        s.Disk.Other = (command, args) => command switch
        {
            WorkerHubMethods.InspectWorkspaceFolder => new WorkerCommandResponse(true, new
            {
                exists = true,
                rootRepository = new { name = "other", originUrl = Entry("ws-root").RepositoryUrl },
                repositories = Array.Empty<object>(),
                definitionFound = true,
                definitionContent = content,
            }, null),
            WorkerHubMethods.AttachWorkspaceRepository => new WorkerCommandResponse(true, new { success = true, adoptedExisting = fromDisk, branch = "main" }, null),
            _ => DetachScript.Answer(command, args),
        };

        var (success, error) = fromDisk
            ? await ImportAsync()
            : await RestoreAsync();

        Assert.True(success, error);
        Assert.Equal(["Api", "Impact", "Web"], s.Disk.IgnoredNames());
        Assert.Equal(content, s.Disk[DefinitionKey]);

        async Task<(bool, string?)> ImportAsync()
        {
            var imported = await ((IWorkspaceImportOperations)s.Fixture.Operations).ImportFromDiskAsync(
                "other", new ImportWorkspaceOptions(WorkspaceType.Basic, WorkspaceVersioningMode.None, WorkspaceCiProvider.None));
            return (imported.Success, imported.Error);
        }

        async Task<(bool, string?)> RestoreAsync()
        {
            var restored = await s.Fixture.Operations.RestoreFromRepositoryAsync(await s.IdAsync("ws-root"), "other");
            return (restored.Success, restored.Error);
        }
    }

    private static void AssertStoppedAfterTheDefinition(OperationResult result, string step)
    {
        Assert.False(result.Success);
        Assert.DoesNotContain("Nothing was removed", result.Error, StringComparison.Ordinal);
        Assert.Contains("Api", result.Error, StringComparison.Ordinal);
        Assert.Contains($"\"{step}\"", result.Error, StringComparison.Ordinal);
        Assert.Contains("graymoon.json no longer lists it", result.Error, StringComparison.Ordinal);
        Assert.Contains("Save again", result.Error, StringComparison.Ordinal);
        Assert.Contains("Write Workspace definition to disk", result.Error, StringComparison.Ordinal);
    }

    /// <summary>Api is in the Workspace and not in the shared files, the banner is up, and a write does not add it again.</summary>
    private static async Task AssertUnlistedAsync(Setup s)
    {
        Assert.Equal(["Api", "Web"], await s.SourceNamesAsync());
        Assert.NotNull(await s.Fixture.Seed.GetDriftTimestampAsync(s.WorkspaceId));
        Assert.Null(await s.Manifest.SyncDefinitionToDiskAsync(s.WorkspaceId));
        AssertListed(s.Disk, "Impact", "Web");
    }

    private static void AssertListed(SharedFilesDisk disk, params string[] names)
    {
        Assert.Equal(names, disk.DefinitionNames());
        Assert.Equal(names, disk.IgnoredNames());
        Assert.Equal(names, disk.IncludedNames());
    }

    private static WorkspaceManifestRepository Entry(string name) => new(name, $"{GitHub}/acme/{name}.git", GitHub);

    /// <summary>The seeded Workspace with <paramref name="listed"/> (default Api, Impact, Web) in its files, and Docs in the catalog.</summary>
    private static async Task<Setup> CreateAsync(params WorkspaceManifestRepository[] listed)
    {
        var fixture = await OperationsFixture.CreateAsync(writesSharedFiles: true);
        var workspace = await fixture.Seed.SeedWorkspaceWithRootRepositoryAsync();
        await fixture.Seed.AddRepositoryAsync(await fixture.GetGitHubConnectorAsync(), "Docs", Entry("Docs").RepositoryUrl);
        var disk = new SharedFilesDisk(fixture.Bridge);
        disk.Seed(Main, new WorkspaceManifest(
            1,
            new WorkspaceManifestWorkspace(new WorkspaceManifestProfile("basic", "none", "none")),
            [new WorkspaceManifestConnector("github", GitHub)],
            listed.Length > 0 ? listed : [Entry("Api"), Impact, Entry("Web")],
            CodeGraph: true));
        return new Setup(fixture, workspace.WorkspaceId, workspace.Name, disk);
    }

    /// <summary>The same Workspace before Enable, and the files of the repository that the attach clones.</summary>
    private static async Task<Setup> CreateWithoutRootAsync(params WorkspaceManifestRepository[] listed)
    {
        var s = await CreateAsync(listed);
        await using var db = new AppDbContext(s.Fixture.Seed.Options);
        await db.WorkspaceRepositories.Where(l => l.Role == WorkspaceRepositoryRole.Workspace).ExecuteDeleteAsync();
        return s;
    }

    private sealed record Setup(OperationsFixture Fixture, int WorkspaceId, string Name, SharedFilesDisk Disk) : IAsyncDisposable
    {
        public WorkspaceManifestService Manifest => Fixture.Seed.CreateService();

        public async Task<int> IdAsync(string name)
        {
            await using var db = new AppDbContext(Fixture.Seed.Options);
            return await db.Repositories.Where(r => r.RepositoryName == name).Select(r => r.RepositoryId).SingleAsync();
        }

        public async Task<string[]> SourceNamesAsync()
        {
            await using var db = new AppDbContext(Fixture.Seed.Options);
            return await db.WorkspaceRepositories
                .Where(l => l.WorkspaceId == WorkspaceId && l.Role == WorkspaceRepositoryRole.Source)
                .Select(l => l.Repository!.RepositoryName)
                .Order()
                .ToArrayAsync();
        }

        /// <summary>The Repositories dialog saved with exactly these Sources.</summary>
        public async Task<OperationResult> SaveAsync(params string[] names)
        {
            var ids = new List<int>();
            foreach (var name in names)
                ids.Add(await IdAsync(name));
            return await Fixture.Operations.SaveWorkspaceAsync(WorkspaceId, Name, ids, null);
        }

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }
}
