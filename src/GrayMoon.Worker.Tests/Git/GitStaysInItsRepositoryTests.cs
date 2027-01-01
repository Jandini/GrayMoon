using System.Text.Json;
using GrayMoon.Common;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests.Git;

/// <summary>
/// A command that is sent to a repository without a usable <c>.git</c> fails, and the Workspace repository above it keeps
/// every byte. Every command of the Worker is here, sent through the dispatcher and both process runners. One class per
/// state, so they run side by side.
/// </summary>
/// <remarks>The scenario makes commits, all of them in throwaway folders whose remotes are folders too.</remarks>
public abstract class GitStaysInItsRepositoryTests(BrokenGit state)
{
    public static TheoryData<string> Commands() => [.. NestedCommandCase.All.Select(command => command.Name)];

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task The_command_fails_and_the_repository_above_keeps_every_byte(string name)
    {
        var command = NestedCommandCase.All.Single(c => c.Name == name);
        using var scenario = Create(state);
        var before = scenario.Snapshot();
        using var host = new WorkerCommandHost();

        var outcome = await NestedCommandOutcome.RunAsync(host, command, scenario);

        outcome.AssertHeld(command, scenario, before);
    }
}

[Trait("Category", "Slow")]
public sealed class GitStaysInItsRepositoryWithoutGitTests() : GitStaysInItsRepositoryTests(BrokenGit.Removed);

[Trait("Category", "Slow")]
public sealed class GitStaysInItsRepositoryWithEmptyGitTests() : GitStaysInItsRepositoryTests(BrokenGit.EmptyFolder);

[Trait("Category", "Slow")]
public sealed class GitStaysInItsRepositoryWithOnlyHeadTests() : GitStaysInItsRepositoryTests(BrokenGit.OnlyHead);

[Trait("Category", "Slow")]
public sealed class GitStaysInItsRepositoryWithDanglingWorktreeTests() : GitStaysInItsRepositoryTests(BrokenGit.DanglingWorktreeFile);

/// <summary>The cases around <see cref="GitStaysInItsRepositoryTests"/> that need a set-up of their own.</summary>
public sealed class GitStaysInItsRepositoryCaseTests
{
    /// <summary>Commands that are not a <see cref="NestedCommandCase"/>, with the reason.</summary>
    private static readonly Dictionary<string, string> NotACase = new(StringComparer.Ordinal)
    {
        ["AttachWorkspaceRepository"] = "WorkspaceRootWithoutItsOwnGitTests and AttachKeepsUnpushedWorkTests.",
        ["DiscardWorkspaceRoot"] = "WorkspaceRootWithoutItsOwnGitTests.",
        ["DotnetRestore"] = "GitBoundaryForOtherProgramsTests.",
        ["InitCodeGraph"] = "GitBoundaryForOtherProgramsTests.",
        ["UninitCodeGraph"] = "Runs the same program in the same folder as InitCodeGraph.",
        ["WatchCodeGraphInit"] = "Reads the output of a running build.",
        ["QueryCodeSymbols"] = "Reads the index of the Workspace with a program that git is hidden from: CodeGraphSymbolReaderTests.",
        ["GetWorkspaceRepositories"] = "Has its own test below.",
        ["InspectWorkspaceFolder"] = "Has its own test below.",
        ["EnsureGitChangesWatchers"] = "Its refresh is the status read of GetGitChangeStatus.",
        ["GetGitChangesMonitoring"] = "Reads the state of the Worker.",
        ["HoldWorktreeHookSyncs"] = "Changes the state of the Worker.",
        ["EnsureWorkspace"] = "Creates a folder.",
        ["GetWorkspaceExists"] = "Looks for a folder.",
        ["ListWorkspaceRootFolders"] = "Lists folders.",
        ["ValidatePath"] = "Looks at a path.",
        ["GetHostInfo"] = "Asks programs for their version, without a working directory.",
        ["SelfUpdate"] = "Starts the installer, without a working directory.",
        ["GetAiProviders"] = "Starts in the temporary folder.",
        ["GenerateAiText"] = "Starts in an empty folder of its own in the temporary folder.",
        ["CleanupFeatureFolder"] = "Deletes a folder.",
        ["SweepPendingFeatureFolders"] = "Deletes folders.",
        ["SearchFiles"] = "Reads files; the ignore rules come from LibGit2Sharp, which does not search upwards.",
        ["GetFileContents"] = "Reads a file.",
        ["WriteRepositoryFile"] = "Writes a file.",
        ["UpdateFileVersions"] = "Writes a file.",
        ["CheckFileVersions"] = "Reads files.",
        ["ResolveGeneratedPackageReferences"] = "Reads files.",
        ["SyncRepositoryDependencies"] = "Writes project files.",
        ["RefreshRepositoryProjects"] = "Reads project files.",
        ["ReadDocumentCatalog"] = "Reads the catalog.",
        ["ReconcileDocumentCatalog"] = "Walks folders.",
        ["ReadDocumentFile"] = "Reads a file.",
    };

    [Fact]
    public void Every_command_of_the_Worker_is_covered_or_says_why_not()
    {
        using var host = new WorkerCommandHost();
        var covered = NestedCommandCase.All.Select(command => command.Command).Concat(NotACase.Keys).ToHashSet(StringComparer.Ordinal);
        var names = host.CommandNames();

        Assert.Empty(names.Except(covered));
        Assert.Empty(covered.Except(names));
    }

