using System.Reflection;
using System.Text.Json.Nodes;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.App.Tests.RepositoriesPageContext;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Manifest;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>
/// "Exclude build output": the setting lives in graymoon.json and graymoon.local.json, and codegraph.json, which belongs
/// to CodeGraph, only gets the two patterns in <c>exclude</c>.
/// </summary>
public sealed class CodeGraphBuildOutputTests
{
    private const string Main = ManifestTestFixture.WorkspaceFolder;
    private const string Feature = FeatureFolderPathResolver.FeatureFolder;
    private const string MainConfig = Main + "/" + SharedFilesDisk.CodeGraph;
    private const string FeatureConfig = Feature + "/" + SharedFilesDisk.CodeGraph;
    private static readonly string[] Patterns = ["**/bin/", "**/obj/"];

    // --- codegraph.json ---

    [Fact]
    public void The_file_gets_the_patterns_and_nothing_of_GrayMoon()
    {
        var root = JsonNode.Parse(CodeGraphConfigFile.Apply(null, ["Api"], true).Content!)!.AsObject();

        Assert.Equal(["include", "exclude"], root.Select(p => p.Key));
        Assert.Equal(Patterns, Excluded(root.ToJsonString()));
    }

    [Theory]
    [InlineData(true, new[] { "docs/", "**/bin/", "**/obj/" })]
    [InlineData(false, new[] { "docs/" })]
    [InlineData(null, new[] { "docs/", "**/bin/", "**/bin/" })]
    public void Only_the_two_patterns_change_and_each_is_there_once(bool? setting, string[] expected)
    {
        const string existing = """{ "extensions": { ".x": "csharp" }, "exclude": ["docs/", "**/bin/", "**/bin/"], "mine": [1] }""";

        foreach (var content in new[]
        {
            CodeGraphConfigFile.Apply(existing, ["Api"], setting).Content!,
            CodeGraphConfigFile.ApplyBuildOutput(existing, setting).Content!,
        })
        {
            Assert.Equal(expected, Excluded(content));
            var root = JsonNode.Parse(content)!;
            Assert.Equal("csharp", root["extensions"]![".x"]!.GetValue<string>());
            Assert.Equal(1, root["mine"]![0]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData("{ \"exclude\": [\"**/bin/\", \"**/obj/\"] }", false)]
    [InlineData("{ \"exclude\": [] }", true)]
    public void A_list_that_the_removal_leaves_empty_goes_and_one_that_was_empty_stays(string existing, bool kept)
    {
        Assert.Equal(kept, JsonNode.Parse(CodeGraphConfigFile.Apply(existing, ["Api"], false).Content!)!.AsObject().ContainsKey("exclude"));
    }

    [Theory]
    [InlineData("{\r\n    \"exclude\": [ \"**/bin/\", \"**/obj/\" ], \"note\": \"\u017C\" }", true)]
    [InlineData("{ \"include\":[\"Api/\"] }", false)]
    [InlineData("", false)]
    public void Patterns_that_are_right_already_leave_every_byte(string existing, bool setting)
    {
        Assert.Equal(existing, CodeGraphConfigFile.ApplyBuildOutput(existing, setting).Content);
    }

    [Fact]
    public void An_exclude_that_is_not_a_list_is_refused_only_when_there_is_a_setting()
    {
        const string existing = """{ "exclude": "docs/" }""";

        Assert.All([true, false], setting =>
        {
            var edit = CodeGraphConfigFile.Apply(existing, ["Api"], setting);
            Assert.Null(edit.Content);
            Assert.Contains("\"exclude\"", edit.Problem);
        });
        Assert.NotNull(CodeGraphConfigFile.Apply(existing, ["Api"], null).Content);
    }

    // --- graymoon.json ---

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", true)]
    [InlineData("\"false\"", false)]
    [InlineData("null", null)]
    public void The_definition_reads_the_setting_and_keeps_it(string value, bool? expected)
    {
        var file = new WorkspaceManifestFile();
        var json = "{\"version\":1,\"workspace\":{\"name\":\"ws\"},\"codegraphExcludeBuildOutput\":" + value + "}";

        Assert.True(file.TryParse(json, out var manifest, out var error), error);
        Assert.Equal(expected, manifest!.CodeGraphExcludeBuildOutput);
        Assert.Equal(expected is not null, file.Serialize(manifest).Contains("codegraphExcludeBuildOutput", StringComparison.Ordinal));
    }

    [Fact]
    public void Another_value_in_the_definition_is_an_error_that_names_the_setting()
    {
        var json = "{\"version\":1,\"workspace\":{\"name\":\"ws\"},\"codegraphExcludeBuildOutput\":\"yes\"}";

        Assert.False(new WorkspaceManifestFile().TryParse(json, out _, out var error));
        Assert.Contains("codegraphExcludeBuildOutput", error);
    }

    // --- Writing the shared files ---

    [Fact]
    public async Task A_rewrite_keeps_the_setting_follows_it_and_searches_no_project()
    {
        await using var s = await CreateAsync(shared: true);
        s.Disk.Files.Remove(MainConfig);

        Assert.Null(await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId));

        Assert.True(s.Disk.Parse().CodeGraphExcludeBuildOutput);
        Assert.Equal(Patterns, Excluded(s.Disk[MainConfig]));
        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == "SearchFiles");
        Assert.False((await s.Service.DetectDriftAsync(s.WorkspaceId)).HasDrift);
    }

