using GrayMoon.Common.Manifest;

namespace GrayMoon.Common.Tests;

/// <summary>
/// graymoon.local.json: a sparse, strict file of this computer's overrides, and how its values combine with the shared
/// definition (local, then shared, then default).
/// </summary>
public sealed class WorkspaceLocalManifestTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Url = "https://github.com/acme/api.git";

    private static WorkspaceManifest Shared() =>
        new(2, new WorkspaceManifestWorkspace(new WorkspaceManifestProfile("Basic", "None", "None")), [], []);

    private static WorkspaceLocalManifest Parse(string json)
    {
        Assert.True(WorkspaceLocalManifestFile.TryParse(json, out var manifest, out var error), error);
        return manifest;
    }

    private static string ParseError(string json)
    {
        Assert.False(WorkspaceLocalManifestFile.TryParse(json, out _, out var error));
        return Assert.IsType<string>(error);
    }

    [Fact]
    public void A_file_with_only_the_version_has_no_override()
    {
        var manifest = Parse("""{ "version": 1 }""");

        Assert.True(manifest.IsEmpty);
    }

    [Fact]
    public void Every_override_is_read_and_null_means_inherit()
    {
        var manifest = Parse($$"""
            {
              "version": 1,
              "codegraph": false,
              "codegraphExcludeBuildOutput": true,
              "mcp": null,
              "workspace": { "reference": true },
              "ai": { "providers": [ { "provider": "claude", "model": "opus" }, { "provider": "codex" } ] },
              "repositories": [
                { "repositoryUrl": "{{Url}}", "reference": true, "referenceRevision": { "branch": "main", "commit": "{{Commit}}" } },
                { "repositoryUrl": "https://github.com/acme/web.git", "reference": false }
              ]
            }
            """);

        Assert.False(manifest.CodeGraph);
        Assert.True(manifest.CodeGraphExcludeBuildOutput);
        Assert.Null(manifest.Mcp);
        Assert.True(manifest.ReferenceDefault);
        Assert.Equal(["claude/opus", "codex/"], manifest.Ai!.Select(p => $"{p.Provider}/{p.Model}"));
        var api = Assert.IsType<WorkspaceLocalRepository>(manifest.Repository("https://GitHub.com/acme/api"));
        Assert.True(api.Reference);
        Assert.Equal(new WorkspaceLocalReferenceRevision("main", Commit), api.ReferenceRevision);
        Assert.False(manifest.Repository("https://github.com/acme/web.git")!.Reference);
    }

    [Theory]
    [InlineData("", "is empty")]
    [InlineData("[]", "JSON object")]
    [InlineData("{ \"codegraph\": true }", "\"version\" is missing")]
    [InlineData("{ \"version\": 2 }", "version 2 is not supported")]
    [InlineData("{ \"version\": 1, \"codegraph\": \"yes\" }", "\"codegraph\" must be true, false or null")]
    [InlineData("{ \"version\": 1, \"codegraphExcludeBuildOutput\": \"true\" }", "\"codegraphExcludeBuildOutput\" must be true, false or null")]
    [InlineData("{ \"version\": 1, \"theme\": \"dark\" }", "\"theme\" is not a setting this GrayMoon knows")]
    [InlineData("{ \"version\": 1, \"versionFiles\": [] }", "\"versionFiles\" is shared by the team")]
    [InlineData("{ \"version\": 1, \"workspace\": { \"profile\": {} } }", "\"workspace.profile\" is shared by the team")]
    [InlineData("{ \"version\": 1, \"ai\": { \"providers\": [ { \"provider\": \"claude\", \"path\": \"C:/x\" } ] } }", "credentials and paths stay on this computer")]
    [InlineData("{ \"version\": 1, \"ai\": { \"providers\": [ { \"provider\": \"claude\" }, { \"provider\": \"Claude\" } ] } }", "listed twice")]
    [InlineData("{ \"version\": 1, \"repositories\": [ { \"repositoryUrl\": \"https://h/a.git\", \"reference\": true }, { \"repositoryUrl\": \"https://H/a\", \"reference\": false } ] }", "listed twice")]
    [InlineData("{ \"version\": 1, \"repositories\": [ { \"repositoryUrl\": \"https://h/a.git\", \"tag\": \"v1\" } ] }", "\"repositories[].tag\" is shared by the team")]
    [InlineData("{ \"version\": 1, \"repositories\": [ { \"repositoryUrl\": \"https://h/a.git\", \"reference\": false, \"referenceRevision\": { \"branch\": \"main\", \"commit\": \"0123456789abcdef0123456789abcdef01234567\" } } ] }", "is not \"reference\": true")]
    [InlineData("{ \"version\": 1, \"repositories\": [ { \"repositoryUrl\": \"https://h/a.git\", \"reference\": true, \"referenceRevision\": { \"branch\": \"main\", \"commit\": \"abc\" } } ] }", "full commit hash")]
    [InlineData("{ \"version\": 1, \"version\": 1 }", "listed twice")]
    [InlineData("{ \"version\": 1, ", "graymoon.local.json")]
    public void A_file_GrayMoon_cannot_use_as_written_is_refused_with_the_reason(string json, string expected)
    {
        Assert.Contains(expected, ParseError(json), StringComparison.Ordinal);
    }

    [Fact]
    public void Serialized_output_is_deterministic_sorted_and_parses_back_to_the_same_values()
    {
        var manifest = WorkspaceLocalManifest.Empty
            .WithRepository("https://github.com/acme/web.git", false, null)
            .WithRepository(Url, true, new WorkspaceLocalReferenceRevision("main", Commit))
            with { Mcp = true, Ai = [new WorkspaceManifestAiProvider("claude", "opus")] };

        var text = WorkspaceLocalManifestFile.Serialize(manifest);

        Assert.Equal(text, WorkspaceLocalManifestFile.Serialize(Parse(text)));
        Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("acme/api", StringComparison.Ordinal) < text.IndexOf("acme/web", StringComparison.Ordinal));
        Assert.DoesNotContain("codegraph", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public void The_build_output_setting_is_written_and_read_back(bool value, string text)
    {
        var manifest = WorkspaceLocalManifest.Empty with { CodeGraphExcludeBuildOutput = value };

        Assert.False(manifest.IsEmpty);
        var json = WorkspaceLocalManifestFile.Serialize(manifest);
        Assert.Contains($"\"codegraphExcludeBuildOutput\": {text}", json, StringComparison.Ordinal);
        Assert.Equal(value, Parse(json).CodeGraphExcludeBuildOutput);
        Assert.Null(Parse("{ \"version\": 1, \"codegraphExcludeBuildOutput\": null }").CodeGraphExcludeBuildOutput);
    }

    [Fact]
    public void Setting_a_repository_to_null_removes_its_entry_and_a_revision_needs_read_only()
    {
        var manifest = WorkspaceLocalManifest.Empty.WithRepository(Url, false, new WorkspaceLocalReferenceRevision("main", Commit));
        Assert.Null(manifest.Repository(Url)!.ReferenceRevision);

        var removed = manifest.WithRepository(Url, null, null);
        Assert.Null(removed.Repository(Url));
        Assert.True(removed.IsEmpty);
    }

    [Fact]
    public void A_recorded_revision_is_written_only_for_a_repository_this_computer_made_read_only()
    {
        var revision = new WorkspaceLocalReferenceRevision("main", Commit);

        Assert.Same(WorkspaceLocalManifest.Empty, WorkspaceLocalManifest.Empty.WithReferenceRevision(Url, revision));
        var writable = WorkspaceLocalManifest.Empty.WithRepository(Url, false, null);
        Assert.Same(writable, writable.WithReferenceRevision(Url, revision));
        var readOnly = WorkspaceLocalManifest.Empty.WithRepository(Url, true, null).WithReferenceRevision(Url, revision);
        Assert.Equal(revision, readOnly.Repository(Url)!.ReferenceRevision);
    }

    [Theory]
    [InlineData(null, null, null, WorkspaceSettingSource.Default)]
    [InlineData(true, null, true, WorkspaceSettingSource.Shared)]
    [InlineData(true, false, false, WorkspaceSettingSource.Local)]
    [InlineData(false, true, true, WorkspaceSettingSource.Local)]
    [InlineData(null, false, false, WorkspaceSettingSource.Local)]
    public void A_switch_is_local_then_shared_then_default(bool? shared, bool? local, bool? effective, WorkspaceSettingSource source)
    {
        var sharedManifest = Shared() with { CodeGraph = shared, CodeGraphExcludeBuildOutput = shared, Mcp = shared };
        var localManifest = WorkspaceLocalManifest.Empty with { CodeGraph = local, CodeGraphExcludeBuildOutput = local, Mcp = local };

        Assert.Equal(new WorkspaceEffectiveSwitch(effective, source), WorkspaceEffectiveSettings.CodeGraph(sharedManifest, localManifest));
        Assert.Equal(new WorkspaceEffectiveSwitch(effective, source), WorkspaceEffectiveSettings.CodeGraphExcludeBuildOutput(sharedManifest, localManifest));
        Assert.Equal(new WorkspaceEffectiveSwitch(effective, source), WorkspaceEffectiveSettings.Mcp(sharedManifest, localManifest));
    }

    [Fact]
    public void Read_only_follows_the_local_override_and_otherwise_the_team()
    {
        Assert.Equal(new WorkspaceEffectiveSwitch(true, WorkspaceSettingSource.Shared), WorkspaceEffectiveSettings.Reference(true, null));
        Assert.Equal(new WorkspaceEffectiveSwitch(false, WorkspaceSettingSource.Local),
            WorkspaceEffectiveSettings.Reference(true, new WorkspaceLocalRepository(Url, false)));
        Assert.Equal(new WorkspaceEffectiveSwitch(true, WorkspaceSettingSource.Local),
            WorkspaceEffectiveSettings.ReferenceDefault(false, WorkspaceLocalManifest.Empty with { ReferenceDefault = true }));
    }

    [Fact]
    public void The_revision_comes_from_where_read_only_comes_from_and_a_local_unlock_hides_the_shared_one()
    {
        var shared = new WorkspaceManifestRepository("api", Url, "https://github.com", Branch: "main", Commit: Commit);
        var localCommit = new string('a', 40);

        Assert.Equal(("main", Commit, WorkspaceSettingSource.Shared), WorkspaceEffectiveSettings.ReferenceRevision(shared, true, null));
        Assert.Null(WorkspaceEffectiveSettings.ReferenceRevision(shared, true, new WorkspaceLocalRepository(Url, false)));
        Assert.Equal(("dev", localCommit, WorkspaceSettingSource.Local),
            WorkspaceEffectiveSettings.ReferenceRevision(shared, false, new WorkspaceLocalRepository(Url, true, new("dev", localCommit))));
        Assert.Null(WorkspaceEffectiveSettings.ReferenceRevision(shared with { Tag = "v1" }, true, null));
    }

    [Fact]
    public void AI_providers_merge_by_id_and_a_local_entry_replaces_the_shared_one()
    {
        var shared = Shared() with { Ai = new WorkspaceManifestAi([new("claude", "sonnet"), new("future-tool", "x1")]) };
        var local = WorkspaceLocalManifest.Empty with { Ai = [new("Claude"), new("codex")] };

        var merged = WorkspaceEffectiveSettings.Ai(shared, local)!;

        Assert.Equal(["future-tool/x1", "Claude/", "codex/"], merged.Providers.Select(p => $"{p.Provider}/{p.Model}"));
        Assert.Same(shared.Ai, WorkspaceEffectiveSettings.Ai(shared, WorkspaceLocalManifest.Empty));
    }
}