    [Fact]
    public async Task A_repository_that_loses_its_git_between_stage_and_commit_does_not_commit_above()
    {
        using var scenario = Create();
        using var host = new WorkerCommandHost();
        IReadOnlyDictionary<string, string>? before = null;
        host.Processes.BeforeStart = start =>
        {
            if (before is not null || !start.Arguments.Contains("commit ", StringComparison.Ordinal))
                return;
            scenario.Break(BrokenGit.Removed);
            before = scenario.Snapshot();
        };

        var response = Assert.IsType<CommitGitChangesResponse>(await host.RunAsync("CommitGitChanges", new CommitGitChangesRequest
        {
            WorkspaceRoot = scenario.WorkspaceRoot,
            WorkspaceName = scenario.WorkspaceName,
            RepositoryName = scenario.RepositoryName,
            CommitMessage = "for the inner repository",
            StageAllFirst = true,
        }));

        Assert.True(before is not null, "The commit was never started.");
        Assert.Equal("", Differences(before, scenario.Snapshot()));
        Assert.False(response.Success);
    }

    [Theory]
    [InlineData(BrokenGit.Removed)]
    [InlineData(BrokenGit.EmptyFolder)]
    public async Task A_listing_of_folders_does_not_describe_the_repository_above(BrokenGit state)
    {
        using var scenario = Create(state);
        using var host = new WorkerCommandHost();

        await host.RunAsync("GetWorkspaceRepositories", new GetWorkspaceRepositoriesRequest
        {
            WorkspaceRoot = scenario.WorkspaceRoot,
            WorkspaceName = scenario.WorkspaceName,
        });
        var folder = JsonSerializer.Serialize(await host.RunAsync("InspectWorkspaceFolder", new InspectWorkspaceFolderRequest
        {
            WorkspaceRoot = scenario.Outer,
            WorkspaceName = scenario.RepositoryName,
        }));

        // The first listing is of the outer folder, so its own processes may open that repository; those started in the
        // inner folder may not.
        Assert.Empty(host.Processes.Starts
            .Where(start => start.WorkingDirectory is not null && Path.GetFullPath(start.WorkingDirectory) == scenario.Nested)
            .Where(start => WorkerProcesses.Opened(start, scenario.Outer))
            .Select(start => start.Arguments));
        Assert.DoesNotContain("outer-remote.git", folder);
        Assert.DoesNotContain(OuterBranch, folder);
    }

    [Fact]
    public async Task A_personal_file_is_not_written_into_the_exclude_file_of_the_repository_above()
    {
        // Without the ignore rule for the inner folder: then the command writes the exclude file git names.
        using var scenario = Create(BrokenGit.EmptyFolder);
        File.WriteAllText(Path.Combine(scenario.Outer, ".gitignore"), "");
        var before = scenario.Snapshot();
        using var host = new WorkerCommandHost();

        var response = Assert.IsType<PrepareLocalSettingsFileResponse>(await host.RunAsync("PrepareLocalSettingsFile", new PrepareLocalSettingsFileRequest
        {
            WorkspaceRoot = scenario.WorkspaceRoot,
            WorkspaceName = scenario.WorkspaceName,
            RepositoryName = scenario.RepositoryName,
            FilePath = "personal.json",
            AddExclude = true,
        }));

        Assert.Equal("", Differences(before, scenario.Snapshot()));
        Assert.False(response.Success);
    }

    [Fact]
    public async Task Dubious_ownership_keeps_the_message_of_git()
    {
        using var scenario = Create();
        using var host = new WorkerCommandHost();
        // The computer can trust every folder (safe.directory = * on the build servers of GitHub), and then no owner is
        // dubious. So git reads an empty file as the configuration of the system and as the one of the person.
        var empty = Path.Combine(scenario.Root, "empty.gitconfig");
        File.WriteAllText(empty, "");
        using var owner = new GitProcessEnvironmentScope(new Dictionary<string, string>
        {
            ["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1",
            ["GIT_CONFIG_SYSTEM"] = empty,
            ["GIT_CONFIG_GLOBAL"] = empty,
        });

        var outcome = await NestedCommandOutcome.RunAsync(host, NestedCommandCase.All.Single(c => c.Name == "read the changes"), scenario);

        Assert.True(outcome.Failed);
        Assert.Contains("dubious ownership", outcome.Answer);
        Assert.DoesNotContain("RepositoryMissing", outcome.Answer);
        Assert.DoesNotContain("missing or damaged", outcome.Answer);
        Assert.Empty(outcome.OpenedOuter);
    }

    [Fact]
    public async Task A_clone_that_fails_keeps_the_message_of_git()
    {
        using var scenario = Create();
        TestDirectory.Delete(scenario.Nested);
        var before = scenario.Snapshot();
        using var host = new WorkerCommandHost();

        var response = Assert.IsType<SyncRepositoryResponse>(await host.RunAsync("SyncRepository", new SyncRepositoryRequest
        {
            WorkspaceRoot = scenario.WorkspaceRoot,
            WorkspaceName = scenario.WorkspaceName,
            RepositoryName = scenario.RepositoryName,
            WorkspaceId = 1,
            RepositoryId = 5,
            CloneUrl = Path.Combine(scenario.Root, "no-such-remote", "nested.git"),
        }));

        Assert.False(response.Success);
        Assert.False(string.IsNullOrWhiteSpace(response.ErrorMessage));
        Assert.DoesNotContain("missing or damaged", response.ErrorMessage);
        Assert.Equal("", Differences(before, scenario.Snapshot()));
    }
}
