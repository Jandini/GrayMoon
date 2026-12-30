using System.Text.Json.Nodes;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Common.Manifest;
using GrayMoon.Application.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests;

public sealed class CodeGraphWorkspaceTests
{
    [Fact]
    public void Config_file_lists_every_source_repository_folder()
    {
        var content = CodeGraphConfigFile.Apply(null, ["Web", "Api", "api"]);

        Assert.Equal("{\n  \"include\": [\n    \"Api/\",\n    \"Web/\"\n  ]\n}\n", content);
    }

    [Fact]
    public void Config_file_keeps_other_properties_and_the_include_position()
    {
        const string existing = "{\n  \"exclude\": [\"**/bin/**\"],\n  \"Include\": [\"Old/\"],\n  \"x\": 1\n}\n";

        var content = CodeGraphConfigFile.Apply(existing, ["Api"]);

        using var doc = JsonDocument.Parse(content!);
        Assert.Equal(["exclude", "Include", "x"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(["Api/"], doc.RootElement.GetProperty("Include").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(1, doc.RootElement.GetProperty("x").GetInt32());
    }

    [Fact]
    public void Config_file_with_crlf_line_endings_is_rewritten_byte_identical()
    {
        const string existing = "{\r\n  \"include\": [\r\n    \"Api/\"\r\n  ]\r\n}\r\n";

        Assert.Equal(existing, CodeGraphConfigFile.Apply(existing, ["Api"]));
    }

    [Fact]
    public void Config_file_that_is_not_json_is_never_overwritten()
    {
        Assert.Null(CodeGraphConfigFile.Apply("{ not json", ["Api"]));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", true)]
    [InlineData("\"False\"", false)]
    public void Definition_reads_codegraph(string value, bool expected)
    {
        var json = "{\"version\":1,\"workspace\":{\"name\":\"ws\"},\"codegraph\":" + value + "}";

        Assert.True(new WorkspaceManifestFile().TryParse(json, out var manifest, out var error), error);
        Assert.Equal(expected, manifest!.CodeGraph);
    }

    [Fact]
    public void Definition_without_codegraph_does_not_write_it()
    {
        Assert.True(new WorkspaceManifestFile().TryParse("{\"version\":1,\"workspace\":{\"name\":\"ws\"}}", out var manifest, out _));

        Assert.Null(manifest!.CodeGraph);
        Assert.DoesNotContain("codegraph", new WorkspaceManifestFile().Serialize(manifest), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"codegraph\": true", new WorkspaceManifestFile().Serialize(manifest with { CodeGraph = true }), StringComparison.Ordinal);
    }

    [Fact]
    public void Definition_with_an_invalid_codegraph_value_is_rejected()
    {
        Assert.False(new WorkspaceManifestFile().TryParse("{\"version\":1,\"workspace\":{\"name\":\"ws\"},\"codegraph\":\"yes\"}", out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public async Task Setting_codegraph_writes_the_flag_and_a_later_rewrite_keeps_it()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var file = new WorkspaceManifestFile();
        var built = await service.BuildFromDatabaseAsync(workspace.WorkspaceId);
        var current = file.Serialize(built with { CodeGraph = false });
        fixture.Bridge.Handler = (command, args) =>
        {
            if (command == "GetFileContents")
                return new WorkerCommandResponse(true, new { content = current }, null);

            if (command == WorkerHubMethods.WriteRepositoryFile)
            {
                current = ManifestTestFixture.ToJson(args).GetProperty("content").GetString()!;
                return new WorkerCommandResponse(true, new { success = true, written = true }, null);
            }

            return new WorkerCommandResponse(true, new { success = true }, null);
        };

        var set = await service.SetCodeGraphEnabledAsync(workspace.WorkspaceId, true);

        Assert.True(set.Success, set.Error);
        Assert.True(file.TryParse(current, out var written, out var writeError), writeError);
        Assert.True(written!.CodeGraph);
        Assert.Equal(built.Repositories.Count, written.Repositories.Count);

        var rewrite = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(rewrite.Success, rewrite.Error);
        Assert.True(file.TryParse(current, out var kept, out var keptError), keptError);
        Assert.True(kept!.CodeGraph);
    }

    [Fact]
    public async Task Settings_saved_from_a_feature_change_that_feature_definition_and_not_the_workspace_one()
    {
        // Unticking Use CodeGraph inside a Feature used to rewrite graymoon.json and .gitignore of the special
        // Workspace and leave the Feature's own files as they were.
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var file = new WorkspaceManifestFile();
        var special = fixture.CreateService();
        var seeded = file.Serialize(await special.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = true });
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ws/graymoon.json"] = seeded,
            ["feature-x/graymoon.json"] = seeded,
        };
        fixture.Bridge.Handler = (command, args) =>
        {
            var json = ManifestTestFixture.ToJson(args);
            var key = json.GetProperty("workspaceName").GetString() + "/" + json.GetProperty("filePath").GetString();
            if (command == "GetFileContents")
                return new WorkerCommandResponse(true, new { content = files.GetValueOrDefault(key) }, null);

            if (command == WorkerHubMethods.WriteRepositoryFile)
                files[key] = json.GetProperty("content").GetString()!;
            return new WorkerCommandResponse(true, new { success = true, written = true }, null);
        };
        var feature = new WorkspaceManifestService(
            fixture.Factory,
            file,
            fixture.Bridge,
            new ContextFolderPathResolver(),
            new FakeFeatureContextResolver(),
            NullLogger<WorkspaceManifestService>.Instance).ForContext(new WorkspaceFeatureContextId(42));

        var set = await feature.SetCodeGraphEnabledAsync(workspace.WorkspaceId, false);
        var synced = await feature.SyncDefinitionToDiskAsync(workspace.WorkspaceId);

        Assert.True(set.Success, set.Error);
        Assert.Null(synced);
        Assert.False(await feature.GetCodeGraphSwitchAsync(workspace.WorkspaceId));
        Assert.Contains("\"codegraph\": false", files["feature-x/graymoon.json"], StringComparison.Ordinal);
        Assert.Equal(seeded, files["ws/graymoon.json"]);
        Assert.DoesNotContain(files.Keys, key => key.StartsWith("ws/", StringComparison.Ordinal) && key != "ws/graymoon.json");
        Assert.Contains("feature-x/.gitignore", files.Keys);
    }

    /// <summary>Context 42 is a Feature in folder <c>feature-x</c>; every other context is the special Workspace <c>ws</c>.</summary>
    private sealed class ContextFolderPathResolver : IWorkspaceContextPathResolver
    {
        public Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkerWorkspaceArgs(ManifestTestFixture.WorkspaceRoot, contextId.Value == 42 ? "feature-x" : "ws", "ws-root"));
    }

    [Fact]
    public async Task Setting_codegraph_without_a_workspace_repository_fails_in_the_open()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.AddWorkspaceAsync("plain");

        var result = await fixture.CreateService().SetCodeGraphEnabledAsync(workspace.WorkspaceId, true);

        Assert.False(result.Success);
        Assert.Equal(WorkspaceManifestService.CodeGraphNeedsWorkspaceRepositoryMessage, result.Error);
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command == WorkerHubMethods.WriteRepositoryFile);
    }

    [Fact]
    public async Task Write_manifest_keeps_codegraph_from_the_file()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        var definition = new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = true });
        fixture.Bridge.RespondWithFile(ScriptedWorkerBridge.WithOtherProfile(definition));

        var result = await service.WriteAuthoritativeManifestAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var write = Assert.Single(fixture.Bridge.Sent, sent => sent.Command == WorkerHubMethods.WriteRepositoryFile);
        Assert.Equal(definition, ManifestTestFixture.ToJson(write.Args).GetProperty("content").GetString());
    }

    [Fact]
    public async Task Drift_ignores_codegraph()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = true }));

        var drift = await service.DetectDriftAsync(workspace.WorkspaceId);

        Assert.False(drift.HasDrift);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task Codegraph_is_enabled_only_by_the_definition(bool? codeGraph, bool expected)
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = codeGraph }));

        Assert.Equal(expected, await service.IsCodeGraphEnabledAsync(workspace.WorkspaceId));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, null)]
    public async Task Codegraph_switch_keeps_an_explicit_false_distinct_from_absent(bool? codeGraph, bool? expected)
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.RespondWithFile(new WorkspaceManifestFile().Serialize(await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = codeGraph }));

        Assert.Equal(expected, await service.GetCodeGraphSwitchAsync(workspace.WorkspaceId));
    }

    [Fact]
    public void Build_output_of_a_dotnet_repository_is_excluded_once_and_a_removed_entry_stays_removed()
    {
        var first = CodeGraphConfigFile.Apply(null, ["Api", "Tool"], ["Api"])!;

        Assert.Equal(["Api/**/bin/", "Api/**/obj/"], Excluded(first));
        Assert.Equal(["Tool"], CodeGraphConfigFile.NamesWithoutBuildOutputDecision(first, ["Api", "Tool"]));
        Assert.Equal(first, CodeGraphConfigFile.Apply(first, ["Api", "Tool"], ["Api"]));

        var edited = JsonNode.Parse(first)!.AsObject();
        edited["exclude"] = new JsonArray();
        var later = CodeGraphConfigFile.Apply(edited.ToJsonString(), ["Api", "Tool", "Web"], ["Api", "Web"])!;

        Assert.Equal(["Web/**/bin/", "Web/**/obj/"], Excluded(later));
    }

    [Fact]
    public void A_pattern_for_every_folder_is_not_repeated_per_repository_and_other_entries_stay()
    {
        var content = CodeGraphConfigFile.Apply("""{ "exclude": ["**/bin/", "docs/"] }""", ["Api"], ["Api"])!;

        Assert.Equal(["**/bin/", "docs/", "Api/**/obj/"], Excluded(content));
    }

    [Theory]
    [InlineData("""{ "exclude": "docs/" }""")]
    [InlineData("""{ "graymoon": true }""")]
    public void A_property_of_another_shape_is_left_as_it_is(string existing)
    {
        var content = CodeGraphConfigFile.Apply(existing, ["Api"], ["Api"])!;

        var expected = JsonNode.Parse(existing)!.AsObject();
        var actual = JsonNode.Parse(content)!.AsObject();
        actual.Remove("include");
        Assert.True(JsonNode.DeepEquals(expected, actual));
    }

    private static string[] Excluded(string content) =>
        JsonNode.Parse(content)!["exclude"]!.AsArray().Select(e => e!.GetValue<string>()).ToArray();

    [Fact]
    public async Task Write_codegraph_config_creates_the_file_in_the_workspace_repository()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var service = fixture.CreateService();
        fixture.Bridge.Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { errorMessage = "File not found: codegraph.json" }, null)
            : new WorkerCommandResponse(true, new { success = true, written = true }, null);

        var result = await service.WriteCodeGraphConfigAsync(workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        var args = ManifestTestFixture.ToJson(Assert.Single(fixture.Bridge.Sent, s => s.Command == WorkerHubMethods.WriteRepositoryFile).Args);
        Assert.Equal(CodeGraphConfigFile.FilePath, args.GetProperty("filePath").GetString());
        Assert.Equal("ws-root", args.GetProperty("repositoryName").GetString());
        Assert.Equal(CodeGraphConfigFile.Apply(null, ["Api", "Web"]), args.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(true, new[] { "ws/graymoon.json", "ws/.gitignore", "ws/codegraph.json" })]
    [InlineData(false, new[] { "ws/graymoon.json", "ws/.gitignore" })]
    public async Task Sync_definition_writes_codegraph_config_only_when_enabled(bool enabled, string[] expected)
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var disk = new SharedFilesDisk(fixture.Bridge);
        disk.Files["ws/graymoon.json"] = new WorkspaceManifestFile().Serialize(new WorkspaceManifest(
            1, new WorkspaceManifestWorkspace(new WorkspaceManifestProfile("dotnet", "none", "none")), [], [], CodeGraph: enabled));

        var error = await fixture.CreateService().SyncDefinitionToDiskAsync(workspace.WorkspaceId);

        Assert.Null(error);
        Assert.Equal(expected, disk.Written);
    }

    [Fact]
    public async Task Feature_init_does_nothing_when_codegraph_is_off()
    {
        var bridge = new ScriptedWorkerBridge();
        var service = CreateFeatureService(new RecordingManifestService { CodeGraphEnabled = false }, bridge);

        Assert.Equal(FeatureCodeGraphService.Disabled, (await service.InitializeAsync(7, new WorkspaceFeatureContextId(2))).Outcome);
        Assert.Empty(bridge.Sent);
    }

    [Fact]
    public async Task Feature_init_runs_when_create_asked_even_if_the_switch_is_off()
    {
        var manifest = new RecordingManifestService { CodeGraphEnabled = false };
        var bridge = new ScriptedWorkerBridge { Handler = (_, _) => new WorkerCommandResponse(true, new { outcome = "Started" }, null) };
        var service = CreateFeatureService(manifest, bridge);

        var started = await service.InitializeAsync(7, new WorkspaceFeatureContextId(2), honorDefinitionSwitch: false);

        Assert.Equal("Started", started.Outcome);
        Assert.Equal([2], manifest.CodeGraphConfigContexts);
        Assert.Equal(WorkerHubMethods.InitCodeGraph, Assert.Single(bridge.Sent).Command);
    }

    [Fact]
    public async Task Feature_init_lists_the_pending_repository_of_the_feature_and_leaves_the_main_checkout_alone()
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var (service, manifest, disk) = CreateFeatureServiceOnDisk(fixture);
        var built = await manifest.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = true };
        // The main checkout has no include list yet, and its definition differs from the one of the Feature.
        disk.Seed("ws", built);
        disk.Files.Remove("ws/codegraph.json");
        disk.Seed("feature-x", built with { Repositories = [.. built.Repositories, new("Impact", "https://github.com/acme/Impact.git", "https://github.com")] });
        disk.Files.Remove("feature-x/codegraph.json");
        var before = disk.Snapshot();
        string[]? listedAtStart = null;
        disk.Other = (command, _) =>
        {
            Assert.Equal(WorkerHubMethods.InitCodeGraph, command);
            listedAtStart = disk.IncludedNames("feature-x");
            return new WorkerCommandResponse(true, new { outcome = "Started" }, null);
        };

        var started = await service.InitializeAsync(workspace.WorkspaceId, FeatureFolderPathResolver.Feature);

        Assert.Equal("Started", started.Outcome);
        Assert.Equal(["Api", "Impact", "Web"], listedAtStart);
        Assert.Equal(["feature-x/codegraph.json"], disk.Written);
        Assert.All(before, file => Assert.Equal(file.Value, disk[file.Key]));
        Assert.DoesNotContain("ws/codegraph.json", disk.Files.Keys);
    }

    [Theory]
    [InlineData("{ this is not json", null)]
    [InlineData("", null)]
    [InlineData("{}", "access denied")]
    [InlineData("{}", "Worker not connected.")]
    public async Task Feature_init_starts_no_index_when_the_definition_of_the_feature_cannot_be_read(string content, string? readError)
    {
        await using var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var (service, manifest, disk) = CreateFeatureServiceOnDisk(fixture);
        var built = await manifest.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = true };
        disk.Seed("ws", built);
        disk.Seed("feature-x", built);
        disk.Files["feature-x/graymoon.json"] = content;
        disk.ReadError = key => key == "feature-x/graymoon.json" ? readError : null;
        var before = disk.Snapshot();

        var started = await service.InitializeAsync(workspace.WorkspaceId, FeatureFolderPathResolver.Feature);

        Assert.Equal(FeatureCodeGraphService.DefinitionUnreadable, started.Outcome);
        Assert.StartsWith("The CodeGraph index was not started: graymoon.json of this Feature could not be read (", started.Message, StringComparison.Ordinal);
        // The message corner leaves out a text about a Worker that is not connected; the Worker card has that one.
        Assert.False(GrayMoon.App.Services.Ui.MessageText.IsWorkerUnavailable(started.Message));
        if (readError == "access denied")
            Assert.Contains(readError, started.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Bridge.Sent, sent => sent.Command is WorkerHubMethods.InitCodeGraph or WorkerHubMethods.WriteRepositoryFile);
        Assert.Equal(before, disk.Files);
    }

    /// <summary>Every other failure of the file stays in the log: the index is optional and can do without a new list.</summary>
    [Fact]
    public async Task Feature_init_still_starts_the_index_when_only_the_config_cannot_be_written()
    {
        var manifest = new RecordingManifestService { CodeGraphEnabled = true, CodeGraphConfigResult = new("locked") };
        var bridge = new ScriptedWorkerBridge { Handler = (_, _) => new WorkerCommandResponse(true, new { outcome = "Started" }, null) };

        var started = await CreateFeatureService(manifest, bridge).InitializeAsync(7, new WorkspaceFeatureContextId(2));

        Assert.Equal("Started", started.Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_is_ready_with_a_warning_when_the_definition_of_the_feature_cannot_be_read(bool isDefinitionUnreadable)
    {
        await using var ctx = await NewCreateContextAsync(new RecordingManifestService
        {
            CodeGraphSwitchAbsent = true,
            CodeGraphConfigResult = isDefinitionUnreadable ? new("Not read.", "bad json") : new("locked"),
        });

        var result = await CreateFeatureAsync(ctx, createCodeGraphIndex: null, watchCodeGraphBuild: true);

        Assert.True(result.Success, result.Error);
        Assert.Equal(isDefinitionUnreadable ? "The CodeGraph index was not started: graymoon.json of this Feature could not be read (bad json)." : null, result.Warning);
        var calls = isDefinitionUnreadable ? 0 : 1;
        Assert.Equal(calls, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.InitCodeGraph));
        Assert.Equal(calls, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.WatchCodeGraphInit));
        await using var scope = ctx.CreateScope();
        var feature = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>().GetRequiredAsync(result.ContextId!.Value);
        Assert.Equal("Ready", feature.LifecycleState);
    }

    /// <summary>The Feature Status dialog shows the stored reason, and the dialog of a failed creation is closed by then.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_create_that_fails_after_the_index_step_keeps_the_warning_of_the_index(bool isDefinitionUnreadable)
    {
        await using var ctx = await NewCreateContextAsync(new RecordingManifestService
        {
            CodeGraphSwitchAbsent = true,
            CodeGraphConfigResult = isDefinitionUnreadable ? new("Not read.", "bad json") : new(),
        });
        var progress = new GrayMoon.App.Services.Orchestration.SynchronousProgress(message =>
        {
            if (message == "Feature 'feature/indexed' is ready.")
                throw new IOException("The page is gone");
        });

        var result = await CreateFeatureAsync(ctx, createCodeGraphIndex: null, watchCodeGraphBuild: false, progress);

        var error = isDefinitionUnreadable
            ? "The page is gone. The CodeGraph index was not started: graymoon.json of this Feature could not be read (bad json)."
            : "The page is gone";
        Assert.Equal((false, "NeedsRepair", error), (result.Success, result.Condition, result.Error));
        await using var scope = ctx.CreateScope();
        Assert.Equal(error, (await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().GetFeatureStatusAsync(result.ContextId!.Value))!.LastError);
    }

    [Fact]
    public async Task Feature_watch_follows_a_create_that_ignored_the_switch()
    {
        var bridge = new ScriptedWorkerBridge { Handler = (_, _) => new WorkerCommandResponse(true, new { outcome = "NotRunning", next = 0 }, null) };
        var service = CreateFeatureService(new RecordingManifestService { CodeGraphEnabled = false }, bridge);

        Assert.Equal("NotRunning", await service.WatchInitializeAsync(7, new WorkspaceFeatureContextId(2), honorDefinitionSwitch: false));
        Assert.Equal(WorkerHubMethods.WatchCodeGraphInit, Assert.Single(bridge.Sent).Command);
    }

    [Fact]
    public async Task Feature_uninit_removes_the_index_even_when_the_switch_is_off()
    {
        var bridge = new ScriptedWorkerBridge { Handler = (_, _) => new WorkerCommandResponse(true, new { outcome = "NotInitialized" }, null) };
        var service = CreateFeatureService(new RecordingManifestService { CodeGraphEnabled = false }, bridge);

        Assert.Equal("NotInitialized", await service.UninitializeAsync(7, new WorkspaceFeatureContextId(2)));
        Assert.Equal(WorkerHubMethods.UninitCodeGraph, Assert.Single(bridge.Sent).Command);
    }

    [Fact]
    public async Task Feature_init_writes_the_config_of_the_feature_then_indexes_the_feature_root()
    {
        var manifest = new RecordingManifestService { CodeGraphEnabled = true };
        var bridge = new ScriptedWorkerBridge { Handler = (_, _) => new WorkerCommandResponse(true, new { outcome = "Started" }, null) };
        var service = CreateFeatureService(manifest, bridge);

        var started = await service.InitializeAsync(7, new WorkspaceFeatureContextId(2));

        Assert.Equal("Started", started.Outcome);
        Assert.Equal([2], manifest.CodeGraphConfigContexts);
        var sent = Assert.Single(bridge.Sent);
        Assert.Equal(WorkerHubMethods.InitCodeGraph, sent.Command);
        var args = ManifestTestFixture.ToJson(sent.Args);
        Assert.False(args.TryGetProperty("sourceRoot", out _));
        Assert.Equal(@"C:\features\ws\feat", args.GetProperty("targetRoot").GetString());
    }

    [Fact]
    public async Task Feature_uninit_removes_the_feature_root_index()
    {
        var bridge = new ScriptedWorkerBridge { Handler = (_, _) => new WorkerCommandResponse(true, new { outcome = "Removed" }, null) };
        var service = CreateFeatureService(new RecordingManifestService { CodeGraphEnabled = true }, bridge);

        var outcome = await service.UninitializeAsync(7, new WorkspaceFeatureContextId(2));

        Assert.Equal("Removed", outcome);
        var sent = Assert.Single(bridge.Sent);
        Assert.Equal(WorkerHubMethods.UninitCodeGraph, sent.Command);
        Assert.Equal(@"C:\features\ws\feat", ManifestTestFixture.ToJson(sent.Args).GetProperty("root").GetString());
    }

    [Fact]
    public async Task Feature_uninit_reports_a_worker_failure()
    {
        var bridge = new ScriptedWorkerBridge { Handler = (_, _) => new WorkerCommandResponse(false, null, "Worker not connected.") };
        var service = CreateFeatureService(new RecordingManifestService { CodeGraphEnabled = true }, bridge);

        Assert.Equal(FeatureCodeGraphService.Failed, await service.UninitializeAsync(7, new WorkspaceFeatureContextId(2)));
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, null, false)]
    [InlineData(false, true, false)]
    public async Task Create_indexes_by_default_when_the_cli_is_installed_and_the_switch_is_not_false(bool installed, bool? codeGraphSwitch, bool expected)
    {
        // The New Feature dialog's rule, moved into the service so gm_feature_create uses the same one (issue 6).
        var manifest = new RecordingManifestService { CodeGraphEnabled = codeGraphSwitch == true, CodeGraphSwitchAbsent = codeGraphSwitch is null };
        var bridge = new ScriptedWorkerBridge
        {
            Handler = (command, _) => command == WorkerHubMethods.GetHostInfo
                ? new WorkerCommandResponse(true, new { codeGraphVersion = installed ? "0.9.1" : null }, null)
                : new WorkerCommandResponse(false, null, $"unexpected {command}"),
        };
        var service = CreateFeatureService(manifest, bridge);

        Assert.Equal(expected, await service.ShouldIndexByDefaultAsync(7));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, false)]
    public async Task Create_without_a_CodeGraph_choice_follows_the_default_rule(bool? codeGraphSwitch, bool indexed)
    {
        // Issue 6: a Create that passes no choice (gm_feature_create) used to start no index although the CLI was
        // installed and the definition had no "codegraph" key, where New Feature with its defaults started one.
        await using var ctx = await NewCreateContextAsync(new RecordingManifestService
        {
            CodeGraphEnabled = codeGraphSwitch == true,
            CodeGraphSwitchAbsent = codeGraphSwitch is null,
        });

        var result = await CreateFeatureAsync(ctx, createCodeGraphIndex: null, watchCodeGraphBuild: true);

        Assert.True(result.Success, result.Error);
        Assert.Equal(indexed ? 1 : 0, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.InitCodeGraph));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Create_follows_the_index_build_in_the_overlay_only_when_asked(bool watchCodeGraphBuild, int watchCalls)
    {
        // The watch only streams the build into the overlay terminal. An MCP Create does not follow it, so its
        // operation ends when the Feature is ready; the index is started either way.
        await using var ctx = await NewCreateContextAsync(new RecordingManifestService { CodeGraphSwitchAbsent = true });

        var result = await CreateFeatureAsync(ctx, createCodeGraphIndex: null, watchCodeGraphBuild);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.InitCodeGraph));
        Assert.Equal(watchCalls, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.WatchCodeGraphInit));
    }

    /// <summary>A Workspace of one repository whose host has the CodeGraph CLI installed and the given definition.</summary>
    private static async Task<SyncStateTestContext> NewCreateContextAsync(RecordingManifestService manifest)
    {
        var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            services.AddSingleton(new HostInfoCache(NullLogger<HostInfoCache>.Instance, TestCursorCli.NoChoice));
            services.AddScoped<FeatureCodeGraphService>();
            services.AddScoped<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>(_ => manifest);
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new
        {
            commits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["graymoon-api"] = "abc123def456abc123def456abc123def456abc1" },
            branches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["graymoon-api"] = "develop" },
        });
        await ctx.StoreHeadSnapshotAsCurrentStateAsync();
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, new { success = true, worktreePath = @"C:wt" });
        ctx.WorkerBridge.Respond(WorkerHubMethods.HoldWorktreeHookSyncs, new { success = true });
        ctx.WorkerBridge.Respond(WorkerHubMethods.GetHostInfo, new { codeGraphVersion = "0.9.1" });
        ctx.WorkerBridge.Respond(WorkerHubMethods.InitCodeGraph, new { outcome = FeatureCodeGraphService.Started });
        ctx.WorkerBridge.Respond(WorkerHubMethods.WatchCodeGraphInit, new { outcome = "Completed", next = 0 });
        return ctx;
    }

    private static async Task<CreateFeatureResult> CreateFeatureAsync(
        SyncStateTestContext ctx, bool? createCodeGraphIndex, bool watchCodeGraphBuild, IProgress<GrayMoon.Application.OperationProgress>? progress = null)
    {
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
            .CreateFeatureAsync(
                ctx.WorkspaceId, "feature/indexed", WorkspaceFeatureBaseKindApplication.CurrentWorkspace, progress,
                createCodeGraphIndex: createCodeGraphIndex, watchCodeGraphBuild: watchCodeGraphBuild)
            .WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>The real manifest service over files in memory: folder ws is the main checkout, feature-x the Feature.</summary>
    private static (FeatureCodeGraphService Service, WorkspaceManifestService Manifest, SharedFilesDisk Disk) CreateFeatureServiceOnDisk(ManifestTestFixture fixture)
    {
        var paths = new FeatureFolderPathResolver();
        var manifest = new WorkspaceManifestService(
            fixture.Factory, new WorkspaceManifestFile(), fixture.Bridge, paths, new FakeFeatureContextResolver(), NullLogger<WorkspaceManifestService>.Instance);
        var service = new FeatureCodeGraphService(
            manifest, fixture.Bridge, paths, new FakeFeatureContextResolver(), NullLogger<FeatureCodeGraphService>.Instance,
            new HostInfoCache(NullLogger<HostInfoCache>.Instance, TestCursorCli.NoChoice));
        return (service, manifest, new SharedFilesDisk(fixture.Bridge));
    }

    private static FeatureCodeGraphService CreateFeatureService(RecordingManifestService manifest, ScriptedWorkerBridge bridge) => new(
        manifest,
        bridge,
        new RootPathResolver(),
        new FakeFeatureContextResolver(),
        NullLogger<FeatureCodeGraphService>.Instance,
        new HostInfoCache(NullLogger<HostInfoCache>.Instance, TestCursorCli.NoChoice));

    /// <summary>Context 1 is the special Workspace; any other context is the Feature <c>feat</c>.</summary>
    private sealed class RootPathResolver : IWorkspaceContextPathResolver
    {
        public Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            Task.FromResult(contextId.Value == 1 ? @"C:\work\ws" : @"C:\features\ws\feat");

        public Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
