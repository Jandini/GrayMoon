using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

public sealed class WriteRepositoryFileCommandTests : IDisposable
{
    private const string RepositoryName = "ws-repo";

    private readonly string _workspaceRoot = Directory.CreateTempSubdirectory("graymoon-write-file-test-").FullName;
    private readonly WriteRepositoryFileCommand _command;

    public WriteRepositoryFileCommandTests()
    {
        var commandLine = new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions()));
        var runner = new GitProcessRunner(commandLine, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        var reader = new GitCliRepositoryReader(runner, NullLogger<GitCliRepositoryReader>.Instance);
        var git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, reader, new LibGit2SharpGitIgnoreService());
        _command = new WriteRepositoryFileCommand(new RepositoryAccess(NullLogger<RepositoryAccess>.Instance));

        // The repository is the Workspace repository, so its working tree is the workspace folder itself.
        Directory.CreateDirectory(RootPath);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_workspaceRoot, true);
        }
        catch
        {
            // Best-effort cleanup; a leftover temp directory is not fatal for a test run.
        }
    }

    [Fact]
    public async Task Writes_utf8_without_bom()
    {
        var response = await _command.ExecuteAsync(NewRequest("graymoon.json", "{\"name\":\"café\"}\n"));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.True(response.Written);
        var bytes = File.ReadAllBytes(Path.Combine(RootPath, "graymoon.json"));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("{\"name\":\"café\"}\n"), bytes);
        Assert.Empty(Directory.GetFiles(RootPath, "*.graymoon-tmp"));
    }

    [Fact]
    public async Task Skips_when_identical()
    {
        var first = await _command.ExecuteAsync(NewRequest("file.txt", "same\n"));
        Assert.True(first.Written);
        var path = Path.Combine(RootPath, "file.txt");
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);

        var second = await _command.ExecuteAsync(NewRequest("file.txt", "same\n"));

        Assert.True(second.Success, second.ErrorMessage);
        Assert.False(second.Written);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));

        var forced = await _command.ExecuteAsync(NewRequest("file.txt", "same\n", onlyIfChanged: false));
        Assert.True(forced.Success, forced.ErrorMessage);
        Assert.True(forced.Written);
    }

    [Fact]
    public async Task Rejects_parent_traversal()
    {
        var response = await _command.ExecuteAsync(NewRequest("../escape.txt", "x"));

        Assert.False(response.Success);
        Assert.False(string.IsNullOrWhiteSpace(response.ErrorMessage));
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "escape.txt")));
    }

    [Fact]
    public async Task Rejects_dot_git_path()
    {
        var response = await _command.ExecuteAsync(NewRequest(".git/hooks/post-commit", "x"));

        Assert.False(response.Success);
        Assert.False(string.IsNullOrWhiteSpace(response.ErrorMessage));
        Assert.False(Directory.Exists(Path.Combine(RootPath, ".git")));
    }

    [Fact]
    public async Task Creates_missing_subdirectory()
    {
        var response = await _command.ExecuteAsync(NewRequest("docs/nested/readme.md", "# hi\n"));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.True(response.Written);
        Assert.Equal("# hi\n", File.ReadAllText(Path.Combine(RootPath, "docs", "nested", "readme.md")));
    }

    private static string Sha(string content) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));

    [Fact]
    public async Task A_create_that_must_not_exist_never_overwrites_a_file_that_is_there()
    {
        var path = Path.Combine(RootPath, ".agents/skills/graymoon-workspace/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "my own skill\n");

        var request = NewRequest(".agents/skills/graymoon-workspace/SKILL.md", "managed\n");
        request.MustNotExist = true;
        var response = await _command.ExecuteAsync(request);

        Assert.False(response.Success);
        Assert.True(response.Conflict);
        Assert.False(response.Written);
        Assert.Equal(Sha("my own skill\n"), response.CurrentSha256);
        Assert.Equal("my own skill\n", File.ReadAllText(path));

        File.Delete(path);
        response = await _command.ExecuteAsync(request);
        Assert.True(response.Written);
        Assert.Equal("managed\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task A_replace_happens_only_while_the_file_still_has_the_expected_hash()
    {
        var path = Path.Combine(RootPath, "skill.md");
        Directory.CreateDirectory(RootPath);
        File.WriteAllText(path, "version 1\n");

        var stale = NewRequest("skill.md", "version 2\n");
        stale.ExpectedSha256 = Sha("version 0\n");
        var refused = await _command.ExecuteAsync(stale);
        Assert.True(refused.Conflict);
        Assert.Equal(Sha("version 1\n"), refused.CurrentSha256);
        Assert.Equal("version 1\n", File.ReadAllText(path));

        var current = NewRequest("skill.md", "version 2\n");
        current.ExpectedSha256 = Sha("version 1\n");
        var replaced = await _command.ExecuteAsync(current);
        Assert.True(replaced.Success, replaced.ErrorMessage);
        Assert.True(replaced.Written);
        Assert.Equal("version 2\n", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(RootPath, "*.graymoon-tmp"));

        File.Delete(path);
        var deleted = await _command.ExecuteAsync(current);
        Assert.True(deleted.Conflict);
        Assert.Null(deleted.CurrentSha256);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_file_that_already_has_the_wanted_bytes_is_no_conflict_and_is_not_written()
    {
        var path = Path.Combine(RootPath, "skill.md");
        Directory.CreateDirectory(RootPath);
        File.WriteAllText(path, "wanted\n");
        var before = File.GetLastWriteTimeUtc(path);

        var request = NewRequest("skill.md", "wanted\n");
        request.MustNotExist = true;
        var response = await _command.ExecuteAsync(request);

        Assert.True(response.Success);
        Assert.False(response.Conflict);
        Assert.False(response.Written);
        Assert.Equal(Sha("wanted\n"), response.CurrentSha256);
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task A_delete_happens_only_while_the_file_still_has_the_expected_hash_and_removes_the_folders_it_empties()
    {
        var folder = Path.Combine(RootPath, ".claude", "skills", "graymoon-x");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(path, "a person's edit\n");
        File.WriteAllText(Path.Combine(RootPath, ".claude", "settings.json"), "{}\n");

        var stale = DeleteRequest(".claude/skills/graymoon-x/SKILL.md", Sha("GrayMoon's version\n"));
        var refused = await _command.ExecuteAsync(stale);
        Assert.True(refused.Conflict);
        Assert.False(refused.Success);
        Assert.Equal(Sha("a person's edit\n"), refused.CurrentSha256);
        Assert.Equal("a person's edit\n", File.ReadAllText(path));

        var deleted = await _command.ExecuteAsync(DeleteRequest(".claude/skills/graymoon-x/SKILL.md", Sha("a person's edit\n")));
        Assert.True(deleted.Success, deleted.ErrorMessage);
        Assert.True(deleted.Written);
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(Path.Combine(RootPath, ".claude", "skills")));
        Assert.True(File.Exists(Path.Combine(RootPath, ".claude", "settings.json")));
        Assert.True(Directory.Exists(RootPath));

        var gone = await _command.ExecuteAsync(DeleteRequest(".claude/skills/graymoon-x/SKILL.md", Sha("a person's edit\n")));
        Assert.True(gone.Success, gone.ErrorMessage);
        Assert.False(gone.Written);
        Assert.False(gone.Conflict);
    }

    [Fact]
    public async Task A_delete_without_an_expected_hash_is_refused()
    {
        var path = Path.Combine(RootPath, "skill.md");
        File.WriteAllText(path, "kept\n");
        var request = DeleteRequest("skill.md", expectedSha256: null);

        await Assert.ThrowsAsync<ArgumentException>(() => _command.ExecuteAsync(request));
        Assert.Equal("kept\n", File.ReadAllText(path));
    }

    private WriteRepositoryFileRequest DeleteRequest(string filePath, string? expectedSha256)
    {
        var request = NewRequest(filePath, content: null!);
        request.Delete = true;
        request.ExpectedSha256 = expectedSha256;
        return request;
    }

    private string RootPath => Path.Combine(_workspaceRoot, "ws");

    private WriteRepositoryFileRequest NewRequest(string filePath, string content, bool onlyIfChanged = true) => new()
    {
        WorkspaceRoot = _workspaceRoot,
        WorkspaceName = "ws",
        RepositoryName = RepositoryName,
        WorkspaceRepositoryName = RepositoryName,
        FilePath = filePath,
        Content = content,
        OnlyIfChanged = onlyIfChanged,
    };
}
