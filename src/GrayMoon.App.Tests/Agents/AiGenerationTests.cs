using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ai;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Common.Ai;
using GrayMoon.Common.Git;
using GrayMoon.Common.Manifest;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Agents;

public sealed class AiGenerationTests
{
    private static readonly WorkspaceFeatureContextId Context = new(1);

    private static string Definition(WorkspaceManifest manifest) => new WorkspaceManifestFile().Serialize(manifest);

    // ---- graymoon.json: the ai section is owned by the file ----

    [Fact]
    public async Task Rewriting_the_definition_keeps_the_ai_section_exactly()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var ai = new WorkspaceManifestAi([new("claude", "sonnet"), new("codex"), new("future-tool", "x1")]);
        var definition = Definition(await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with { Ai = ai });
        fixture.Bridge.RespondWithFile(ScriptedWorkerBridge.WithOtherProfile(definition));

        var result = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var write = Assert.Single(fixture.Bridge.Sent, s => s.Command == WorkerHubMethods.WriteRepositoryFile);
        Assert.Equal(definition, ManifestTestFixture.ToJson(write.Args).GetProperty("content").GetString());
    }

    [Fact]
    public async Task Drift_ignores_the_ai_section()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(Definition(await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with
        {
            Ai = new WorkspaceManifestAi([new("claude", "opus")]),
        }));

        Assert.False((await service.DetectDriftAsync(workspace.WorkspaceId)).HasDrift);
    }

    [Fact]
    public async Task Read_ai_returns_the_section_and_reports_a_broken_definition()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();

        fixture.Bridge.RespondWithFile(Definition(await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with
        {
            Ai = new WorkspaceManifestAi([new("codex", "gpt-5.1-codex")]),
        }));
        var (ai, error) = await service.ReadAiAsync(workspace.WorkspaceId);
        Assert.Null(error);
        Assert.Equal("gpt-5.1-codex", Assert.Single(ai!.Providers).Model);

        fixture.Bridge.RespondWithFile("{ not json");
        (ai, error) = await service.ReadAiAsync(workspace.WorkspaceId);
        Assert.Null(ai);
        Assert.NotNull(error);
    }

    // ---- Generation: one evidence request, one provider call, exact scope ----

    private sealed class Harness : IAsyncDisposable
    {
        public required ManifestTestFixture Fixture { get; init; }
        public required Workspace Workspace { get; init; }
        public required WorkspaceAiGenerationOperations Operations { get; init; }
        public required AgentEnvironmentStore Environment { get; init; }

        /// <summary>Answers one GenerateAiText request from its arguments; null uses <see cref="Generation"/>.</summary>
        public Func<JsonElement, object>? GenerationFor { get; set; }
        public bool CursorInstalled { get; set; }

        /// <summary>What the Worker's host check says of a CLI that is not installed.</summary>
        public string Problem { get; set; } = "not found";
        public required Dictionary<string, int> RepositoryIds { get; init; }
        public string ManifestContent { get; set; } = string.Empty;
        public Func<JsonElement, object> Evidence { get; set; } = _ => new { repositories = Array.Empty<object>() };
        public object Generation { get; set; } = new { success = true, json = """{"subject":"Add the feature","body":"Details."}""", errorKind = "None" };
        public bool ClaudeInstalled { get; set; } = true;

        /// <summary>When set, the Worker refuses to write graymoon.json with this message.</summary>
        public string? DefinitionWriteError { get; set; }

        /// <summary>This computer's settings file, graymoon.local.json, where the provider in use is recorded.</summary>
        public required LocalSettingsDisk Local { get; init; }

        /// <summary>The ai.providers entries of graymoon.local.json, as <see cref="AiEntries"/> gives them for graymoon.json.</summary>
        public string[] LocalAiEntries() =>
            Local.Manifest?.Ai is { } providers ? [.. providers.Select(p => p.Model is null ? p.Provider : p.Provider + "=" + p.Model)] : [];

        /// <summary>The ai.providers entries of the definition as it is on disk now, as "provider=model" ("provider" alone without a model).</summary>
        public string[] AiEntries() =>
            new WorkspaceManifestFile().TryParse(ManifestContent, out var manifest, out _) && manifest?.Ai is { } ai
                ? [.. ai.Providers.Select(p => p.Model is null ? p.Provider : p.Provider + "=" + p.Model)]
                : [];

        /// <summary>Which providers the Worker's host check lists. An older Worker does not know every id.</summary>
        public Func<string, bool> ProviderReported { get; set; } = _ => true;

        public IEnumerable<(string Command, JsonElement Args)> Sent =>
            Fixture.Bridge.Sent.Select(s => (s.Command, ManifestTestFixture.ToJson(s.Args)));

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }

    private static async Task<Harness> CreateHarnessAsync(WorkspaceManifestAi? ai = null)
    {
        var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var local = new LocalSettingsDisk();
        var manifestService = fixture.CreateService(LocalSettingsDisk.CreateService(fixture));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.WorkspaceFeatureContexts.Add(new WorkspaceFeatureContext { WorkspaceFeatureContextId = Context.Value, WorkspaceId = workspace.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var ids = await db.Repositories.ToDictionaryAsync(r => r.RepositoryName, r => r.RepositoryId);

        var environment = new AgentEnvironmentStore(fixture.Factory, new TestTokenProtector(), NullLogger<AgentEnvironmentStore>.Instance);
        var harness = new Harness
        {
            Fixture = fixture,
            Local = local,
            Workspace = workspace,
            RepositoryIds = ids,
            Environment = environment,
            Operations = new WorkspaceAiGenerationOperations(
                fixture.Bridge,
                fixture.Factory,
                new FakeWorkspacePathResolver(fixture.Factory),
                manifestService,
                new AiProviderAvailabilityCache(new HostInfoCache(NullLogger<HostInfoCache>.Instance, new CursorCliChoice(fixture.Factory))),
                new WorkspaceAiProviderPins(fixture.Factory),
                environment,
                Options.Create(new GitChangesOptions()),
                Options.Create(new AiGenerationOptions()),
                new GrayMoon.App.Services.Policy.WorkspaceRepositoryOperationPolicyService(
                    fixture.Factory,
                    NullLogger<GrayMoon.App.Services.Policy.WorkspaceRepositoryOperationPolicyService>.Instance),
                NullLogger<WorkspaceAiGenerationOperations>.Instance,
                new PullRequestEvidenceCache(TimeProvider.System)),
        };
        harness.ManifestContent = Definition(await manifestService.BuildFromDatabaseAsync(workspace.WorkspaceId) with { Ai = ai });

        fixture.Bridge.Handler = local.Wrap((command, args) => command switch
        {
            "GetFileContents" => new WorkerCommandResponse(true, new { content = harness.ManifestContent }, null),
            WorkerHubMethods.GetHostInfo => new WorkerCommandResponse(true, new
            {
                dotnetVersion = "10.0.0",
                gitVersion = "2.47.0",
                gitVersionToolVersion = "5.12.0",
                claudeVersion = harness.ClaudeInstalled ? "1.0" : null,
                cursorAgentVersion = (string?)null,
                aiProviders = AiProviderIds.All.Where(harness.ProviderReported).Select(id => new
                {
                    providerId = id,
                    isInstalled = (id == AiProviderIds.Claude && harness.ClaudeInstalled) || (id == AiProviderIds.Cursor && harness.CursorInstalled),
                    version = "1.0",
                    hasNoTools = id != AiProviderIds.Cursor,
                    problem = (id == AiProviderIds.Claude && harness.ClaudeInstalled) || (id == AiProviderIds.Cursor && harness.CursorInstalled) ? null : harness.Problem,
                }).ToArray(),
            }, null),
            WorkerHubMethods.CollectGitEvidence => new WorkerCommandResponse(true, harness.Evidence(ManifestTestFixture.ToJson(args)), null),
            WorkerHubMethods.WriteRepositoryFile => WriteDefinition(harness, ManifestTestFixture.ToJson(args)),
            WorkerHubMethods.GenerateAiText => new WorkerCommandResponse(true, harness.GenerationFor?.Invoke(ManifestTestFixture.ToJson(args)) ?? harness.Generation, null),
            _ => new WorkerCommandResponse(false, null, $"unexpected {command}"),
        });
        return harness;
    }

    private static WorkerCommandResponse WriteDefinition(Harness harness, JsonElement args)
    {
        if (harness.DefinitionWriteError is { } error)
            return new WorkerCommandResponse(true, new { success = false, errorMessage = error }, null);

        harness.ManifestContent = args.GetProperty("content").GetString()!;
        return new WorkerCommandResponse(true, new { success = true, written = true }, null);
    }

    private static object EvidenceFor(JsonElement request, Func<JsonElement, object>? perRepository = null) => new
    {
        repositories = request.GetProperty("repositories").EnumerateArray().Select(r => perRepository?.Invoke(r) ?? (object)new
        {
            repositoryId = r.GetProperty("repositoryId").GetInt32(),
            repositoryName = r.GetProperty("repositoryName").GetString(),
            success = true,
            totalFiles = 1,
            totalAdded = 3,
            files = new[] { new { path = "src/A.cs", change = "Modified", added = 3, deleted = 0, category = "Source", patch = "@@ -1 +1,3 @@\n+a\n+b\n+c\n" } },
        }).ToArray(),
        elapsedMs = 5,
    };

    [Fact]
    public async Task Commit_message_uses_one_evidence_request_and_exactly_one_provider_call_with_the_configured_model()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("claude", "sonnet")]));
        h.Evidence = request => EvidenceFor(request);
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged,
            [new(h.RepositoryIds["Api"], "feature/x"), new(h.RepositoryIds["Web"], "feature/x")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal("Add the feature\n\nDetails.", result.Value!.Message);

        var evidence = Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.CollectGitEvidence).Args;
        Assert.Equal("Commit", evidence.GetProperty("kind").GetString());
        Assert.Equal("Staged", evidence.GetProperty("commitMode").GetString());
        Assert.Equal(new[] { "Api", "Web" }, evidence.GetProperty("repositories").EnumerateArray().Select(r => r.GetProperty("repositoryName").GetString()!).Order().ToArray());

        var generation = Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText).Args;
        Assert.Equal("claude", generation.GetProperty("providerId").GetString());
        Assert.Equal("sonnet", generation.GetProperty("model").GetString());
        var prompt = generation.GetProperty("userPrompt").GetString()!;
        Assert.Contains("## repository Api", prompt);
        Assert.Contains("## repository Web", prompt);
        Assert.Contains("branch: feature/x", prompt);
    }

    [Fact]
    public async Task Evidence_alone_needs_no_provider_and_writes_nothing()
    {
        // No CLI installed, no ai section: a generation would stop before collecting; the evidence path must not.
        await using var h = await CreateHarnessAsync();
        h.ClaudeInstalled = false;
        h.Evidence = request => EvidenceFor(request);
        var before = h.ManifestContent;

        var collection = await h.Operations.CollectEvidenceAsync(
            GitEvidenceKind.Commit, h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All,
            [new GitEvidenceRepositoryScope { RepositoryId = h.RepositoryIds["Api"] }], new GitEvidenceLimits(), CancellationToken.None);

        Assert.Null(collection.Failure);
        Assert.Equal("Api", Assert.Single(collection.Repositories).RepositoryName);
        Assert.Equal([WorkerHubMethods.CollectGitEvidence], h.Sent.Select(s => s.Command).ToArray());
        Assert.Equal(before, h.ManifestContent);
    }

    [Fact]
    public async Task Evidence_for_a_repository_of_another_workspace_is_refused_before_the_Worker_is_asked()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);

        var collection = await h.Operations.CollectEvidenceAsync(
            GitEvidenceKind.Commit, h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All,
            [new GitEvidenceRepositoryScope { RepositoryId = 9999 }], new GitEvidenceLimits(), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.Evidence, collection.Failure!.Kind);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task A_provider_the_worker_did_not_report_is_unavailable_with_a_reason_instead_of_an_exception()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.ProviderReported = id => id == AiProviderIds.Claude;
        var missing = AiProviderIds.All.First(id => id != AiProviderIds.Claude);

        var menu = await h.Operations.GetProvidersAsync(h.Workspace.WorkspaceId, CancellationToken.None);

        Assert.True(menu.Options.Single(o => o.Id == AiProviderIds.Claude).IsAvailable);
        var option = menu.Options.Single(o => o.Id == missing);
        Assert.False(option.IsAvailable);
        Assert.False(string.IsNullOrWhiteSpace(option.Problem));

        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All, [new(h.RepositoryIds["Api"], "main")]);
        var result = await h.Operations.GenerateCommitMessageAsync(scope, missing, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(AiGenerationErrorKind.NotInstalled, result.Failure!.Kind);

        // An id no host check lists must fail with a message, never with "Sequence contains no matching element".
        var unknown = await h.Operations.GenerateCommitMessageAsync(scope, "not-a-provider", progress: null, CancellationToken.None);

        Assert.False(unknown.Success);
        Assert.False(string.IsNullOrWhiteSpace(unknown.Failure!.Message));
        Assert.DoesNotContain("Sequence contains", unknown.Failure.Message);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
    }

    [Fact]
    public async Task Without_a_configured_model_claude_runs_on_haiku()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        var generation = Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText).Args;
        Assert.Equal("haiku", generation.GetProperty("model").GetString());
        var menu = await h.Operations.GetProvidersAsync(h.Workspace.WorkspaceId, CancellationToken.None);
        Assert.Equal("haiku", menu.Options.Single(o => o.Id == AiProviderIds.Claude).Model);
        Assert.Equal("composer-2.5", menu.Options.Single(o => o.Id == AiProviderIds.Cursor).Model);
    }

    [Fact]
    public async Task Pull_request_evidence_uses_the_selected_target_of_each_repository()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new { success = true, json = """{"title":"Ship it","description":"Summary."}""", errorKind = "None" };
        var scope = new AiPullRequestScope(h.Workspace.WorkspaceId, Context,
        [
            new(h.RepositoryIds["Api"], "feature/BAM-2874", "release/2.0"),
            new(h.RepositoryIds["Web"], "feature/BAM-2874", "develop"),
        ]);

        var result = await h.Operations.GeneratePullRequestTextAsync(scope, AiProviderIds.Claude, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal("Ship it", result.Value!.Title);
        // Discovery names the branches; enrichment then reads between the commits discovery found.
        var requests = h.Sent.Where(s => s.Command == WorkerHubMethods.CollectGitEvidence).Select(s => s.Args).ToList();
        Assert.Equal(["Discovery", "Enrichment"], requests.Select(r => r.GetProperty("phase").GetString()));
        var repositories = requests[0]
            .GetProperty("repositories").EnumerateArray()
            .ToDictionary(r => r.GetProperty("repositoryName").GetString()!, r => (Head: r.GetProperty("headBranch").GetString(), Base: r.GetProperty("baseBranch").GetString()));
        Assert.Equal(("feature/BAM-2874", "release/2.0"), repositories["Api"]);
        Assert.Equal(("feature/BAM-2874", "develop"), repositories["Web"]);
        Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
    }

    [Fact]
    public async Task Pull_request_text_and_evidence_leave_out_dependency_updates_when_there_is_other_work()
    {
        await using var h = await CreateHarnessAsync();
        var apiId = h.RepositoryIds["Api"];
        static object Commit(string subject, long at) => new { oid = $"{at:x40}", committedAt = at, subject, filesChanged = 1, added = 2, deleted = 1 };
        // Api has real work; Web only has the dependency update that Update and Push committed.
        h.Evidence = request => EvidenceFor(request, r =>
        {
            var id = r.GetProperty("repositoryId").GetInt32();
            return new
            {
                repositoryId = id,
                repositoryName = r.GetProperty("repositoryName").GetString(),
                success = true,
                commitCount = id == apiId ? 3 : 1,
                totalFiles = 1,
                totalAdded = 3,
                files = new[] { new { path = "src/A.cs", change = "Modified", added = 3, deleted = 0, category = "Source", patch = "@@ -1 +1,3 @@\n+a\n+b\n+c\n" } },
                commits = id == apiId ? new[] { Commit("Expand text decoding", 1) } : [],
                dependencyCommits = id == apiId
                    ? new[] { Commit("chore(deps): update package versions", 2), Commit("chore(deps): update versions (1)", 3) }
                    : [Commit("chore(deps): update package versions", 4)],
            };
        });
        h.Generation = new { success = true, json = """{"title":"Ship it","description":"Summary."}""", errorKind = "None" };
        var scope = new AiPullRequestScope(h.Workspace.WorkspaceId, Context,
            [new(apiId, "meta-text", "main"), new(h.RepositoryIds["Web"], "meta-text", "main")]);

        var result = await h.Operations.GeneratePullRequestTextAsync(scope, AiProviderIds.Claude, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        var prompt = Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText).Args.GetProperty("userPrompt").GetString()!;
        Assert.Contains(" Expand text decoding (", prompt);
        Assert.DoesNotContain(" chore(deps): update", prompt);
        Assert.Contains("3 dependency update commits (chore(deps)) left out", prompt);

        // gm_git_evidence reads the same collection, so it gets the same history.
        var collection = await h.Operations.CollectEvidenceAsync(
            GitEvidenceKind.PullRequest, h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged,
            [new GitEvidenceRepositoryScope { RepositoryId = apiId, HeadBranch = "meta-text", BaseBranch = "main" },
             new GitEvidenceRepositoryScope { RepositoryId = h.RepositoryIds["Web"], HeadBranch = "meta-text", BaseBranch = "main" }],
            new GitEvidenceLimits(), CancellationToken.None);
        Assert.Equal(["Expand text decoding"], collection.Repositories.SelectMany(r => r.Commits).Select(c => c.Subject));
        Assert.Equal(3, collection.Repositories.Sum(r => r.DependencyCommitsLeftOut));
    }

    [Fact]
    public async Task One_repository_that_cannot_be_compared_stops_the_whole_generation()
    {
        await using var h = await CreateHarnessAsync();
        var webId = h.RepositoryIds["Web"];
        h.Evidence = request => EvidenceFor(request, r => r.GetProperty("repositoryId").GetInt32() == webId
            ? new
            {
                repositoryId = webId,
                repositoryName = "Web",
                success = false,
                errorCode = GitEvidenceErrorCodes.TargetBranchNotFound,
                errorMessage = "The target branch origin/release/9 is not in the local repository.",
            }
            : null!);
        var scope = new AiPullRequestScope(h.Workspace.WorkspaceId, Context,
        [
            new(h.RepositoryIds["Api"], "feature/a", "main"),
            new(webId, "feature/a", "release/9"),
        ]);

        var result = await h.Operations.GeneratePullRequestTextAsync(scope, AiProviderIds.Claude, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(AiGenerationErrorKind.Evidence, result.Failure!.Kind);
        Assert.Contains("Web", result.Failure.Message);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
    }

    [Fact]
    public async Task A_missing_or_identical_target_is_refused_before_any_git_work()
    {
        await using var h = await CreateHarnessAsync();
        var scope = new AiPullRequestScope(h.Workspace.WorkspaceId, Context,
        [
            new(h.RepositoryIds["Api"], "feature/a", ""),
            new(h.RepositoryIds["Web"], "feature/a", "feature/a"),
        ]);

        var result = await h.Operations.GeneratePullRequestTextAsync(scope, AiProviderIds.Claude, CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.Evidence, result.Failure!.Kind);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task Commit_message_reports_each_step_in_order_for_the_overlay()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("claude", "sonnet")]));
        h.Evidence = request => EvidenceFor(request);
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All,
            [new(h.RepositoryIds["Api"], "main"), new(h.RepositoryIds["Web"], "main")]);
        var steps = new List<string>();

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, new SynchronousProgress(steps.Add), CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal(
            ["Collecting the changes of 2 repositories...", "Writing the commit message with Claude..."],
            steps);
    }

    [Fact]
    public async Task A_cli_that_is_not_installed_fails_before_collecting_evidence()
    {
        await using var h = await CreateHarnessAsync();
        h.ClaudeInstalled = false;
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.NotInstalled, result.Failure!.Kind);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.CollectGitEvidence);
    }

    [Fact]
    public async Task An_unsafe_model_in_the_definition_is_a_configuration_error_and_nothing_runs()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("claude", "sonnet & calc")]));
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.Configuration, result.Failure!.Kind);
        Assert.DoesNotContain(h.Sent, s => s.Command is WorkerHubMethods.CollectGitEvidence or WorkerHubMethods.GenerateAiText);
    }

    [Fact]
    public async Task No_changes_in_scope_is_reported_without_calling_the_provider()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request, r => new
        {
            repositoryId = r.GetProperty("repositoryId").GetInt32(),
            repositoryName = r.GetProperty("repositoryName").GetString(),
            success = true,
            totalFiles = 0,
        });
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.NothingToDescribe, result.Failure!.Kind);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
    }

    [Fact]
    public async Task A_provider_answer_that_is_not_the_expected_shape_is_invalid_output()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new { success = true, json = """{"title":"wrong shape"}""", errorKind = "None" };
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.InvalidOutput, result.Failure!.Kind);
    }

    [Fact]
    public async Task Provider_failures_from_the_worker_keep_their_kind()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new { success = false, errorKind = "NotAuthenticated", errorMessage = "The CLI is not signed in." };
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.NotAuthenticated, result.Failure!.Kind);
        Assert.Equal("The CLI is not signed in.", result.Failure.Message);
    }

    [Fact]
    public async Task Worker_warning_is_kept_only_after_commit_validation_succeeds()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new
        {
            success = true,
            json = """{"subject":"Recovered subject","body":"Recovered body."}""",
            errorKind = "None",
            warning = new
            {
                code = AiGenerationWarningCodes.ProviderExitedAfterResult,
                message = AiGenerationWarning.WorkerCandidateMessage,
                correlationId = "op-abc",
            },
        };
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("Recovered subject\n\nRecovered body.", result.Value!.Message);
        Assert.NotNull(result.Warning);
        Assert.Equal(AiGenerationWarningCodes.ProviderExitedAfterResult, result.Warning!.Code);
        Assert.Equal(AiGenerationWarning.CommitUserMessage, result.Warning.Message);
        Assert.Equal("op-abc", result.Warning.CorrelationId);
    }

    [Fact]
    public async Task Worker_warning_is_dropped_when_commit_validation_fails()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new
        {
            success = true,
            json = """{"title":"not a commit"}""",
            errorKind = "None",
            warning = new
            {
                code = AiGenerationWarningCodes.ProviderExitedAfterResult,
                message = AiGenerationWarning.WorkerCandidateMessage,
                correlationId = "op-drop",
            },
        };
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(AiGenerationErrorKind.InvalidOutput, result.Failure!.Kind);
        Assert.Null(result.Warning);
    }

    [Fact]
    public async Task Missing_optional_warning_fields_remain_safe()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new { success = true, json = """{"subject":"Add the feature","body":"Details."}""", errorKind = "None" };
        var scope = new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]);

        var result = await h.Operations.GenerateCommitMessageAsync(scope, AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.Warning);
    }

    [Fact]
    public async Task Pull_request_warning_uses_pr_copy_after_validation()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new
        {
            success = true,
            json = """{"title":"Ship it","description":"Summary."}""",
            errorKind = "None",
            warning = new
            {
                code = AiGenerationWarningCodes.ProviderExitedAfterResult,
                message = AiGenerationWarning.WorkerCandidateMessage,
                correlationId = "op-pr",
            },
        };
        var scope = new AiPullRequestScope(h.Workspace.WorkspaceId, Context,
            [new(h.RepositoryIds["Api"], "feature/x", "main")]);

        var result = await h.Operations.GeneratePullRequestTextAsync(scope, AiProviderIds.Claude, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(AiGenerationWarning.PullRequestUserMessage, result.Warning!.Message);
        Assert.Equal("op-pr", result.Warning.CorrelationId);
    }

    [Fact]
    public async Task Provider_menu_combines_installed_clis_models_and_the_local_pin()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("claude", "opus"), new("codex", "bad model!"), new("other")]));

        await h.Operations.PinProviderAsync(h.Workspace.WorkspaceId, AiProviderIds.Claude, CancellationToken.None);
        var menu = await h.Operations.GetProvidersAsync(h.Workspace.WorkspaceId, CancellationToken.None);

        Assert.Equal(AiProviderIds.Claude, menu.PinnedProviderId);
        var claude = menu.Pinned!;
        Assert.True(claude.IsAvailable);
        Assert.Equal("opus", claude.Model);
        Assert.False(menu.Options.Single(o => o.Id == AiProviderIds.Cursor).IsAvailable);
        Assert.Contains("other", menu.Notice);

        await h.Operations.GetProvidersAsync(h.Workspace.WorkspaceId, CancellationToken.None);
        Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GetHostInfo);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GetAiProviders);
    }

    private static async Task StoreCursorChoiceAsync(Harness h, string? value)
    {
        await using var db = await h.Fixture.Factory.CreateDbContextAsync();
        await new GrayMoon.App.Repositories.AppSettingRepository(db).SetValueAsync("OpenIn.WindowsApp.cursor", value);
    }

    private static Task<AiGenerationResult<GeneratedCommitMessage>> GenerateWithAsync(Harness h, string providerId) =>
        h.Operations.GenerateCommitMessageAsync(
            new AiCommitScope(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]),
            providerId, null, CancellationToken.None);

    [Theory]
    [InlineData(null, null)]
    [InlineData("false", null)]
    [InlineData("true", null)]
    [InlineData("app", null)]
    [InlineData("cli", "grok")]
    [InlineData("cursorAgent", "cursor-agent")]
    public async Task Ai_text_for_cursor_is_checked_and_written_with_the_chosen_cli_only(string? stored, string? cli)
    {
        await using var h = await CreateHarnessAsync();
        h.CursorInstalled = true;
        h.Evidence = request => EvidenceFor(request);
        await StoreCursorChoiceAsync(h, stored);

        Assert.True((await GenerateWithAsync(h, AiProviderIds.Cursor)).Success);

        var asked = h.Sent.Where(s => s.Command is WorkerHubMethods.GetHostInfo or WorkerHubMethods.GenerateAiText).ToList();
        Assert.Equal([WorkerHubMethods.GetHostInfo, WorkerHubMethods.GenerateAiText], asked.Select(s => s.Command));
        Assert.All(asked, s => Assert.Equal(cli, s.Args.GetProperty("cursorCliName").GetString()));
    }

    /// <summary>The host check is kept between runs; the name of the CLI is not taken from it.</summary>
    [Fact]
    public async Task A_choice_stored_after_the_host_check_is_the_one_that_writes()
    {
        await using var h = await CreateHarnessAsync();
        h.CursorInstalled = true;
        h.Evidence = request => EvidenceFor(request);
        await StoreCursorChoiceAsync(h, "cli");
        Assert.True((await GenerateWithAsync(h, AiProviderIds.Cursor)).Success);

        await StoreCursorChoiceAsync(h, "cursorAgent");
        Assert.True((await GenerateWithAsync(h, AiProviderIds.Cursor)).Success);

        Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GetHostInfo);
        Assert.Equal(["grok", "cursor-agent"], h.Sent.Where(s => s.Command == WorkerHubMethods.GenerateAiText).Select(s => s.Args.GetProperty("cursorCliName").GetString()));
    }

    [Fact]
    public async Task The_cursor_choice_is_not_sent_for_another_provider()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        await StoreCursorChoiceAsync(h, "cursorAgent");

        Assert.True((await GenerateWithAsync(h, AiProviderIds.Claude)).Success);

        Assert.Null(h.Sent.Single(s => s.Command == WorkerHubMethods.GenerateAiText).Args.GetProperty("cursorCliName").GetString());
    }

    [Fact]
    public async Task A_chosen_cli_that_is_not_installed_is_named_in_the_menu_and_by_the_generation()
    {
        await using var h = await CreateHarnessAsync();
        h.Problem = "cursor-agent was not found on the Worker's PATH.";
        await StoreCursorChoiceAsync(h, "cursorAgent");

        var menu = await h.Operations.GetProvidersAsync(h.Workspace.WorkspaceId, CancellationToken.None);
        var cursor = menu.Options.Single(o => o.Id == AiProviderIds.Cursor);
        Assert.False(cursor.IsAvailable);
        Assert.Equal(h.Problem, cursor.Problem);

        var result = await GenerateWithAsync(h, AiProviderIds.Cursor);
        Assert.Equal((AiGenerationErrorKind.NotInstalled, h.Problem), (result.Failure!.Kind, result.Failure.Message));
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
    }

    [Fact]
    public async Task Without_the_worker_the_provider_menu_reads_no_definition_and_has_no_notice()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("claude", "opus")]));
        h.Fixture.Bridge.IsWorkerConnected = false;

        var menu = await h.Operations.GetProvidersAsync(h.Workspace.WorkspaceId, CancellationToken.None);

        // Was "Could not read graymoon.json: Worker not connected..." in the menu; the Worker card says it now.
        Assert.Null(menu.Notice);
        Assert.DoesNotContain(h.Sent, s => s.Command == "GetFileContents");
    }

    // ---- Environment variables: sent with the run; a known failure adds one and runs once more ----

    private const string CommitAnswer = """{"subject":"Add the feature","body":"Details."}""";

    private static readonly object IssuerFailure = new
    {
        success = false,
        errorKind = "ProviderFailed",
        errorMessage = "The CLI failed. (Error: unable to get local issuer certificate)",
        environmentFix = new { name = "NODE_OPTIONS", value = "--use-system-ca", appendToExisting = true },
    };

    private static AiCommitScope OneRepository(Harness h) =>
        new(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.Staged, [new(h.RepositoryIds["Api"], "main")]);

    private static async Task<Harness> CreateCursorHarnessAsync()
    {
        var h = await CreateHarnessAsync();
        h.CursorInstalled = true;
        h.Evidence = request => EvidenceFor(request);
        return h;
    }

    private static Dictionary<string, string>? EnvironmentOf(JsonElement generationArgs) =>
        generationArgs.TryGetProperty("environment", out var environment) && environment.ValueKind == JsonValueKind.Object
            ? environment.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
            : null;

    [Fact]
    public async Task The_provider_runs_with_the_variables_listed_for_it_and_for_all()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        Assert.Null(await h.Environment.SaveAsync(
        [
            new(AgentEnvironmentScopes.All, "SHARED", "1"),
            new(AiProviderIds.Claude, "CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP", "1"),
            new(AiProviderIds.Cursor, "NODE_OPTIONS", "--use-system-ca"),
        ]));

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        var environment = EnvironmentOf(Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText).Args);
        Assert.Equal(
            new Dictionary<string, string> { ["SHARED"] = "1", ["CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP"] = "1" },
            environment);
    }

    [Fact]
    public async Task Without_listed_variables_no_environment_is_sent()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);

        await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.Null(EnvironmentOf(Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText).Args));
    }

    [Fact]
    public async Task The_issuer_certificate_failure_adds_the_variable_and_the_second_run_answers()
    {
        await using var h = await CreateCursorHarnessAsync();
        h.GenerationFor = args => EnvironmentOf(args)?.GetValueOrDefault("NODE_OPTIONS") == "--use-system-ca"
            ? new { success = true, json = CommitAnswer, errorKind = "None" }
            : IssuerFailure;
        var steps = new List<string>();

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Cursor, new SynchronousProgress(steps.Add), CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal("Add the feature\n\nDetails.", result.Value!.Message);
        Assert.Equal(2, h.Sent.Count(s => s.Command == WorkerHubMethods.GenerateAiText));
        Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.CollectGitEvidence);

        // Stored for Cursor only, so the next run (and Open in Cursor) has it without failing first.
        Assert.Equal([new AgentEnvironmentVariable(AiProviderIds.Cursor, "NODE_OPTIONS", "--use-system-ca")], await h.Environment.GetAsync());

        // The user is told what GrayMoon changed, by name and never by value.
        Assert.Equal(AiGenerationWarningCodes.EnvironmentVariableAdded, result.Warning!.Code);
        Assert.Contains("NODE_OPTIONS", result.Warning.Message);
        Assert.Contains("Grok Build", result.Warning.Message);
        Assert.DoesNotContain("--use-system-ca", result.Warning.Message);
        Assert.Contains(steps, s => s.Contains("NODE_OPTIONS") && s.Contains("Trying again"));
    }

    [Fact]
    public async Task The_added_variable_keeps_the_node_options_the_user_already_listed()
    {
        await using var h = await CreateCursorHarnessAsync();
        await h.Environment.SaveAsync([new(AiProviderIds.Cursor, "NODE_OPTIONS", "--max-old-space-size=4096")]);
        var sentOptions = new List<string?>();
        h.GenerationFor = args =>
        {
            sentOptions.Add(EnvironmentOf(args)?.GetValueOrDefault("NODE_OPTIONS"));
            return sentOptions.Count == 1 ? IssuerFailure : new { success = true, json = CommitAnswer, errorKind = "None" };
        };

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Cursor, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal(["--max-old-space-size=4096", "--max-old-space-size=4096 --use-system-ca"], sentOptions);
        // Still one NODE_OPTIONS row for Cursor: the fix never lists a name twice.
        Assert.Equal("--max-old-space-size=4096 --use-system-ca", Assert.Single(await h.Environment.GetAsync()).Value);
    }

    [Fact]
    public async Task A_second_failure_is_reported_once_and_never_retried_again()
    {
        await using var h = await CreateCursorHarnessAsync();
        // A Worker that keeps naming the fix must not make the App loop.
        h.GenerationFor = _ => IssuerFailure;

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Cursor, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(AiGenerationErrorKind.ProviderFailed, result.Failure!.Kind);
        Assert.Contains("unable to get local issuer certificate", result.Failure.Message);
        Assert.Contains("GrayMoon added the environment variable NODE_OPTIONS", result.Failure.Message);
        Assert.Equal(2, h.Sent.Count(s => s.Command == WorkerHubMethods.GenerateAiText));
        Assert.Single(await h.Environment.GetAsync());

        // The variable is stored now, so the next click runs once: the fix is already in effect.
        await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Cursor, progress: null, CancellationToken.None);
        Assert.Equal(3, h.Sent.Count(s => s.Command == WorkerHubMethods.GenerateAiText));
        Assert.Single(await h.Environment.GetAsync());
    }

    [Fact]
    public async Task A_failure_without_a_fix_runs_once_and_stores_nothing()
    {
        await using var h = await CreateCursorHarnessAsync();
        h.Generation = new { success = false, errorKind = "NotAuthenticated", errorMessage = "The CLI is not signed in." };

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Cursor, progress: null, CancellationToken.None);

        Assert.Equal("The CLI is not signed in.", result.Failure!.Message);
        Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
        Assert.Empty(await h.Environment.GetAsync());
    }

    [Fact]
    public async Task A_fix_that_is_not_a_usable_variable_is_ignored()
    {
        await using var h = await CreateCursorHarnessAsync();
        h.Generation = new
        {
            success = false,
            errorKind = "ProviderFailed",
            errorMessage = "The CLI failed.",
            environmentFix = new { name = "BAD NAME", value = "1\n2", appendToExisting = false },
        };

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepository(h), AiProviderIds.Cursor, progress: null, CancellationToken.None);

        Assert.Equal("The CLI failed.", result.Failure!.Message);
        Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
        Assert.Empty(await h.Environment.GetAsync());
    }

    [Fact]
    public async Task The_pull_request_text_run_gets_the_same_fix_and_retry()
    {
        await using var h = await CreateCursorHarnessAsync();
        h.GenerationFor = args => EnvironmentOf(args) is null
            ? IssuerFailure
            : new { success = true, json = """{"title":"Ship it","description":"Summary."}""", errorKind = "None" };
        var scope = new AiPullRequestScope(h.Workspace.WorkspaceId, Context, [new(h.RepositoryIds["Api"], "feature/x", "main")]);

        var result = await h.Operations.GeneratePullRequestTextAsync(scope, AiProviderIds.Cursor, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal("Ship it", result.Value!.Title);
        Assert.Equal(AiGenerationWarningCodes.EnvironmentVariableAdded, result.Warning!.Code);
        Assert.Contains("NODE_OPTIONS", result.Warning.Message);
    }

    // ---- Local pin: one per workspace, never in graymoon.json ----

    [Fact]
    public async Task Pin_is_per_workspace_and_never_written_to_the_definition()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var other = await fixture.AddWorkspaceAsync("other");
        var pins = new WorkspaceAiProviderPins(fixture.Factory);

        await pins.SetAsync(workspace.WorkspaceId, AiProviderIds.Codex, CancellationToken.None);
        await pins.SetAsync(other.WorkspaceId, AiProviderIds.Cursor, CancellationToken.None);
        Assert.Equal(AiProviderIds.Codex, await pins.GetAsync(workspace.WorkspaceId, CancellationToken.None));
        Assert.Equal(AiProviderIds.Cursor, await pins.GetAsync(other.WorkspaceId, CancellationToken.None));

        await pins.SetAsync(workspace.WorkspaceId, null, CancellationToken.None);
        Assert.Null(await pins.GetAsync(workspace.WorkspaceId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => pins.SetAsync(workspace.WorkspaceId, "made-up", CancellationToken.None));

        await pins.SetAsync(workspace.WorkspaceId, AiProviderIds.Claude, CancellationToken.None);
        var service = fixture.CreateService();
        var text = Definition(await service.BuildFromDatabaseAsync(workspace.WorkspaceId));
        Assert.DoesNotContain("claude", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"ai\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pin_column_migration_is_strict_step_10_and_idempotent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GrayMoon.App.Data.AppDbContext>().UseSqlite(connection).Options;
        await using var db = new GrayMoon.App.Data.AppDbContext(options);
        await db.Database.CreateSchemaAsync();
        await using (var drop = connection.CreateCommand())
        {
            drop.CommandText = "ALTER TABLE \"Workspaces\" DROP COLUMN \"PinnedAiProviderId\"";
            await drop.ExecuteNonQueryAsync();
        }

        var step = Migrations.StrictSteps.Single(s => s.Version == 10);
        await step.Action(db);
        await Migrations.MigrateWorkspacePinnedAiProviderColumnAsync(db);

        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name='PinnedAiProviderId'";
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    // ---- Applying results never overwrites the user's text ----

    [Fact]
    public void Generated_text_is_applied_only_into_an_untouched_empty_field_for_an_unchanged_scope()
    {
        Assert.True(AiTextApplyPolicy.Decide("", "", false, AiTextApplyPolicy.StaleChangesReason).ApplyDirectly);

        var edited = AiTextApplyPolicy.Decide("", "typed meanwhile", false, AiTextApplyPolicy.StaleChangesReason);
        Assert.False(edited.ApplyDirectly);
        Assert.Equal(AiTextApplyPolicy.EditedReason, edited.Reason);

        var existing = AiTextApplyPolicy.Decide("my own message", "my own message", false, AiTextApplyPolicy.StaleChangesReason);
        Assert.False(existing.ApplyDirectly);
        Assert.Null(existing.Reason);

        var stale = AiTextApplyPolicy.Decide("", "", true, AiTextApplyPolicy.StaleBranchesReason);
        Assert.False(stale.ApplyDirectly);
        Assert.Equal(AiTextApplyPolicy.StaleBranchesReason, stale.Reason);
    }

    [Fact]
    public void Generated_text_that_overlapped_a_mutation_is_offered_with_a_reason_and_never_applied()
    {
        var overlapped = AiTextApplyPolicy.Decide("", "", false, AiTextApplyPolicy.StaleChangesReason, mutationOverlapped: true);
        Assert.False(overlapped.ApplyDirectly);
        Assert.Equal(AiTextApplyPolicy.MutationOverlapReason, overlapped.Reason);

        // Existing user text: still a suggestion; the overlap reason is added for the user.
        var existing = AiTextApplyPolicy.Decide("my own message", "my own message", false, AiTextApplyPolicy.StaleChangesReason, mutationOverlapped: true);
        Assert.False(existing.ApplyDirectly);
        Assert.Equal(AiTextApplyPolicy.MutationOverlapReason, existing.Reason);

        // A moved scope or an edit keeps its own, more specific reason.
        Assert.Equal(AiTextApplyPolicy.StaleChangesReason, AiTextApplyPolicy.Decide("", "", true, AiTextApplyPolicy.StaleChangesReason, true).Reason);
        Assert.Equal(AiTextApplyPolicy.EditedReason, AiTextApplyPolicy.Decide("", "typed", false, AiTextApplyPolicy.StaleChangesReason, true).Reason);

        // Not overlapped: unchanged behavior.
        Assert.True(AiTextApplyPolicy.Decide("", "", false, AiTextApplyPolicy.StaleChangesReason, mutationOverlapped: false).ApplyDirectly);
    }

    [Fact]
    public void Commit_scope_fingerprint_changes_when_a_watcher_rescan_lands_and_ignores_non_targets()
    {
        static WorkspaceGitChangesRepositoryView Repo(int id, int staged, int changed, long ticks) => new()
        {
            WorkspaceRepositoryId = id,
            RepositoryId = id,
            RepositoryName = $"r{id}",
            HeadCommit = "abc",
            StagedCount = staged,
            ChangedCount = changed,
            WorkerScannedAt = new DateTimeOffset(ticks, TimeSpan.Zero),
            Changes = [],
        };

        var before = AiTextApplyPolicy.CommitScopeFingerprint(WorkspaceCommitMode.Staged, [Repo(1, 2, 0, 100), Repo(2, 0, 5, 100)]);
        // Repository 2 has no staged files: not a Commit Staged target, so its rescan does not matter.
        Assert.Equal(before, AiTextApplyPolicy.CommitScopeFingerprint(WorkspaceCommitMode.Staged, [Repo(1, 2, 0, 100), Repo(2, 0, 6, 200)]));
        Assert.NotEqual(before, AiTextApplyPolicy.CommitScopeFingerprint(WorkspaceCommitMode.Staged, [Repo(1, 2, 0, 300), Repo(2, 0, 5, 100)]));
        Assert.NotEqual(before, AiTextApplyPolicy.CommitScopeFingerprint(WorkspaceCommitMode.All, [Repo(1, 2, 0, 100), Repo(2, 0, 5, 100)]));
    }

    [Fact]
    public void Pull_request_fingerprint_follows_the_selected_targets()
    {
        var a = new AiPullRequestScope(1, Context, [new(1, "feature/x", "release/2.0"), new(2, "feature/x", "main")]);
        var reordered = new AiPullRequestScope(1, Context, [new(2, "feature/x", "main"), new(1, "feature/x", "release/2.0")]);
        var retargeted = new AiPullRequestScope(1, Context, [new(1, "feature/x", "main"), new(2, "feature/x", "main")]);

        Assert.Equal(a.Fingerprint(), reordered.Fingerprint());
        Assert.NotEqual(a.Fingerprint(), retargeted.Fingerprint());
    }

    // ---- graymoon.json: the provider and model a run used are written back (issue 581) ----

    private static AiCommitScope OneRepositoryScope(Harness h) =>
        new(h.Workspace.WorkspaceId, Context, GitCommitEvidenceMode.All, [new(h.RepositoryIds["Api"], "main")]);

    /// <summary>Writes of graymoon.json. Recording the provider in use never writes it.</summary>
    private static int DefinitionWrites(Harness h) => h.Sent.Count(s => s.Command == WorkerHubMethods.WriteRepositoryFile
        && s.Args.GetProperty("filePath").GetString() != WorkspaceLocalManifestFile.FileName);

    [Fact]
    public async Task A_run_writes_the_provider_and_the_default_model_it_sent_into_this_computers_settings_once()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        var before = h.ManifestContent;

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Null(result.Warning);
        Assert.Equal(["claude=haiku"], h.LocalAiEntries());
        // The shared definition is never changed by a run, so an AI run leaves nothing to commit.
        Assert.Equal(before, h.ManifestContent);
        Assert.Equal(0, DefinitionWrites(h));

        // The next run finds its model in the local file and writes nothing.
        await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.Equal(1, h.Local.Writes);
        Assert.Equal(2, h.Sent.Count(s => s.Command == WorkerHubMethods.GenerateAiText));
    }

    [Fact]
    public async Task This_computers_entry_wins_over_the_shared_one_and_another_computer_keeps_the_team_model()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("claude", "sonnet")]));
        h.Evidence = request => EvidenceFor(request);
        h.Local.Content = WorkspaceLocalManifestFile.Serialize(WorkspaceLocalManifest.Empty with { Ai = [new("claude", "opus")] });

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        var generation = Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText).Args;
        Assert.Equal("opus", generation.GetProperty("model").GetString());
        Assert.Equal(["claude=sonnet"], h.AiEntries());
        Assert.Equal(0, h.Local.Writes);
    }

    [Fact]
    public async Task A_local_file_that_cannot_be_parsed_stops_the_run_and_is_not_overwritten()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        const string broken = "{ \"version\": 1, \"ai\": ";
        h.Local.Content = broken;

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
        Assert.Equal(broken, h.Local.Content);
        Assert.Equal(0, h.Local.Writes);
    }

    [Fact]
    public async Task An_entry_that_names_a_model_stays_as_written_and_a_provider_that_was_not_used_stays_out()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("claude", "sonnet")]));
        h.Evidence = request => EvidenceFor(request);

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal(0, DefinitionWrites(h));
        Assert.Equal(["claude=sonnet"], h.AiEntries());
    }

    [Fact]
    public async Task An_entry_without_a_model_gets_the_model_the_run_sent_and_the_other_entries_are_kept()
    {
        await using var h = await CreateHarnessAsync(new WorkspaceManifestAi([new("future-tool", "x1"), new("Cursor"), new("claude", "sonnet")]));
        h.Evidence = request => EvidenceFor(request);
        h.CursorInstalled = true;

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Cursor, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        var generation = Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText).Args;
        Assert.Equal(AiProviderConfiguration.DefaultModel(AiProviderIds.Cursor), generation.GetProperty("model").GetString());
        // The shared entries stay as written; this computer records the model it sent for the one it used.
        Assert.Equal(["future-tool=x1", "Cursor", "claude=sonnet"], h.AiEntries());
        Assert.Equal([AiProviderIds.Cursor + "=" + AiProviderConfiguration.DefaultModel(AiProviderIds.Cursor)], h.LocalAiEntries());
    }

    [Fact]
    public async Task A_run_that_never_reached_the_provider_writes_nothing()
    {
        await using var h = await CreateHarnessAsync();
        // The default evidence answer has no changes, so the run stops before the provider is called.

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
        Assert.Equal(0, DefinitionWrites(h));
        Assert.Empty(h.AiEntries());
    }

    [Fact]
    public async Task A_provider_that_failed_was_still_used_so_its_model_is_written()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        h.Generation = new { success = false, errorKind = "ProviderFailed", errorMessage = "The model haiku is not available." };

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("The model haiku is not available.", result.Failure!.Message);
        Assert.Equal(["claude=haiku"], h.LocalAiEntries());
        Assert.Empty(h.AiEntries());
    }

    [Fact]
    public async Task When_this_computers_settings_cannot_be_written_the_text_is_kept_and_a_warning_says_so()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => EvidenceFor(request);
        // Git tracks graymoon.local.json, so writing it would share it: nothing is written.
        h.Local.Tracked = true;

        var result = await h.Operations.GenerateCommitMessageAsync(OneRepositoryScope(h), AiProviderIds.Claude, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        Assert.Equal("Add the feature\n\nDetails.", result.Value!.Message);
        Assert.Equal(AiGenerationWarningCodes.DefinitionNotUpdated, result.Warning!.Code);
        Assert.Equal(
            $"graymoon.local.json could not be updated with the Claude model in use: {GrayMoon.App.Services.WorkspaceManifest.WorkspaceLocalSettings.TrackedMessage}",
            result.Warning.Message);
        Assert.Null(h.Local.Content);
        Assert.Equal(0, DefinitionWrites(h));
    }

    [Fact]
    public async Task Recording_the_provider_in_use_does_nothing_without_a_definition_file()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { errorMessage = "File not found: graymoon.json" }, null)
            : new WorkerCommandResponse(false, null, $"unexpected {command}");

        var result = await service.RecordAiProviderInUseAsync(workspace.WorkspaceId, AiProviderIds.Claude, "haiku");

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain(fixture.Bridge.Sent, s => s.Command == WorkerHubMethods.WriteRepositoryFile);
    }

    // ---- Pull request evidence engine: discovery, enrichment, cache, hierarchy ----

    /// <summary>
    /// A Worker that answers each phase as the real one does: discovery says "unchanged" only for the expected commits,
    /// enrichment returns patches for the files asked. <paramref name="headOid"/> is the current source commit.
    /// </summary>
    private static object PhasedEvidence(JsonElement request, Func<string> headOid, int files = 1, int commits = 1)
    {
        var phase = request.GetProperty("phase").GetString();
        const string baseOid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        return new
        {
            repositories = request.GetProperty("repositories").EnumerateArray().Select(r =>
            {
                var id = r.GetProperty("repositoryId").GetInt32();
                var name = r.GetProperty("repositoryName").GetString();
                var head = headOid();
                string Patch(int i) => $"@@ -1 +1,3 @@\n+{name} change {i} a\n+b\n+c\n";
                if (phase == "Enrichment")
                {
                    return (object)new
                    {
                        repositoryId = id,
                        repositoryName = name,
                        success = true,
                        headOid = head,
                        mergeBaseOid = baseOid,
                        files = r.GetProperty("files").EnumerateArray().Select(f =>
                        {
                            var path = f.GetProperty("path").GetString()!;
                            return new { path, change = "Modified", added = 3, deleted = 0, category = "Source", patch = Patch(int.Parse(path[5..^3])), patchHash = (string?)null };
                        }).ToArray(),
                    };
                }

                if (r.TryGetProperty("expectedHeadOid", out var expected) && expected.GetString() == head
                    && r.GetProperty("expectedBaseOid").GetString() == baseOid)
                {
                    return new { repositoryId = id, repositoryName = name, success = true, unchanged = true, headOid = head, baseOid };
                }

                return new
                {
                    repositoryId = id,
                    repositoryName = name,
                    success = true,
                    headRef = r.GetProperty("headBranch").GetString(),
                    baseRef = "origin/" + r.GetProperty("baseBranch").GetString(),
                    headOid = head,
                    baseOid,
                    mergeBaseOid = baseOid,
                    commitCount = commits,
                    commits = Enumerable.Range(1, commits).Select(c => new { oid = $"{id * 1000 + c:x40}", committedAt = c, subject = $"Change {c} in {name} with its own words {c * 7}", filesChanged = 1, added = 3, deleted = 0 }).ToArray(),
                    totalFiles = files,
                    totalAdded = files * 3,
                    files = Enumerable.Range(1, files).Select(i => new { path = $"src/F{i}.cs", change = "Modified", added = 3, deleted = 0, category = "Source" }).ToArray(),
                };
            }).ToArray(),
            elapsedMs = 1,
        };
    }

    private static AiPullRequestScope PullRequestScope(Harness h) => new(h.Workspace.WorkspaceId, Context,
        [new(h.RepositoryIds["Api"], "feature/x", "main"), new(h.RepositoryIds["Web"], "feature/x", "main")]);

    [Fact]
    public async Task A_second_generation_of_the_same_commits_reads_only_the_refs_and_writes_from_the_same_evidence()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => PhasedEvidence(request, () => "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        h.Generation = new { success = true, json = """{"title":"Ship it","description":"Summary."}""", errorKind = "None" };

        var first = await h.Operations.GeneratePullRequestTextAsync(PullRequestScope(h), AiProviderIds.Claude, CancellationToken.None);
        var firstPrompt = h.Sent.Last(s => s.Command == WorkerHubMethods.GenerateAiText).Args.GetProperty("userPrompt").GetString();
        var before = h.Sent.Count(s => s.Command == WorkerHubMethods.CollectGitEvidence);
        var second = await h.Operations.GeneratePullRequestTextAsync(PullRequestScope(h), AiProviderIds.Claude, CancellationToken.None);

        Assert.True(first.Success, first.Failure?.Message);
        Assert.True(second.Success, second.Failure?.Message);
        Assert.Equal(2, before);
        var again = h.Sent.Where(s => s.Command == WorkerHubMethods.CollectGitEvidence).Skip(before).Select(s => s.Args).ToList();
        var discovery = Assert.Single(again);
        Assert.Equal("Discovery", discovery.GetProperty("phase").GetString());
        Assert.All(discovery.GetProperty("repositories").EnumerateArray(), r => Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", r.GetProperty("expectedHeadOid").GetString()));
        Assert.Equal(firstPrompt, h.Sent.Last(s => s.Command == WorkerHubMethods.GenerateAiText).Args.GetProperty("userPrompt").GetString());
        Assert.NotNull(first.EvidenceFingerprint);
        Assert.Equal(first.EvidenceFingerprint, second.EvidenceFingerprint);
    }

    [Fact]
    public async Task A_branch_that_moved_is_read_again_and_gets_another_fingerprint()
    {
        await using var h = await CreateHarnessAsync();
        var head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        h.Evidence = request => PhasedEvidence(request, () => head);
        h.Generation = new { success = true, json = """{"title":"Ship it","description":"Summary."}""", errorKind = "None" };

        var first = await h.Operations.GeneratePullRequestTextAsync(PullRequestScope(h), AiProviderIds.Claude, CancellationToken.None);
        head = "cccccccccccccccccccccccccccccccccccccccc";
        var second = await h.Operations.GeneratePullRequestTextAsync(PullRequestScope(h), AiProviderIds.Claude, CancellationToken.None);

        Assert.True(second.Success, second.Failure?.Message);
        Assert.Equal(["Discovery", "Enrichment", "Discovery", "Enrichment"],
            h.Sent.Where(s => s.Command == WorkerHubMethods.CollectGitEvidence).Select(s => s.Args.GetProperty("phase").GetString()));
        Assert.NotEqual(first.EvidenceFingerprint, second.EvidenceFingerprint);
    }

    [Fact]
    public async Task An_unchanged_answer_for_a_repository_that_was_never_read_fails_instead_of_describing_nothing()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => new
        {
            repositories = request.GetProperty("repositories").EnumerateArray().Select(r => new
            {
                repositoryId = r.GetProperty("repositoryId").GetInt32(),
                repositoryName = r.GetProperty("repositoryName").GetString(),
                success = true,
                unchanged = true,
            }).ToArray(),
        };

        var result = await h.Operations.GeneratePullRequestTextAsync(PullRequestScope(h), AiProviderIds.Claude, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(AiGenerationErrorKind.Evidence, result.Failure!.Kind);
        Assert.DoesNotContain(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
    }

    [Fact]
    public async Task Evidence_too_large_for_one_prompt_is_read_in_bounded_parts_whose_notes_must_cite_evidence()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => PhasedEvidence(request, () => "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", files: 200, commits: 60);
        h.GenerationFor = args =>
        {
            if (args.GetProperty("jsonSchema").GetString() != PullRequestEvidencePrompts.LedgerSchema)
                return new { success = true, json = """{"title":"Ship it","description":"Summary."}""", errorKind = "None" };
            var id = System.Text.RegularExpressions.Regex.Match(args.GetProperty("userPrompt").GetString()!, @"\n- ([nc]\d+) ").Groups[1].Value;
            return new { success = true, json = $$"""{"claims":[{"text":"Adds the files","evidence":["{{id}}"]}],"unresolved":[]}""", errorKind = "None" };
        };

        var result = await h.Operations.GeneratePullRequestTextAsync(PullRequestScope(h), AiProviderIds.Claude, CancellationToken.None);

        Assert.True(result.Success, result.Failure?.Message);
        var calls = h.Sent.Where(s => s.Command == WorkerHubMethods.GenerateAiText).Select(s => s.Args).ToList();
        Assert.InRange(calls.Count, 2, WorkspaceAiGenerationOperations.MaxMapCalls + 1);
        Assert.All(calls[..^1], c => Assert.Equal(PullRequestEvidencePrompts.LedgerSchema, c.GetProperty("jsonSchema").GetString()));
        var final = calls[^1];
        Assert.Equal(AiOutputSchemas.PullRequest, final.GetProperty("jsonSchema").GetString());
        Assert.Contains("summaries, not independent evidence", final.GetProperty("userPrompt").GetString());
        Assert.Contains("- Adds the files [", final.GetProperty("userPrompt").GetString());
        Assert.All(calls, c => Assert.True(c.GetProperty("userPrompt").GetString()!.Length + c.GetProperty("systemPrompt").GetString()!.Length
                                           + c.GetProperty("jsonSchema").GetString()!.Length <= AiPromptBudget.PullRequest.MaxChars));
    }

    [Fact]
    public async Task A_note_that_cites_no_evidence_stops_the_generation_before_the_text_is_written()
    {
        await using var h = await CreateHarnessAsync();
        h.Evidence = request => PhasedEvidence(request, () => "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", files: 200, commits: 60);
        h.GenerationFor = _ => new { success = true, json = """{"claims":"not a list","unresolved":[]}""", errorKind = "None" };

        var result = await h.Operations.GeneratePullRequestTextAsync(PullRequestScope(h), AiProviderIds.Claude, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(AiGenerationErrorKind.InvalidOutput, result.Failure!.Kind);
        Assert.Single(h.Sent, s => s.Command == WorkerHubMethods.GenerateAiText);
    }
}
