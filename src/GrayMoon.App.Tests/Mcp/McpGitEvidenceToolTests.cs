using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Common.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>gm_git_evidence: the collection half only, branches from the context, redacted and bounded output.</summary>
public sealed class McpGitEvidenceToolTests
{
    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static RepositoryGitEvidence Evidence(int repositoryId) => new()
    {
        RepositoryId = repositoryId,
        RepositoryName = "alpha-repo0",
        HeadOid = "1111111",
        BaseOid = "2222222",
        TotalFiles = 3,
        TotalAdded = 4,
        Files =
        [
            new GitEvidenceFile { Path = "src/Config.cs", Change = GitEvidenceChange.Modified, Added = 2, Category = GitEvidenceFileCategory.Source,
                Patch = "@@ -1 +1,2 @@\n+var name = \"x\";\n+api_key = \"abcdef123456\"\n" },
            new GitEvidenceFile { Path = ".env", Change = GitEvidenceChange.Added, Added = 1, IsSensitive = true, Category = GitEvidenceFileCategory.Config,
                Patch = "+TOKEN=abcdefgh12345678\n" },
            new GitEvidenceFile { Path = "README.md", Change = GitEvidenceChange.Modified, Added = 1, Category = GitEvidenceFileCategory.Docs, Patch = "+text\n" },
        ],
        Commits = [new GitEvidenceCommit { Oid = "3333333", Subject = "Set password = \"hunter2hunter2\"", FilesChanged = 1 }],
    };

