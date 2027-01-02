using System.Security.Cryptography;
using System.Text;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// Looking at history never changes a checkout: with staged, unstaged and untracked work in it, every read command
/// leaves HEAD, the refs, the index and every file as they were, and answers from the commits only.
/// </summary>
public sealed class GitRevisionReadOnlyTests : IDisposable
{
    private readonly HistoryRepository _repo = new();
    private readonly string _base;
    private readonly string _tip;

    public GitRevisionReadOnlyTests()
    {
        _base = _repo.First;
        _tip = _repo.Commit("f1", tree => { _repo.Put(tree, "README.md", "committed\n"); _repo.Put(tree, "docs/a.md", "a\n"); }, _base);
        _repo.Branch("feature", _tip);
        _repo.Git("checkout", "-q", "feature");

        File.WriteAllText(Path.Combine(_repo.Path, "README.md"), "staged\n");
        _repo.Git("add", "README.md");
        File.WriteAllText(Path.Combine(_repo.Path, "README.md"), "unstaged\n");
        File.Delete(Path.Combine(_repo.Path, "docs", "a.md"));
        File.WriteAllText(Path.Combine(_repo.Path, "untracked.txt"), "untracked\n");
        // Stat data that no longer matches makes git want to refresh the index, which a read must not do.
        File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, "README.md"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task No_read_command_changes_the_checkout()
    {
        var before = Fingerprint();

        await RunAllAsync();

        Assert.Equal(before, Fingerprint());
    }

    [Fact]
    public async Task An_edit_during_the_reads_is_kept_and_does_not_show_in_the_answers()
    {
        var expected = await RunAllAsync();
        var file = Path.Combine(_repo.Path, "README.md");
        using var stop = new CancellationTokenSource();
        var edits = 0;
        var editor = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await File.WriteAllTextAsync(file, $"edit {++edits}\n");
                await Task.Yield();
            }
        });

        try
        {
            for (var i = 0; i < 3; i++)
                Assert.Equal(expected, await RunAllAsync());
        }
        finally
        {
            await stop.CancelAsync();
            await editor;
        }

        Assert.True(edits > 0);
        Assert.Equal($"edit {edits}\n", File.ReadAllText(file));
    }

    /// <summary>Runs the five commands the way the dispatcher does and returns what they answered.</summary>
    private async Task<string> RunAllAsync()
    {
        var reader = _repo.Reader();
        var history = await new GetGitBranchHistoryCommand(reader).ExecuteAsync(Fill(new GetGitBranchHistoryRequest { Range = new() { ParentBranch = "main" } }));
        var comparison = await new CompareGitRevisionsCommand(reader).ExecuteAsync(Fill(new CompareGitRevisionsRequest { FromSha = _base, ToSha = _tip }));
        var diff = await new GetGitRevisionFileDiffCommand(reader).ExecuteAsync(Fill(new GetGitRevisionFileDiffRequest { FromSha = _base, ToSha = _tip, Path = "README.md" }));
        var tree = await new GetGitRevisionTreeCommand(reader).ExecuteAsync(Fill(new GetGitRevisionTreeRequest { Sha = _tip, FolderPath = "docs" }));
        var file = await new GetGitRevisionFileCommand(reader).ExecuteAsync(Fill(new GetGitRevisionFileRequest { Sha = _tip, Path = "docs/a.md" }));

        Assert.True(history.Success && comparison.Success && diff.Success && tree.Success && file.Success);
        Assert.Equal(_tip, Assert.Single(history.History!.Commits).Sha);
        Assert.Equal(["README.md", "docs/a.md"], comparison.Comparison!.Files.Select(f => f.Path));
        Assert.Equal(("x\n", "committed\n"), (diff.Diff!.Document.OriginalContent, diff.Diff.Document.ModifiedContent));
        Assert.Equal("a.md", Assert.Single(tree.Page!.Entries).Name);
        // Deleted on disk, still in the commit.
        Assert.Equal("a\n", Encoding.UTF8.GetString(Convert.FromBase64String(file.ContentBase64!)));
        return System.Text.Json.JsonSerializer.Serialize(new { history, comparison, diff, tree, file });
    }

    [Fact]
    public async Task A_read_that_fails_reports_its_reason()
    {
        var reader = _repo.Reader();

        var missingFile = await new GetGitRevisionFileCommand(reader).ExecuteAsync(Fill(new GetGitRevisionFileRequest { Sha = _tip, Path = "untracked.txt" }));
        var missingCheckout = Fill(new GetGitBranchHistoryRequest());
        missingCheckout.RepositoryName = "gone";
        var history = await new GetGitBranchHistoryCommand(reader).ExecuteAsync(missingCheckout);
        var missingCheckoutTree = Fill(new GetGitRevisionTreeRequest { Sha = _tip });
        missingCheckoutTree.RepositoryName = "gone";
        var tree = await new GetGitRevisionTreeCommand(reader).ExecuteAsync(missingCheckoutTree);

        Assert.False(missingFile.Success);
        Assert.StartsWith("The file is not in commit", missingFile.ErrorMessage);
        Assert.Null(missingFile.ContentBase64);
        Assert.True(history.Success);
        Assert.Equal(GitHistoryCoverage.Unavailable, history.History!.Coverage);
        Assert.False(tree.Success);
        Assert.Equal("The repository is not on this computer.", tree.ErrorMessage);
    }

    /// <summary>In JSON with the metadata of the published Worker: a property it does not know is not sent there.</summary>
    [Fact]
    public async Task A_commit_or_a_file_that_is_not_there_has_a_code_and_other_failures_have_none()
    {
        var reader = _repo.Reader();
        var gone = new string('a', 40);

        Assert.Equal("CommitMissing", CodeOf(await new CompareGitRevisionsCommand(reader).ExecuteAsync(Fill(new CompareGitRevisionsRequest { FromSha = _base, ToSha = gone }))));
        Assert.Equal("CommitMissing", CodeOf(await new CompareGitRevisionsCommand(reader).ExecuteAsync(Fill(new CompareGitRevisionsRequest { FromSha = gone, ToSha = _tip }))));
        Assert.Equal("CommitMissing", CodeOf(await new GetGitRevisionFileDiffCommand(reader).ExecuteAsync(Fill(new GetGitRevisionFileDiffRequest { FromSha = _base, ToSha = gone, Path = "README.md" }))));
        Assert.Equal("CommitMissing", CodeOf(await new GetGitRevisionTreeCommand(reader).ExecuteAsync(Fill(new GetGitRevisionTreeRequest { Sha = gone }))));
        Assert.Equal("CommitMissing", CodeOf(await new GetGitRevisionFileCommand(reader).ExecuteAsync(Fill(new GetGitRevisionFileRequest { Sha = gone, Path = "docs/a.md" }))));

        Assert.Equal("FileMissing", CodeOf(await new GetGitRevisionFileCommand(reader).ExecuteAsync(Fill(new GetGitRevisionFileRequest { Sha = _tip, Path = "untracked.txt" }))));
        Assert.Null(CodeOf(await new CompareGitRevisionsCommand(reader).ExecuteAsync(Fill(new CompareGitRevisionsRequest { FromSha = _base, ToSha = "main" }))));

        static string? CodeOf<T>(T response) where T : ICommandOutcome
        {
            Assert.False(response.Success);
            var json = System.Text.Json.JsonSerializer.SerializeToElement(response, WorkerJsonContext.Default.GetTypeInfo(typeof(T))!);
            return json.GetProperty("errorCode").GetString();
        }
    }

    private T Fill<T>(T request) where T : GitRevisionRequest
    {
        request.WorkspaceRoot = _repo.Root;
        request.WorkspaceName = "ws";
        request.RepositoryName = "repo";
        return request;
    }

    private string Fingerprint()
    {
        var text = new StringBuilder();
        var gitDir = Path.Combine(_repo.Path, ".git");
        text.AppendLine("HEAD " + File.ReadAllText(Path.Combine(gitDir, "HEAD")));
        foreach (var file in Directory.EnumerateFiles(_repo.Path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            text.AppendLine($"{file} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))} {File.GetLastWriteTimeUtc(file):O}");
        // Last, and without the refresh that would itself write the index.
        text.AppendLine(_repo.Git("--no-optional-locks", "status", "--porcelain=v2", "--branch"));
        text.AppendLine(_repo.Git("for-each-ref"));
        return text.ToString();
    }
}
