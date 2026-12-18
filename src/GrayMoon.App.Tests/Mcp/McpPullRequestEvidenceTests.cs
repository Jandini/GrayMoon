using System.Text;
using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Common.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// The pull request overview of <c>gm_git_evidence</c> and its binding to <c>gm_pull_request_create</c>: the overview
/// describes exactly the pull requests create would open, is expanded by id from its snapshot, and a create bound to it
/// is refused when it describes other pull requests or a branch moved.
/// </summary>
public sealed class McpPullRequestEvidenceTests
{
    private const McpCapabilities Full = McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush;

    private sealed class RecordingPullRequests : IWorkspacePullRequestOperations
    {
        public Task<IReadOnlyDictionary<int, MergeMethodOptions>> GetMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken) =>
            Task.FromResult(Operations.TestMergeMethods.Answer(requests));

        public List<CreatePullRequestRequest> Created { get; } = [];

        public Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(int workspaceId, IReadOnlyList<CreatePullRequestRequest> requests,
            IProgress<CreatePullRequestProgress>? progress, CancellationToken cancellationToken, WorkspaceFeatureContextId? contextId = null)
        {
            Created.AddRange(requests);
            return Task.FromResult<IReadOnlyList<CreatePullRequestResult>>(requests.Select(r => new CreatePullRequestResult
            {
                RepositoryId = r.RepositoryId, RepositoryName = r.RepositoryName, Success = true, PullRequestNumber = 7,
                PullRequestUrl = $"https://github.com/example-org/{r.RepositoryName}/pull/7",
            }).ToList());
        }