    private static async Task<(McpTestServer Server, int WorkspaceId, int ContextId, int RepositoryId, List<object?[]> Calls, McpFake<IWorkspaceAiGenerationOperations> Fake)> StartAsync()
    {
        var calls = new List<object?[]>();
        var (operations, fake) = McpFake<IWorkspaceAiGenerationOperations>.Create(new()
        {
            ["CollectEvidenceAsync"] = args =>
            {
                calls.Add(args);
                var scopes = (IReadOnlyList<GitEvidenceRepositoryScope>)args[4]!;
                return Task.FromResult(new GitEvidenceCollection([Evidence(scopes[0].RepositoryId)], null));
            },
        });
        var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        int repositoryId;
        await using (var db = await server.CreateDbAsync())
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceId == workspaceId);
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "topic",
            });
            await db.SaveChangesAsync();
            repositoryId = link.RepositoryId;
        }

        return (server, workspaceId, contextId, repositoryId, calls, fake);
    }

    [Fact]
    public async Task Pull_request_evidence_compares_the_context_s_branch_and_redacts_every_secret()
    {
        var (server, workspaceId, contextId, repositoryId, calls, fake) = await StartAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Read));

        var (status, payload) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId, purpose = "pull_request", repositoryIds = new[] { repositoryId }, detail = "standard", maxFiles = 2 }));

        Assert.StartsWith("result=matches", status);
        Assert.Equal(["CollectEvidenceAsync"], fake.Calls);
        var args = Assert.Single(calls);
        Assert.Equal(GitEvidenceKind.PullRequest, (GitEvidenceKind)args[0]!);
        Assert.Equal(contextId, ((WorkspaceFeatureContextId)args[2]!).Value);
        var scope = Assert.Single((IReadOnlyList<GitEvidenceRepositoryScope>)args[4]!);
        Assert.Equal(("topic", "main"), (scope.HeadBranch, scope.BaseBranch));

        var text = payload.GetRawText();
        Assert.DoesNotContain("abcdef123456", text);
        Assert.DoesNotContain("abcdefgh12345678", text);
        Assert.DoesNotContain("hunter2hunter2", text);
        var repository = Assert.Single(payload.GetProperty("repositories").EnumerateArray());
        var files = repository.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(2, files.Count);
        Assert.Contains(EvidenceRedactor.Placeholder, files[0].GetProperty("patch").GetString());
        Assert.False(files[1].TryGetProperty("patch", out var hidden), hidden.ToString());
        Assert.Equal(1, repository.GetProperty("filesNotListed").GetInt32());
        Assert.StartsWith("ev-", payload.GetProperty("evidenceId").GetString());
    }

    /// <summary>
    /// Regression (2026-12-17): gm_git_evidence refused more than 20 repositories, while the New Pull Request dialog and
    /// Git Changes generate from every repository they hold. It now takes any number and, like the prompt builder, lists
    /// fewer files per repository by default as their number grows.
    /// </summary>
    [Fact]
    public async Task Evidence_takes_any_number_of_repositories_and_lists_fewer_files_each_as_the_UI_does()
    {
        var calls = new List<object?[]>();
        var (operations, _) = McpFake<IWorkspaceAiGenerationOperations>.Create(new()
        {
            ["CollectEvidenceAsync"] = args =>
            {
                calls.Add(args);
                var scopes = (IReadOnlyList<GitEvidenceRepositoryScope>)args[4]!;
                return Task.FromResult(new GitEvidenceCollection([.. scopes.Select(s => Evidence(s.RepositoryId))], null));
            },
        });
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 40);
        List<int> repositoryIds;
        await using (var db = await server.CreateDbAsync())
        {
            var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).ToListAsync();
            foreach (var link in links)
            {
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "topic",
                });
            }

            await db.SaveChangesAsync();
            repositoryIds = [.. links.Select(l => l.RepositoryId)];
        }
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Read));

        var (status, payload) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId, purpose = "commit", repositoryIds, detail = "standard" }));

        Assert.StartsWith("result=matches", status);
        Assert.Equal(40, ((IReadOnlyList<GitEvidenceRepositoryScope>)Assert.Single(calls)[4]!).Count);
        Assert.Equal(40, payload.GetProperty("repositories").GetArrayLength());
        Assert.Equal(3_000, ((GitEvidenceLimits)Assert.Single(calls)[5]!).MaxPatchBytesPerRepository);
        Assert.Equal(15, GitEvidenceTool.DefaultFilesFor(40));
        Assert.Equal(30, GitEvidenceTool.DefaultFilesFor(20));
        Assert.Equal(3, GitEvidenceTool.DefaultFilesFor(1_000));
    }
    [Fact]
    public async Task Pull_request_evidence_without_a_base_compares_with_the_branch_the_head_was_created_from()
    {
        var (server, workspaceId, contextId, repositoryId, calls, _) = await StartAsync();
        await using var owned = server;
        await using (var db = await server.CreateDbAsync())
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceId == workspaceId);
            db.WorkspaceRepositoryBranchBaselines.Add(new WorkspaceRepositoryBranchBaseline
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "topic",
                ParentBranchName = "release/2.4", BaseCommitSha = "abc123", CreatedAtUtc = DateTime.UtcNow,
            });
            db.RepositoryBranches.AddRange(
                new RepositoryBranch { WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "origin/main", IsRemote = true, IsDefault = true },
                new RepositoryBranch { WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "origin/release/2.4", IsRemote = true });
            await db.SaveChangesAsync();
        }
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Read));

        var (status, _) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId, purpose = "pull_request", repositoryIds = new[] { repositoryId } }));

        Assert.StartsWith("result=matches", status);
        var scope = Assert.Single((IReadOnlyList<GitEvidenceRepositoryScope>)Assert.Single(calls)[4]!);
        Assert.Equal(("topic", "release/2.4"), (scope.HeadBranch, scope.BaseBranch));
    }

    [Fact]
    public async Task A_summary_has_no_patches_and_the_same_Git_state_has_the_same_evidence_id()
    {
        var (server, workspaceId, _, repositoryId, _, _) = await StartAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Read));

        var first = McpResultReader.Read(await Call(client, "gm_git_evidence", new { workspaceId, purpose = "commit", repositoryIds = new[] { repositoryId } })).Payload;
        var second = McpResultReader.Read(await Call(client, "gm_git_evidence", new { workspaceId, purpose = "commit", repositoryIds = new[] { repositoryId } })).Payload;

        Assert.DoesNotContain("\"patch\"", first.GetRawText());
        Assert.Equal(first.GetProperty("evidenceId").GetString(), second.GetProperty("evidenceId").GetString());
        var moved = Evidence(repositoryId);
        moved.HeadOid = "4444444";
        Assert.NotEqual(
            GitEvidenceTool.EvidenceId(GitEvidenceKind.Commit, GitCommitEvidenceMode.Staged, [Evidence(repositoryId)]),
            GitEvidenceTool.EvidenceId(GitEvidenceKind.Commit, GitCommitEvidenceMode.Staged, [moved]));
    }
}