    [Fact]
    public async Task This_computers_value_wins_over_the_teams()
    {
        await using var s = await CreateAsync(shared: true, local: false);

        Assert.Null(await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId));

        Assert.Empty(Excluded(s.Disk[MainConfig]));
        Assert.True(s.Disk.Parse().CodeGraphExcludeBuildOutput);
    }

    [Fact]
    public async Task With_a_local_file_that_cannot_be_read_exclude_stays_as_it_is()
    {
        await using var s = await CreateAsync(shared: true);
        s.Local.Content = "{ broken";
        s.Disk.Files[MainConfig] = """{ "exclude": ["docs/"] }""";

        Assert.Null(await s.Service.SyncDefinitionToDiskAsync(s.WorkspaceId));

        Assert.Equal(["docs/"], Excluded(s.Disk[MainConfig]));
        Assert.Equal(["Api", "Web"], s.Disk.IncludedNames());
    }

    [Fact]
    public async Task The_config_of_a_Feature_follows_the_definition_of_that_Feature()
    {
        await using var s = await CreateAsync(shared: false);
        s.Disk.Seed(Feature, s.Built with { CodeGraphExcludeBuildOutput = true });
        s.Disk.Files.Remove(FeatureConfig);
        var main = s.Disk[MainConfig];

        Assert.True((await s.Service.WriteCodeGraphConfigAsync(s.WorkspaceId, FeatureFolderPathResolver.Feature)).Success);

        Assert.Equal(Patterns, Excluded(s.Disk[FeatureConfig]));
        Assert.Equal(main, s.Disk[MainConfig]);
    }

    // --- Saving for the team ---

    [Fact]
    public async Task A_team_save_writes_the_shown_value_and_removes_this_computers()
    {
        await using var s = await CreateAsync(shared: true, local: false);

        Assert.Null(await s.SaveAsync(forTeam: true, exclude: false));

        Assert.False(s.Disk.Parse().CodeGraphExcludeBuildOutput);
        Assert.Null(s.Local.Manifest!.CodeGraphExcludeBuildOutput);
        Assert.Empty(Excluded(s.Disk[MainConfig]));

        Assert.Null(await s.SaveAsync(forTeam: true, exclude: true));

        Assert.True(s.Disk.Parse().CodeGraphExcludeBuildOutput);
        Assert.Equal(Patterns, Excluded(s.Disk[MainConfig]));
    }

    [Fact]
    public async Task A_new_team_value_reaches_the_config_although_this_computer_had_another()
    {
        await using var s = await CreateAsync(shared: null, local: false);

        Assert.Null(await s.SaveAsync(forTeam: true, exclude: true));

        Assert.Equal(Patterns, Excluded(s.Disk[MainConfig]));
        Assert.Null(s.Local.Manifest!.CodeGraphExcludeBuildOutput);
    }

    [Fact]
    public async Task A_team_save_without_a_click_makes_this_computers_value_the_teams()
    {
        await using var s = await CreateAsync(shared: true, local: false);

        Assert.Null(await s.SaveAsync(forTeam: true, exclude: null));

        Assert.False(s.Disk.Parse().CodeGraphExcludeBuildOutput);
        Assert.Null(s.Local.Manifest!.CodeGraphExcludeBuildOutput);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_the_switch_off_the_setting_and_exclude_stay(bool forTeam)
    {
        await using var s = await CreateAsync(shared: true, local: false);
        s.Disk.Files[MainConfig] = """{ "exclude": ["docs/", "**/bin/"] }""";

        Assert.Null(await s.SaveAsync(forTeam, exclude: true, selected: false));

        Assert.True(s.Disk.Parse().CodeGraphExcludeBuildOutput);
        Assert.False(s.Local.Manifest!.CodeGraphExcludeBuildOutput);
        Assert.Equal(["docs/", "**/bin/"], Excluded(s.Disk[MainConfig]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_nothing_stored_and_no_click_nothing_is_stored(bool forTeam)
    {
        await using var s = await CreateAsync(shared: null);
        s.Disk.Files[MainConfig] = """{ "exclude": ["docs/", "**/bin/"] }""";

        Assert.Null(await s.SaveAsync(forTeam, exclude: null));

        Assert.Null((await s.Service.GetCodeGraphBuildOutputSettingAsync(s.WorkspaceId)).Effective.Value);
        Assert.Equal(["docs/", "**/bin/"], Excluded(s.Disk[MainConfig]));
    }

    /// <summary>The dialog did not see the value: the file could not be read then, or its repository was attached by this save.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stored_value_the_dialog_did_not_show_stops_the_save(bool forTeam)
    {
        await using var s = await CreateAsync(shared: false);
        var definition = s.Disk[$"{Main}/{SharedFilesDisk.Definition}"];
        var config = s.Disk[MainConfig];
        var local = s.Local.Content;
        var choice = new CodeGraphBuildOutputChoice();
        choice.OnSwitchChanged(true);

        Assert.Equal(CodeGraphBuildOutputChoice.AnotherValueStored, await s.SaveAsync(forTeam, choice));

        Assert.Equal(definition, s.Disk[$"{Main}/{SharedFilesDisk.Definition}"]);
        Assert.Equal(local, s.Local.Content);
        Assert.Equal(config, s.Disk[MainConfig]);

        // A click is a choice of the person, also over a value the dialog did not show.
        choice.Choose(true);
        Assert.Null(await s.SaveAsync(forTeam, choice));
        Assert.Equal(Patterns, Excluded(s.Disk[MainConfig]));
    }

    [Fact]
    public async Task This_computers_value_that_the_dialog_did_not_show_does_not_become_the_teams()
    {
        await using var s = await CreateAsync(shared: true, local: false);
        // The dialog opened while graymoon.local.json could not be read, and showed the team's value.
        var choice = new CodeGraphBuildOutputChoice(Stored(true) with { LocalProblem = "graymoon.local.json is locked." });

        Assert.Equal(CodeGraphBuildOutputChoice.AnotherValueStored, await s.SaveAsync(forTeam: true, choice));

        Assert.True(s.Disk.Parse().CodeGraphExcludeBuildOutput);
        Assert.False(s.Local.Manifest!.CodeGraphExcludeBuildOutput);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(null, true, true)]
    public void An_untouched_tickbox_is_compared_with_what_is_stored_at_the_save(bool? storedNow, bool shown, bool another)
    {
        var now = storedNow is { } value ? Stored(value) : Nothing;

        Assert.Equal(another, new CodeGraphBuildOutputChoice(Stored(shown)).ShowsAnotherValue(now));

        var clicked = new CodeGraphBuildOutputChoice(Stored(shown));
        clicked.Choose(shown);
        Assert.False(clicked.ShowsAnotherValue(now));
    }

    // --- Saving for this computer ---

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, null)]
    [InlineData(false, false, null)]
    public async Task A_local_save_stores_only_what_differs_from_the_team(bool? shared, bool selected, bool? stored)
    {
        await using var s = await CreateAsync(shared, local: !selected);
        var definition = s.Disk[$"{Main}/{SharedFilesDisk.Definition}"];
        var ignored = s.Disk[$"{Main}/{SharedFilesDisk.GitIgnore}"];

        Assert.Null(await s.SaveAsync(forTeam: false, exclude: selected));

        Assert.Equal(stored, s.Local.Manifest!.CodeGraphExcludeBuildOutput);
        Assert.Equal(definition, s.Disk[$"{Main}/{SharedFilesDisk.Definition}"]);
        Assert.Equal(ignored, s.Disk[$"{Main}/{SharedFilesDisk.GitIgnore}"]);
        Assert.Equal(selected ? Patterns : [], Excluded(s.Disk[MainConfig]));
    }

    [Fact]
    public async Task A_local_save_does_not_touch_include_and_never_creates_the_config()
    {
        await using var s = await CreateAsync(shared: null);
        s.Disk.Files[MainConfig] = """{ "include": ["Other/"] }""";

        Assert.Null(await s.SaveAsync(forTeam: false, exclude: true));
        Assert.Equal(["Other"], s.Disk.IncludedNames());
        Assert.Equal(Patterns, Excluded(s.Disk[MainConfig]));

        s.Disk.Files.Remove(MainConfig);
        Assert.Equal(WorkspaceCodeGraphActivation.SetupRequiredMessage, await s.SaveAsync(forTeam: false, exclude: false));
        Assert.False(s.Disk.Files.ContainsKey(MainConfig));
    }

    [Fact]
    public async Task A_local_save_from_a_Feature_changes_the_config_of_that_Feature_only()
    {
        await using var s = await CreateAsync(shared: null);
        s.Disk.Seed(Feature, s.Built);
        var main = s.Disk[MainConfig];

        Assert.Null(await s.SaveAsync(forTeam: false, exclude: true, context: FeatureFolderPathResolver.Feature));

        Assert.Equal(Patterns, Excluded(s.Disk[FeatureConfig]));
        Assert.Equal(main, s.Disk[MainConfig]);
        Assert.True(s.Local.Manifest!.CodeGraphExcludeBuildOutput);
    }

    [Fact]
    public async Task A_local_save_without_a_click_leaves_this_computers_value()
    {
        await using var s = await CreateAsync(shared: false, local: true);
        s.Disk.Seed(Feature, s.Built with { CodeGraphExcludeBuildOutput = true });

        Assert.Null(await s.SaveAsync(forTeam: false, exclude: null, context: FeatureFolderPathResolver.Feature));

        Assert.True(s.Local.Manifest!.CodeGraphExcludeBuildOutput);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_write_of_the_config_is_reported_and_the_next_save_repairs_it(bool forTeam)
    {
        await using var s = await CreateAsync(shared: null);
        s.Disk.WriteError = key => key == MainConfig ? "The disk is full." : null;

        Assert.Contains("The disk is full.", await s.SaveAsync(forTeam, exclude: true));
        Assert.True((await s.Service.GetCodeGraphBuildOutputSettingAsync(s.WorkspaceId)).Effective.Value);

        // The dialog shows what is stored now, and nobody touches the tickbox again.
        s.Disk.WriteError = null;
        Assert.Null(await s.SaveAsync(forTeam, exclude: null));
        Assert.Equal(Patterns, Excluded(s.Disk[MainConfig]));
    }

    [Fact]
    public async Task With_a_local_file_that_cannot_be_read_a_local_save_fails_with_the_cause()
    {
        await using var s = await CreateAsync(shared: true);
        s.Local.Content = "{ broken";
        var config = s.Disk[MainConfig];

        Assert.Contains("graymoon.local.json", await s.SaveAsync(forTeam: false, exclude: false));

        Assert.Equal("{ broken", s.Local.Content);
        Assert.Equal(config, s.Disk[MainConfig]);
        Assert.Equal(
            "This computer's settings cannot be read",
            WorkspaceSettingsHost.CodeGraphSourceText(await s.Service.GetCodeGraphBuildOutputSettingAsync(s.WorkspaceId)));
    }

    // --- The tickbox ---

    private static readonly WorkspaceSwitchSetting Nothing = new(null, null, new(null, WorkspaceSettingSource.Shared));

    private static WorkspaceSwitchSetting Stored(bool value) => new(value, null, new(value, WorkspaceSettingSource.Shared));

    [Fact]
    public void Turning_on_Use_CodeGraph_ticks_it_once_when_nothing_is_stored()
    {
        var choice = new CodeGraphBuildOutputChoice(Nothing);
        Assert.False(choice.Selected);
        Assert.Null(choice.ValueToStore(Nothing, forTeam: true));
        Assert.Null(choice.NoteFor(forTeam: false));

        choice.OnSwitchChanged(true);
        Assert.True(choice.Selected);
        Assert.True(choice.ValueToStore(Nothing, forTeam: false));
        Assert.Equal(CodeGraphBuildOutputChoice.TrackedFileNote, choice.NoteFor(forTeam: false));
        Assert.Null(choice.NoteFor(forTeam: true));

        choice.Choose(false);
        choice.OnSwitchChanged(false);
        choice.OnSwitchChanged(true);
        Assert.False(choice.Selected);
        Assert.False(choice.ValueToStore(Nothing, forTeam: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_stored_value_is_shown_and_only_a_click_changes_it(bool value)
    {
        var choice = new CodeGraphBuildOutputChoice(Stored(value));

        choice.OnSwitchChanged(true);

        Assert.Equal(value, choice.Selected);
        Assert.Null(choice.ValueToStore(Stored(value), forTeam: false));
        Assert.Equal(CodeGraphBuildOutputChoice.TrackedFileNote, choice.NoteFor(forTeam: false));

        choice.Choose(!value);
        Assert.Equal(!value, choice.ValueToStore(Stored(value), forTeam: false));
        Assert.Equal(!value, choice.ValueToStore(Stored(value), forTeam: true));
    }

    [Fact]
    public void A_setting_that_cannot_be_read_is_not_ticked_for_the_person()
    {
        var choice = new CodeGraphBuildOutputChoice(Nothing with { SharedProblem = "Worker not connected." });

        choice.OnSwitchChanged(true);

        Assert.False(choice.Selected);
        Assert.Null(choice.ValueToStore(Stored(false), forTeam: false));
        Assert.False(choice.ValueToStore(Stored(false), forTeam: true));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_tickbox_is_below_Use_CodeGraph_and_follows_it(bool useCodeGraph, bool disabled)
    {
        bool? changed = null;
        await using var provider = new ServiceCollection().AddSingleton<IJSRuntime>(new SilentScript()).BuildServiceProvider();
        var renderer = new ComponentTestRenderer(provider);
        try
        {
            await renderer.RenderAsync<WorkspaceModal>(new()
            {
                ["IsVisible"] = true,
                ["ShowCodeGraph"] = true,
                ["UseCodeGraph"] = useCodeGraph,
                ["ExcludeBuildOutput"] = true,
                ["ExcludeBuildOutputSource"] = "The team's setting",
                ["ExcludeBuildOutputNote"] = "A note.",
                ["ExcludeBuildOutputChanged"] = EventCallback.Factory.Create<bool>(this, value => changed = value),
            });

            var html = await renderer.HtmlAsync();
            var start = html.IndexOf("id=\"workspaceCodeGraphExcludeBuildOutput\"", StringComparison.Ordinal);
            Assert.True(start > html.IndexOf("id=\"workspaceUseCodeGraph\"", StringComparison.Ordinal));
            var input = html[html.LastIndexOf('<', start)..(html.IndexOf('>', start) + 1)];
            Assert.Contains("checked", input);
            Assert.Equal(disabled, input.Contains("disabled", StringComparison.Ordinal));
            Assert.Contains("Exclude build output (bin, obj)", html);
            Assert.Contains("The team's setting", html);
            Assert.Equal(useCodeGraph, html.Contains("A note.", StringComparison.Ordinal));

            await renderer.CheckAsync("workspaceCodeGraphExcludeBuildOutput", false);
            Assert.False(changed);
        }
        finally
        {
            await renderer.DisposeAsync();
        }
    }

    // --- The dialogs ---

    [Fact]
    public async Task The_dialog_stores_what_the_person_ticked()
    {
        await using var s = await CreateAsync(shared: null);
        await using var dialog = await Dialog.OpenAsync(s);

        await dialog.Renderer.CheckAsync("workspaceCodeGraphExcludeBuildOutput", true);
        await dialog.Renderer.CheckAsync("workspaceCodeGraphForTeam", true);
        await dialog.Renderer.ClickAsync("Save");

        Assert.False(dialog.IsOpen, dialog.Error);
        Assert.True(s.Disk.Parse().CodeGraphExcludeBuildOutput);
        Assert.Equal(Patterns, Excluded(s.Disk[MainConfig]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saving_the_dialog_with_Use_CodeGraph_off_leaves_exclude(bool forTeam)
    {
        await using var s = await CreateAsync(shared: true);
        s.Disk.Files[MainConfig] = """{ "exclude": ["docs/"] }""";
        await using var dialog = await Dialog.OpenAsync(s);

        await dialog.Renderer.CheckAsync("workspaceUseCodeGraph", false);
        await dialog.Renderer.CheckAsync("workspaceCodeGraphForTeam", forTeam);
        await dialog.Renderer.ClickAsync("Save");

        Assert.False(dialog.IsOpen, dialog.Error);
        Assert.Equal(["docs/"], Excluded(s.Disk[MainConfig]));
        Assert.True(s.Disk.Parse().CodeGraphExcludeBuildOutput);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("throw")]
    [InlineData("sync")]
    public async Task After_a_failed_save_the_dialog_shows_what_is_stored(string failure)
    {
        await using var s = await CreateAsync(shared: false);
        await using var dialog = await Dialog.OpenAsync(s);
        await dialog.Renderer.CheckAsync("workspaceCodeGraphExcludeBuildOutput", true);
        await dialog.Renderer.CheckAsync("workspaceUseCodeGraph", false);
        dialog.Fail(failure);

        await dialog.Renderer.ClickAsync("Save");

        Assert.True(dialog.IsOpen);
        Assert.Contains("It failed.", dialog.Error);
        var html = await dialog.Renderer.HtmlAsync();
        Assert.Contains("checked", Input(html, "workspaceUseCodeGraph"));
        Assert.DoesNotContain("checked", Input(html, "workspaceCodeGraphExcludeBuildOutput"));
    }

    /// <summary>The Add dialog stays open after a step that follows the creation failed; Save then saves that Workspace.</summary>
    [Fact]
    public async Task The_Add_dialog_follows_the_same_rules_when_it_saves_again()
    {
        await using var s = await CreateAsync(shared: true);
        s.Disk.Files[MainConfig] = """{ "exclude": ["docs/"] }""";
        await using var dialog = await Dialog.OpenAsync(s, inWorkspacesPage: true);
        dialog.Fail("save");

        await dialog.SaveOnPageAsync(useCodeGraph: false);

        Assert.Contains("It failed.", dialog.PageField<string>("editorErrorMessage"));
        Assert.True(dialog.PageField<bool>("editorUseCodeGraph"));
        Assert.True(dialog.PageField<CodeGraphBuildOutputChoice>("editorBuildOutput").Selected);

        dialog.Fail(null);
        await dialog.SaveOnPageAsync(useCodeGraph: false);

        Assert.False(dialog.PageField<bool>("showEditorModal"));
        Assert.Equal(["docs/"], Excluded(s.Disk[MainConfig]));
    }

    private static string Input(string html, string id)
    {
        var at = html.IndexOf($"id=\"{id}\"", StringComparison.Ordinal);
        Assert.True(at >= 0, html);
        return html[html.LastIndexOf('<', at)..(html.IndexOf('>', at) + 1)];
    }

    private static string[] Excluded(string content) =>
        JsonNode.Parse(content)!["exclude"]?.AsArray().Select(e => e!.GetValue<string>()).ToArray() ?? [];

    private static async Task<Setup> CreateAsync(bool? shared, bool? local = null)
    {
        var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var disk = new SharedFilesDisk(fixture.Bridge)
        {
            Other = (_, _) => new WorkerCommandResponse(true, new { success = true, outcome = "AlreadyInitialized" }, null),
        };
        var localDisk = new LocalSettingsDisk
        {
            Content = local is null ? null : WorkspaceLocalManifestFile.Serialize(WorkspaceLocalManifest.Empty with { CodeGraphExcludeBuildOutput = local }),
        };
        fixture.Bridge.Handler = localDisk.Wrap(fixture.Bridge.Handler!);
        var service = new WorkspaceManifestService(
            fixture.Factory,
            new WorkspaceManifestFile(),
            fixture.Bridge,
            new FeatureFolderPathResolver(),
            new FakeFeatureContextResolver(),
            NullLogger<WorkspaceManifestService>.Instance,
            LocalSettingsDisk.CreateService(fixture));
        var built = await service.BuildFromDatabaseAsync(workspace.WorkspaceId) with { CodeGraph = true, CodeGraphExcludeBuildOutput = shared };
        disk.Seed(Main, built);

        var codeGraph = new FeatureCodeGraphService(
            service,
            fixture.Bridge,
            new FeatureFolderPathResolver(),
            new FakeFeatureContextResolver(),
            NullLogger<FeatureCodeGraphService>.Instance,
            new HostInfoCache(NullLogger<HostInfoCache>.Instance, TestCursorCli.NoChoice));
        var activation = new WorkspaceCodeGraphActivation(
            service, codeGraph, new WorkspaceCodeGraphActivationTests.RecordingLock(), NullLogger<WorkspaceCodeGraphActivation>.Instance);
        return new Setup(fixture, workspace.WorkspaceId, service, activation, disk, localDisk, built);
    }

    private sealed record Setup(
        ManifestTestFixture Fixture,
        int WorkspaceId,
        WorkspaceManifestService Service,
        WorkspaceCodeGraphActivation Activation,
        SharedFilesDisk Disk,
        LocalSettingsDisk Local,
        WorkspaceManifest Built) : IAsyncDisposable
    {
        /// <summary>A save of a dialog that was opened now. <paramref name="exclude"/> is the person's click; null is none.</summary>
        public async Task<string?> SaveAsync(bool forTeam, bool? exclude, bool selected = true, WorkspaceFeatureContextId? context = null)
        {
            var manifest = context is { } target ? ((IWorkspaceManifestService)Service).ForContext(target) : Service;
            var choice = new CodeGraphBuildOutputChoice(await manifest.GetCodeGraphBuildOutputSettingAsync(WorkspaceId));
            if (exclude is { } value)
                choice.Choose(value);
            return await SaveAsync(forTeam, choice, selected, context);
        }

        public Task<string?> SaveAsync(
            bool forTeam, CodeGraphBuildOutputChoice choice, bool selected = true, WorkspaceFeatureContextId? context = null) =>
            Activation.SaveAsync(WorkspaceId, storedSwitch: true, selected, "/workspaces", context, forTeam: forTeam, buildOutput: choice);

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }

    /// <summary>
    /// The real Edit dialog, or the Workspaces page with its Add dialog, over the files of a <see cref="Setup"/>. Only the
    /// step that saves the Workspace itself is scripted.
    /// </summary>
    private sealed class Dialog : IAsyncDisposable, IComponentActivator
    {
        private readonly Setup _setup;
        private readonly ServiceProvider _provider;
        private readonly Recorder<IWorkspaceRepositoryOperations> _operations = Recorder<IWorkspaceRepositoryOperations>.Create();
        private readonly List<IComponent> _created = [];

        public ComponentTestRenderer Renderer { get; }

        private Dialog(Setup setup)
        {
            _setup = setup;
            Fail(null);
            var features = Recorder<IWorkspaceFeatureOperations>.Create();
            features.Answers["ListFeaturesAsync"] = _ => Task.FromResult<IReadOnlyList<WorkspaceFeatureContextInfo>>([]);
            var reads = Recorder<IWorkspaceRepositoryLinkListQueryService>.Create();
            reads.Answers["GetAllSnapshotsAsync"] = _ => Task.FromResult<IReadOnlyList<WorkspaceRepositoryLinkListItemDto>>([]);
            var selected = Recorder<IWorkspaceSelectedFeatureContextService>.Create();
            var fixture = setup.Fixture;
            fixture.Bridge.Handler = WithHostInfo(fixture.Bridge.Handler);
            var workspaceService = new WorkspaceService(
                fixture.Bridge, NullLogger<WorkspaceService>.Instance,
                new AppSettingRepository(new AppDbContext(fixture.Options)), Options.Create(new WorkspaceOptions()));

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IComponentActivator>(this);
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IJSRuntime>(new SilentScript());
            services.AddSingleton<NavigationManager>(new RepositoriesPageFixture.Navigation());
            services.AddSingleton<IToastService, ToastService>();
            services.AddSingleton<IWorkerBridge>(fixture.Bridge);
            services.AddSingleton(new WorkerConnectionTracker(appSemVer: null));
            services.AddSingleton<WorkerNoticeService>();
            services.AddSingleton<WorkspaceContextNavigationService>();
            services.AddSingleton<IWorkspaceFeatureContextResolver>(new FakeFeatureContextResolver());
            services.AddSingleton(reads.Service);
            services.AddSingleton<WorkspacePendingActionsService>();
            services.AddTransient(_ => new AppDbContext(fixture.Options));
            services.AddSingleton<ConnectorRepository>();
            services.AddSingleton<WorkspaceProjectRepository>();
            services.AddSingleton<WorkspaceFileVersionConfigRepository>();
            services.AddSingleton<WorkspaceRepositoryCustomDependencyRepository>();
            services.AddSingleton(Recorder<GrayMoon.Application.Repositories.Policy.IWorkspaceRepositoryOperationPolicy>.Create().Service);
            services.AddSingleton(selected.Service);
            services.AddSingleton(fixture.Factory);
            services.AddSingleton<IWorkspaceManifestService>(setup.Service);
            services.AddSingleton(setup.Activation);
            services.AddSingleton(new HostInfoCache(NullLogger<HostInfoCache>.Instance, TestCursorCli.NoChoice));
            services.AddSingleton(_operations.Service);
            services.AddSingleton(features.Service);
            services.AddSingleton(workspaceService);
            services.AddSingleton(new WorkspaceRepository(
                new AppDbContext(fixture.Options), fixture.Factory, workspaceService,
                new WorkspaceGitChangesNotifier(NullLogger<WorkspaceGitChangesNotifier>.Instance), NullLogger<WorkspaceRepository>.Instance));
            foreach (var component in typeof(WorkspaceSettingsHost).Assembly.GetTypes().Where(t => t.IsAssignableTo(typeof(IComponent))))
                RepositoriesPageFixture.AddWhatIsMissing(services, component);
            _provider = services.BuildServiceProvider();
            Renderer = new ComponentTestRenderer(_provider);
        }

        public static async Task<Dialog> OpenAsync(Setup setup, bool inWorkspacesPage = false)
        {
            var dialog = new Dialog(setup);
            if (inWorkspacesPage)
            {
                await dialog.Renderer.RenderAsync<Workspaces>();
                return dialog;
            }

            await dialog.Renderer.RenderAsync<WorkspaceSettingsHost>();
            await dialog.Renderer.Dispatcher.InvokeAsync(() => dialog.Host.OpenAsync(setup.WorkspaceId));
            await dialog.Renderer.HtmlWhenAsync(html =>
                html.Contains("workspaceUseCodeGraph", StringComparison.Ordinal) && !Input(html, "workspaceUseCodeGraph").Contains("disabled", StringComparison.Ordinal));
            return dialog;
        }

        public IComponent CreateInstance(Type componentType)
        {
            // The overlay of a running job needs services of its own and shows nothing here.
            var component = componentType == typeof(LoadingOverlay) ? new LeftOut() : (IComponent)System.Activator.CreateInstance(componentType)!;
            _created.Add(component);
            return component;
        }

        private WorkspaceSettingsHost Host => _created.OfType<WorkspaceSettingsHost>().Single();

        private WorkspaceModal Modal => _created.OfType<WorkspaceModal>().Single();

        public bool IsOpen => Modal.IsVisible;

        public string? Error => Modal.ErrorMessage;

        /// <summary>What goes wrong in the next save: nothing, or the step with this name.</summary>
        public void Fail(string? step)
        {
            _operations.Answers["SaveWorkspaceAsync"] = _ => step switch
            {
                "save" => Task.FromResult(GrayMoon.Application.OperationResult.Fail("It failed.")),
                "throw" => throw new InvalidOperationException("It failed."),
                _ => Task.FromResult(GrayMoon.Application.OperationResult.Ok()),
            };
            _setup.Disk.WriteError = step == "sync" ? _ => "It failed." : null;
            if (step == "sync")
                _setup.Disk.Files[$"{Main}/{SharedFilesDisk.GitIgnore}"] = "";
        }

        /// <summary>Saves the Workspace that the Add dialog created before.</summary>
        public Task SaveOnPageAsync(bool useCodeGraph) => Renderer.Dispatcher.InvokeAsync(async () =>
        {
            var stored = await _setup.Service.GetCodeGraphBuildOutputSettingAsync(_setup.WorkspaceId);
            Set("editingWorkspaceId", _setup.WorkspaceId);
            Set("workspaceName", "ws");
            Set("showEditorModal", true);
            Set("editorShowCodeGraph", true);
            Set("editorStoredCodeGraph", true);
            Set("editorUseCodeGraph", useCodeGraph);
            Set("editorBuildOutput", new CodeGraphBuildOutputChoice(stored));
            await (Task)typeof(Workspaces).GetMethod("SaveWorkspaceAsync", Private)!.Invoke(Page, null)!;
        });

        public T PageField<T>(string name) => (T)typeof(Workspaces).GetField(name, Private)!.GetValue(Page)!;

        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private Workspaces Page => _created.OfType<Workspaces>().Single();

        private void Set(string name, object? value) => typeof(Workspaces).GetField(name, Private)!.SetValue(Page, value);

        private static Func<string, object, WorkerCommandResponse> WithHostInfo(Func<string, object, WorkerCommandResponse> inner) =>
            (command, args) => command == WorkerHubMethods.GetHostInfo
                ? new WorkerCommandResponse(true, new { codeGraphVersion = "1.6.2" }, null)
                : inner(command, args);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class LeftOut : IComponent
    {
        public void Attach(RenderHandle renderHandle)
        {
        }

        public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
    }

    private sealed class SilentScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
    }
}