        public Task<MergeResult> MergeAsync(int workspaceId, int repositoryId, int prNumber, MergeMethod method, string? expectedHeadSha, CancellationToken cancellationToken, WorkspaceFeatureContextId? contextId = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<MergePullRequestResult>> MergeManyAsync(int workspaceId, IReadOnlyList<MergePullRequestRequest> requests, IProgress<MergePullRequestProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MergeResult> UpdateTitleAsync(int workspaceId, int repositoryId, int prNumber, string title, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MergeResult> CloseAsync(int workspaceId, int repositoryId, int prNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>The evidence a fake preparation returns: per repository many distinct files, so an overview must leave some out.</summary>
    private sealed class FakeEvidence
    {
        public List<AiPullRequestScope> Scopes { get; } = [];

        /// <summary>The source commit of every repository as the Worker would read it now, per call.</summary>
        public Func<int, string> HeadOid { get; set; } = _ => new string('a', 40);

        public int Files { get; set; } = 40;

        public Task<PullRequestEvidencePreparation> PrepareAsync(AiPullRequestScope scope)
        {
            Scopes.Add(scope);
            var call = Scopes.Count;
            var evidence = scope.Repositories.Select(r => new RepositoryGitEvidence
            {
                RepositoryId = r.RepositoryId,
                RepositoryName = $"repo{r.RepositoryId}",
                HeadRef = r.HeadBranch,
                BaseRef = "origin/" + r.BaseBranch,
                HeadOid = HeadOid(call),
                BaseOid = new string('b', 40),
                CommitCount = 1,
                Commits = [new GitEvidenceCommit { Oid = new string('c', 40), Subject = $"Rework repo{r.RepositoryId}", FilesChanged = Files, Added = Files * 20 }],
                TotalFiles = Files,
                TotalAdded = Files * 20,
                Files = [.. Enumerable.Range(1, Files).Select(i => new GitEvidenceFile
                {
                    Path = $"src/Module{i}/Part{r.RepositoryId}.cs",
                    Category = GitEvidenceFileCategory.Source,
                    Added = 20,
                    Deleted = 0,
                    Patch = "@@ -1 +1,20 @@\n" + string.Concat(Enumerable.Range(0, 20).Select(l => $"+repo{r.RepositoryId} module {i} line {l}\n")),
                })],
            }).ToList();
            var commits = evidence.Select(e => new PullRequestEvidenceCommits(
                e.RepositoryId, e.HeadRef!, scope.Repositories.Single(r => r.RepositoryId == e.RepositoryId).BaseBranch, e.HeadOid!, e.BaseOid!)).ToList();
            return Task.FromResult(new PullRequestEvidencePreparation(
                PullRequestEvidenceAggregator.Build(evidence), commits, PullRequestEvidencePreparation.FingerprintOf(commits), null));
        }
    }

    private sealed record Seeded(McpTestServer Server, RecordingPullRequests PullRequests, FakeEvidence Evidence, int WorkspaceId, int ContextId, int[] RepositoryIds);

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    /// <summary>
    /// A Feature of three repositories on <c>feature/login</c> created from <c>develop</c>: repo0 and repo1 have commits
    /// and an upstream, repo2 is still at its branch point.
    /// </summary>
    private static async Task<Seeded> FeatureAsync()
    {
        var pullRequests = new RecordingPullRequests();
        var evidence = new FakeEvidence();
        var (operations, _) = McpFake<IWorkspaceAiGenerationOperations>.Create(new()
        {
            ["PreparePullRequestEvidenceAsync"] = args => evidence.PrepareAsync((AiPullRequestScope)args[0]!),
        });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests);
            s.AddSingleton(operations);
        });
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 3);
        await using var db = await server.CreateDbAsync();
        var now = DateTime.UtcNow;
        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "login", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();

        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        for (var i = 0; i < links.Count; i++)
        {
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                WorktreePath = $@"C:\wt\{i}", BaseCommitSha = $"base{i}", ParentBranchName = "origin/develop",
                CreatedAt = now, State = WorkspaceFeatureRepositoryState.Ready,
            });
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                BranchName = "feature/login", HeadCommit = i == 2 ? "base2" : $"head{i}", BranchHasUpstream = true,
            });
            foreach (var remote in new[] { "main", "develop" })
                db.RepositoryBranches.Add(new RepositoryBranch { WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, BranchName = "origin/" + remote, IsRemote = true, IsDefault = remote == "main" });
        }

        await db.SaveChangesAsync();
        return new Seeded(server, pullRequests, evidence, workspaceId, context.WorkspaceFeatureContextId, links.Select(l => l.RepositoryId).ToArray());
    }

    private static async Task<JsonElement> OverviewAsync(McpClient client, Seeded f, int budgetTokens = 2_000)
    {
        var (status, payload) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "overview", budgetTokens }));
        Assert.StartsWith("result=matches", status);
        return payload;
    }

    [Fact]
    public async Task An_overview_describes_the_pull_requests_create_would_open_within_its_budget()
    {
        var f = await FeatureAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));

        var call = await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "overview", budgetTokens = 2_000 });
        var (_, payload) = McpResultReader.Read(call);

        // The same plan as create: repo2 needs no pull request, and each target is the parent branch.
        var scope = Assert.Single(f.Evidence.Scopes);
        Assert.Equal([(f.RepositoryIds[0], "feature/login", "develop"), (f.RepositoryIds[1], "feature/login", "develop")],
            scope.Repositories.Select(r => (r.RepositoryId, r.HeadBranch, r.BaseBranch)));
        Assert.StartsWith("ev-", payload.GetProperty("evidenceId").GetString());
        Assert.Equal(PullRequestEvidencePrompts.WritingRules, payload.GetProperty("writingRules").GetString());
        Assert.Equal(2, payload.GetProperty("repositoryIds").GetArrayLength());
        Assert.Equal(1, payload.GetProperty("skipped").GetProperty("count").GetInt32());
        Assert.True(payload.GetProperty("partial").GetBoolean());
        Assert.True(payload.GetProperty("omittedCount").GetInt32() > 0);
        var text = ((TextContentBlock)call.Content[0]).Text;
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 2_000 * 4 + 256, $"{Encoding.UTF8.GetByteCount(text)} bytes");
    }

    [Fact]
    public async Task An_overview_takes_no_base_branch_of_its_own()
    {
        var f = await FeatureAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));

        var (status, _) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "overview", baseBranch = "main" }));

        Assert.StartsWith("refused reason=BaseBranchNotAllowed", status);
        Assert.Empty(f.Evidence.Scopes);
    }

    [Fact]
    public async Task Expansions_return_named_ids_then_walk_what_the_overview_left_out_and_refuse_ids_it_does_not_have()
    {
        var f = await FeatureAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));
        var overview = await OverviewAsync(client, f);
        var evidenceId = overview.GetProperty("evidenceId").GetString();
        var omitted = overview.GetProperty("omitted").EnumerateArray().Select(o => o.GetString()!).ToList();

        var (_, named) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "expanded", evidenceId, evidenceIds = new[] { omitted[0] } }));
        Assert.Equal(omitted[0].Split(':')[0], Assert.Single(named.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        var (_, next) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "expanded", evidenceId, budgetTokens = 2_000 }));
        var first = next.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToList();
        // Regression (session report 2026-12-18, section 5): it returned facts without a diff, only a path line each. They are counted.
        Assert.All(next.GetProperty("items").EnumerateArray(), i => Assert.False(string.IsNullOrEmpty(i.GetProperty("diff").GetString())));
        Assert.True(next.GetProperty("withoutDiff").GetInt32() > 0);
        Assert.DoesNotContain(omitted[0].Split(':')[0], first);
        var (_, after) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "expanded", evidenceId, budgetTokens = 2_000 }));
        Assert.DoesNotContain(after.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).First(), first);

        var (unknown, _) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "expanded", evidenceId, evidenceIds = new[] { "n9999" } }));
        Assert.StartsWith("refused reason=EvidenceSelectionInvalid", unknown);
        var (expired, _) = McpResultReader.Read(await Call(client, "gm_git_evidence",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, purpose = "pull_request", detail = "expanded", evidenceId = "ev-0123456789abcdef", evidenceIds = new[] { "n1" } }));
        Assert.StartsWith("refused reason=EvidenceExpired", expired);
    }

    [Fact]
    public async Task Create_bound_to_unchanged_evidence_opens_the_pull_requests_it_describes()
    {
        var f = await FeatureAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));
        var evidenceId = (await OverviewAsync(client, f)).GetProperty("evidenceId").GetString();

        var receipt = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, evidenceId, title = "Rework the modules", waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1]], f.PullRequests.Created.Select(c => c.RepositoryId));
        // Read for the overview, checked before admission, and checked again under the lock.
        Assert.Equal(3, f.Evidence.Scopes.Count);
    }

    [Fact]
    public async Task Create_bound_to_evidence_whose_branch_moved_is_refused_and_sends_nothing()
    {
        var f = await FeatureAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));
        var evidenceId = (await OverviewAsync(client, f)).GetProperty("evidenceId").GetString();
        f.Evidence.HeadOid = _ => new string('d', 40);

        var (status, _) = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, evidenceId, title = "Rework the modules", waitMs = 15000 }));

        Assert.StartsWith("refused reason=EvidenceStale", status);
        Assert.Empty(f.PullRequests.Created);
    }

    [Fact]
    public async Task Create_bound_to_evidence_whose_branch_moves_before_the_lock_sends_nothing()
    {
        var f = await FeatureAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));
        var evidenceId = (await OverviewAsync(client, f)).GetProperty("evidenceId").GetString();
        // The overview is call 1 and the check before admission call 2; the branch moves before the check under the lock.
        f.Evidence.HeadOid = call => call >= 3 ? new string('d', 40) : new string('a', 40);

        var receipt = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, evidenceId, title = "Rework the modules", waitMs = 15000 })).Payload;

        Assert.Equal("Failed", receipt.GetProperty("outcome").GetString());
        Assert.Contains("EvidenceStale", receipt.GetRawText());
        Assert.Empty(f.PullRequests.Created);
    }

    [Fact]
    public async Task Create_bound_to_evidence_of_other_pull_requests_is_refused()
    {
        var f = await FeatureAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));
        var evidenceId = (await OverviewAsync(client, f)).GetProperty("evidenceId").GetString();

        var (status, _) = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, evidenceId, repositoryIds = new[] { f.RepositoryIds[0] }, title = "Rework", waitMs = 15000 }));

        Assert.StartsWith("refused reason=EvidenceScopeMismatch", status);
        Assert.Empty(f.PullRequests.Created);
    }

    [Theory]
    [InlineData(31)]
    [InlineData(50)]
    [InlineData(100)]
    [InlineData(201)]
    public void An_overview_of_many_repetitive_repositories_is_smaller_than_the_per_repository_listing(int count)
    {
        // The same dependency bump and the same shared file in every repository: one fact each, whatever the count.
        var repositories = Enumerable.Range(1, count).Select(i => new RepositoryGitEvidence
        {
            RepositoryId = i,
            RepositoryName = $"Service{i:000}",
            HeadRef = "feature/x",
            BaseRef = "origin/main",
            HeadOid = new string('a', 40),
            BaseOid = new string('b', 40),
            CommitCount = 1,
            Commits = [new GitEvidenceCommit { Oid = $"{i:x40}", Subject = "Update the logging package", FilesChanged = 2, Added = 3, Deleted = 1 }],
            TotalFiles = 2,
            TotalAdded = 3,
            TotalDeleted = 1,
            Files =
            [
                new GitEvidenceFile { Path = $"src/Service{i:000}.csproj", Category = GitEvidenceFileCategory.Project, Added = 1, Deleted = 1,
                    Patch = "@@ -3 +3 @@\n-    <PackageReference Include=\"Serilog\" Version=\"3.0.1\" />\n+    <PackageReference Include=\"Serilog\" Version=\"4.0.0\" />\n" },
                new GitEvidenceFile { Path = "src/Logging.cs", Category = GitEvidenceFileCategory.Source, Added = 2, Deleted = 0, PatchHash = "same",
                    Patch = "@@ -1 +1,2 @@\n+using Serilog;\n+// structured logging\n" },
            ],
        }).ToList();
        var index = PullRequestEvidenceAggregator.Build(repositories);

        var packet = PullRequestEvidencePacker.Pack(index, McpPullRequestEvidenceBudget, EvidenceProjection.Mcp);
        var overview = PullRequestEvidencePacker.AgentPayloadBytes(packet);
        var legacy = Encoding.UTF8.GetByteCount(McpResult.Serialize(repositories.Select(r => new
        {
            repositoryId = r.RepositoryId, name = r.RepositoryName, headRef = r.HeadRef, baseRef = r.BaseRef,
            files = r.Files.Select(file => new { path = file.Path, added = file.Added, deleted = file.Deleted, patch = file.Patch }),
            commits = r.Commits.Select(c => new { subject = c.Subject }),
        }).ToList()));

        Assert.False(packet.Coverage.IsPartial);
        Assert.Single(index.Units, u => u.Kind == EvidenceUnitKind.DependencyDelta);
        Assert.True(overview <= legacy * 0.6, $"overview {overview} bytes, legacy {legacy} bytes");
    }

    private const int McpPullRequestEvidenceBudget = 24_000;
}
