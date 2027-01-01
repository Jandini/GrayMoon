using System.Text.Json;
using GrayMoon.Common;
using GrayMoon.Worker.Jobs;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests.Git;

/// <summary>
/// "Could not be read" is not "is not there". A timeout is put in the place of one answer of git; everything else is real.
/// </summary>
public sealed class GitUnreadableAnswersTests
{
    private static readonly CommandLineResult Timeout = new(-1, null, "The command timed out.");

    private static CommandLineResult Version(string sha) =>
        new(0, $$"""{"SemVer":"9.9.9","FullSemVer":"9.9.9","InformationalVersion":"9.9.9","BranchName":"{{OuterBranch}}","Sha":"{{sha}}"}""", "");

    [Fact]
    public async Task Publishing_a_branch_name_fails_when_the_remote_or_the_branch_cannot_be_read()
    {
        using var scenario = Create();
        using var host = new WorkerCommandHost();
        host.Processes.AnswerInstead = start => start.Arguments.Contains("rev-parse", StringComparison.Ordinal) ? Timeout : null;

        var response = await host.RunAsync("PublishBranchName", new PublishBranchNameRequest
        {
            WorkspaceRoot = scenario.WorkspaceRoot,
            WorkspaceName = scenario.WorkspaceName,
            RepositoryName = scenario.RepositoryName,
            RepositoryId = 5,
            BranchName = "nested-second",
            ExpectedSha = NestedRepositoryScenario.Git(scenario.Nested, "rev-parse HEAD"),
            Publish = true,
        });

        Assert.True(response is ICommandOutcome { Success: false }, JsonSerializer.Serialize(response));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("main", null)]
    [InlineData(null, "commit")]
    public async Task A_version_of_another_commit_is_a_failure(string? branch, string? commit)
    {
        // GitVersion answers for the repository above; the commit it names says so.
        using var scenario = Create();
        using var host = new WorkerCommandHost();
        host.Processes.AnswerInstead = start => start.FileName.Contains("gitversion", StringComparison.OrdinalIgnoreCase)
            ? Version(scenario.OuterHead)
            : null;

        var (result, error) = await host.Get<IGitService>().GetVersionAsync(
            scenario.Nested, nonNormalize: false, commit is null ? null : NestedRepositoryScenario.Git(scenario.Nested, "rev-parse HEAD"), branch, CancellationToken.None);

        Assert.True(result is null, $"The version of another commit was accepted: {JsonSerializer.Serialize(result)}");
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public async Task A_version_is_accepted_when_the_repository_moved_while_GitVersion_ran()
    {
        using var scenario = Create();
        using var host = new WorkerCommandHost();
        var first = NestedRepositoryScenario.Git(scenario.Nested, "rev-parse HEAD");
        host.Processes.AnswerInstead = start =>
        {
            if (!start.FileName.Contains("gitversion", StringComparison.OrdinalIgnoreCase))
                return null;
            NestedRepositoryScenario.Git(scenario.Nested, "commit -q --allow-empty -m \"While GitVersion ran\"");
            return Version(NestedRepositoryScenario.Git(scenario.Nested, "rev-parse HEAD"));
        };
        var git = host.Get<IGitService>();

        var (result, error) = await git.GetVersionAsync(scenario.Nested, nonNormalize: false, CancellationToken.None);
        var (asked, askedError) = await git.GetVersionAsync(scenario.Nested, nonNormalize: false, first, CancellationToken.None);

        Assert.Null(error);
        Assert.Equal(NestedRepositoryScenario.Git(scenario.Nested, "rev-parse HEAD~1"), result?.Sha);
        // A commit that was asked for by its id does not move.
        Assert.Null(asked);
        Assert.Contains(first[..7], askedError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GitVersion_is_not_started_again_when_the_repository_went_during_the_tool_restore(bool healthy)
    {
        using var scenario = Create();
        File.WriteAllText(Path.Combine(scenario.Nested, "dotnet-tools.json"), "{}");
        using var host = new WorkerCommandHost();
        host.Processes.AnswerInstead = start =>
        {
            if (!start.FileName.StartsWith("dotnet", StringComparison.OrdinalIgnoreCase))
                return null;
            if (start.Arguments.StartsWith("gitversion", StringComparison.Ordinal))
                return new CommandLineResult(1, "", "Run \"dotnet tool restore\" to make the \"dotnet-gitversion\" command available.");
            if (!healthy)
                scenario.Break(BrokenGit.Removed);
            return new CommandLineResult(0, "", "");
        };

        var (result, error) = await host.Get<IGitService>().GetVersionAsync(scenario.Nested, nonNormalize: false, CancellationToken.None);

        Assert.Null(result);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(healthy ? 2 : 1, host.Processes.Starts.Count(start => start.Arguments.StartsWith("gitversion", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("no-such-branch", "There is no local branch 'no-such-branch'")]
    [InlineData(null, "not a git repository")]
    public async Task GitVersion_is_not_started_without_a_commit_and_the_answer_says_why(string? branch, string expected)
    {
        using var scenario = Create();
        if (branch is null)
            scenario.Break(BrokenGit.Removed);
        using var host = new WorkerCommandHost();

        var (result, error) = await host.Get<IGitService>().GetVersionAsync(scenario.Nested, nonNormalize: false, commitSha: null, branch, CancellationToken.None);

        Assert.Null(result);
        Assert.Contains(expected, error);
        Assert.DoesNotContain(host.Processes.Starts, start => start.FileName.Contains("gitversion", StringComparison.OrdinalIgnoreCase));
    }

    [FactIfGitVersion]
    public async Task A_repository_without_commits_keeps_its_sentence()
    {
        using var scenario = Create();
        BreakAt(scenario.Nested, BrokenGit.Removed);
        NestedRepositoryScenario.Git(scenario.Nested, "init --initial-branch=main");
        using var host = new WorkerCommandHost();

        var (result, error) = await host.Get<IGitService>().GetVersionAsync(scenario.Nested, nonNormalize: false, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(GrayMoon.Worker.Services.GitVersionFailureText.NoCommits, error);
    }

    [Theory]
    [InlineData(BrokenGit.Removed)]
    [InlineData(BrokenGit.EmptyFolder)]
    [InlineData(BrokenGit.DanglingWorktreeFile)]
    [InlineData(BrokenGit.OnlyHead)]
    [InlineData(BrokenGit.WithoutHead)]
    [InlineData(BrokenGit.EmptyFile)]
    public void LibGit2Sharp_opens_the_given_folder_or_fails(BrokenGit state)
    {
        // Why the in-process reads and the configuration need no ceiling. Repository.Discover does search upwards.
        using var scenario = Create(state);
        var before = scenario.Snapshot();

        Assert.ThrowsAny<LibGit2Sharp.LibGit2SharpException>(() =>
        {
            using var repository = new LibGit2Sharp.Repository(scenario.Nested);
            repository.Config.Set("core.longpaths", true, LibGit2Sharp.ConfigurationLevel.Local);
        });

        Assert.Equal("", Differences(before, scenario.Snapshot()));
    }
}
