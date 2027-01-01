using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Manifest;

namespace GrayMoon.App.Tests.Repos;

/// <summary>
/// The merge rule of the shared files: the definition on disk owns the repository list, this computer's Workspace owns
/// the values. A repository this computer does not have (pending) stays exactly as the file has it.
/// </summary>
public sealed class WorkspaceDefinitionMergeTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherSha = "89abcdef0123456789abcdef0123456789abcdef";
    private const string GitHub = "https://github.com";
    private const string OtherHost = "https://git.example.com";
    private const string RootUrl = "https://github.com/acme/ws-root.git";

    private static readonly WorkspaceManifestFile File = new();
    private static readonly WorkspaceManifestRepository Api = Repository("Api");
    private static readonly WorkspaceManifestRepository Web = Repository("Web");

    // Id 1 is Api, id 2 is Web: the Source repositories of the Workspace in the database.
    private static readonly Dictionary<int, string> SourceUrls = new() { [1] = Api.RepositoryUrl, [2] = Web.RepositoryUrl };

    // --- Pending repositories (R4, AC3) ---

    [Fact]
    public void A_pending_read_only_entry_keeps_every_value()
    {
        var pending = Repository("Impact", OtherHost) with { Reference = true, Branch = "main", Commit = Sha };
        var existing = Definition([Api with { Reference = false }, pending], reference: false, connectors: [GitHub, OtherHost]);

        var merged = Merge(existing, Definition([Api, Web]));

        Assert.Contains(pending, merged.Repositories);
        Assert.Equal([OtherHost, GitHub], merged.Connectors.Select(c => c.Url).Order());
        AssertReadable(merged);
    }

    [Fact]
    public void A_pending_entry_keeps_its_tag_and_commit()
    {
        var pending = Repository("Impact") with { Tag = "v1.2.3", Commit = Sha };

        var merged = Merge(Definition([Api, pending]), Definition([Api]));

        Assert.Equal([Api, pending], merged.Repositories);
        AssertReadable(merged);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(null, true, false)]
    public void When_the_read_only_default_changes_a_pending_entry_without_its_own_value_gets_the_old_state(
        bool? oldDefault, bool newDefault, bool expected)
    {
        var pending = Repository("Impact");
        var existing = Definition([Api, pending], reference: oldDefault);
        var local = Definition([Api with { Reference = false }], reference: newDefault);

        var merged = Merge(existing, local);

        Assert.Equal(newDefault, merged.Workspace.Reference);
        Assert.Equal(pending with { Reference = expected }, Entry(merged, "Impact"));
        AssertReadable(merged);
    }

    [Fact]
    public void When_the_read_only_default_changes_a_pending_entry_with_its_own_value_stays()
    {
        var pending = Repository("Impact") with { Reference = false };
        var existing = Definition([pending], reference: false);

        var merged = Merge(existing, Definition([Api with { Reference = false }], reference: true));

        Assert.Equal([pending], merged.Repositories);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, null)]
    public void While_the_read_only_default_stays_a_pending_entry_gets_no_value(bool oldDefault, bool? localDefault)
    {
        // The database omits read only state while there is none: absent and false are the same default.
        var pending = Repository("Impact");

        var merged = Merge(Definition([pending], reference: oldDefault), Definition([Api], reference: localDefault));

        Assert.Equal([pending], merged.Repositories);
        Assert.Equal(oldDefault, merged.Workspace.Reference);
    }

    [Fact]
    public void A_connector_stays_for_a_pending_entry_that_names_it_in_another_form()
    {
        var pending = Repository("Impact", "https://GIT.example.com/api/v3/");

        var merged = Merge(Definition([Api, pending], connectors: [GitHub, OtherHost]), Definition([Api]));

        Assert.Equal([OtherHost, GitHub], merged.Connectors.Select(c => c.Url).Order());
    }

    [Fact]
    public void A_connector_that_no_entry_uses_is_not_written()
    {
        // OtherHost belongs to the unlisted Web only, https://old.example.com to nothing.
        var local = Definition([Api, Repository("Web", OtherHost)], connectors: [GitHub, OtherHost]);

        var merged = Merge(Definition([Api], connectors: [GitHub, "https://old.example.com"]), local);

        Assert.Equal([GitHub], merged.Connectors.Select(c => c.Url));
    }

    [Fact]
    public void The_connector_of_a_source_that_was_added_is_written()
    {
        var local = Definition([Api, Repository("Web", OtherHost)], connectors: [GitHub, OtherHost]);

        var merged = Merge(Definition([Api]), local, new WorkspaceDefinitionEdit { AddedRepositoryIds = [2] });

        Assert.Equal([OtherHost, GitHub], merged.Connectors.Select(c => c.Url).Order());
    }

    // --- Entries of Sources ---

    [Fact]
    public void A_source_entry_gets_the_local_values_and_keeps_its_recorded_revision()
    {
        var existing = Definition(
            [
                Api with { Name = "Old", ConnectorUrl = OtherHost, Reference = false, Branch = "main", Commit = Sha },
                Web with { Reference = true, Tag = "v1", Commit = OtherSha },
            ],
            reference: false);
        var local = Definition([Api with { Reference = true }, Web with { Reference = false }], reference: false);

        var merged = Merge(existing, local);

        Assert.Equal(
            [
                Api with { Reference = true, Branch = "main", Commit = Sha },
                Web with { Reference = false, Tag = "v1", Commit = OtherSha },
            ],
            merged.Repositories);
        AssertReadable(merged);
    }

    [Fact]
    public void Sections_the_file_owns_stay_and_the_profile_comes_from_the_workspace()
    {
        var versionFile = new WorkspaceManifestVersionFile("Impact", "version.txt", ["{Impact}"]);
        var ai = new WorkspaceManifestAi([new WorkspaceManifestAiProvider("claude", "x")]);
        var existing = Definition([Api]) with { CodeGraph = true, CodeGraphExcludeBuildOutput = false, Mcp = true, Ai = ai, VersionFiles = [versionFile] };
        var profile = new WorkspaceManifestProfile("dotnet", "gitversion", "github");
        var local = Definition([Api]) with { Workspace = new WorkspaceManifestWorkspace(profile) };

        var merged = Merge(existing, local);

        Assert.True(merged.CodeGraph);
        Assert.False(merged.CodeGraphExcludeBuildOutput);
        Assert.True(merged.Mcp);
        Assert.Same(ai, merged.Ai);
        Assert.Equal([versionFile], merged.VersionFiles);
        Assert.Equal(profile, merged.Workspace.Profile);
    }

    [Fact]
    public void A_version_2_definition_stays_version_2_with_explicit_source_state()
    {
        var pending = Repository("Impact");

        var merged = Merge(Definition([Api, pending], reference: false), Definition([Api]));

        Assert.Equal(2, merged.SchemaVersion);
        Assert.False(merged.Workspace.Reference);
        Assert.Equal([Api with { Reference = false }, pending], merged.Repositories);
    }

    [Fact]
    public void A_second_equal_write_gives_the_same_text()
    {
        var existing = Definition(
            [Api, Repository("Impact", OtherHost), Repository("Tools") with { Tag = "v1", Commit = Sha }],
            reference: true,
            connectors: [GitHub, OtherHost]);
        var local = Definition([Api with { Reference = false }, Web with { Reference = true }], reference: false);

        var first = File.Serialize(Merge(existing, local));
        Assert.True(File.TryParse(first, out var parsed, out var error), error);

        Assert.Equal(first, File.Serialize(Merge(parsed, local)));
        Assert.Contains("\"Impact\"", first);
        Assert.DoesNotContain("\"Web\"", first);
    }

    // --- The edit: add and remove (R5, R6, R8, R9, AC10) ---

    [Fact]
    public void An_unlisted_source_is_not_added_without_an_edit()
    {
        var merged = Merge(Definition([Api]), Definition([Api, Web]));

        Assert.Equal([Api], merged.Repositories);
    }

    [Fact]
    public void Only_the_added_source_gets_an_entry()
    {
        var local = Definition([Api, Repository("Tools"), Web]);

        var merged = Merge(Definition([Api]), local, new WorkspaceDefinitionEdit { AddedRepositoryIds = [2, 99] });

        Assert.Equal([Api, Web], merged.Repositories);
    }

    [Fact]
    public void Add_all_unlisted_adds_each_source_and_keeps_pending_entries()
    {
        var pending = Repository("Impact");

        var merged = Merge(Definition([pending]), Definition([Api, Web]), new WorkspaceDefinitionEdit { AddAllUnlisted = true });

        Assert.Equal([pending, Api, Web], merged.Repositories);
    }

    [Theory]
    [InlineData("https://github.com/acme/Web")]
    [InlineData("git@github.com:ACME/web.git")]
    public void Adding_a_repository_the_file_has_under_another_name_or_url_form_gives_one_entry(string urlInFile)
    {
        var listed = Web with { Name = "OldWeb", RepositoryUrl = urlInFile };

        var merged = Merge(Definition([Api, listed]), Definition([Api, Web]), new WorkspaceDefinitionEdit { AddedRepositoryIds = [2] });

        // The name is a local value; the URL is not, so the form in the file stays.
        Assert.Equal([Api, Web with { RepositoryUrl = urlInFile }], merged.Repositories);
    }

    [Fact]
    public void A_removal_and_an_addition_in_one_save_keep_the_pending_entry()
    {
        var pending = Repository("Impact");
        var edit = new WorkspaceDefinitionEdit
        {
            AddedRepositoryIds = [2],
            RemovedRepositoryUrls = ["git@github.com:acme/api.git"],
        };

        // The removed Source is still in the database: the definition is written first.
        var merged = Merge(Definition([Api, pending]), Definition([Api, Web]), edit);

        Assert.Equal([pending, Web], merged.Repositories);
    }

    [Fact]
    public void A_removal_wins_over_add_all_unlisted()
    {
        var edit = new WorkspaceDefinitionEdit { AddAllUnlisted = true, RemovedRepositoryUrls = [Api.RepositoryUrl] };

        var merged = Merge(Definition([]), Definition([Api, Web]), edit);

        Assert.Equal([Web], merged.Repositories);
    }

    [Fact]
    public void Of_two_entries_with_the_same_url_the_first_stays_with_its_own_revision()
    {
        var existing = Definition(
            [
                Api,
                Api with { Name = "Api2", Tag = "v9", Commit = Sha },
                Repository("Impact"),
                Repository("Impact") with { Name = "Impact2", Tag = "v9", Commit = Sha },
            ]);

        var merged = Merge(existing, Definition([Api]));

        Assert.Equal([Api, Repository("Impact")], merged.Repositories);
    }

    [Fact]
    public void The_workspace_repository_never_gets_an_entry()
    {
        var root = Repository("ws-root", OtherHost) with { RepositoryUrl = "git@github.com:acme/ws-root.git" };
        var edit = new WorkspaceDefinitionEdit { AddAllUnlisted = true };
        var existing = Definition([Api, root], connectors: [GitHub, OtherHost]);

        var merged = Merge(existing, Definition([Api, root]), edit);

        Assert.Equal([Api], merged.Repositories);
        Assert.Equal([GitHub], merged.Connectors.Select(c => c.Url));
        Assert.Equal([Api], Merge(null, Definition([Api, root])).Repositories);
    }

    // --- Entries without a URL (R4) ---

    [Fact]
    public void Entries_without_a_url_cannot_be_compared_and_each_of_them_stays()
    {
        var first = Repository("First") with { RepositoryUrl = "" };
        var second = Repository("Second") with { RepositoryUrl = " " };
        var existing = Definition([Api, first, second]);

        // A Source without a URL (Web here) is not one of them.
        var merged = Merge(existing, Definition([Api, Web with { RepositoryUrl = "" }]), new WorkspaceDefinitionEdit { AddAllUnlisted = true });

        Assert.Equal([Api, first, second], merged.Repositories);
        Assert.Equal(["Api", "First", "Second"], WorkspaceDefinitionMerge.RepositoryNames(existing, Definition([Api]), RootUrl));
    }

    [Fact]
    public void Without_a_definition_sources_without_a_url_are_all_listed()
    {
        var local = Definition([Api with { RepositoryUrl = "" }, Web with { RepositoryUrl = "" }]);

        Assert.Equal(local.Repositories, Merge(null, local).Repositories);
        Assert.Equal(["Api", "Web"], WorkspaceDefinitionMerge.RepositoryNames(null, local, RootUrl));
    }

    // --- No definition (R13, AC16) ---

    [Fact]
    public void Without_a_definition_each_source_gets_an_entry_except_a_removed_one()
    {
        var versionFile = new WorkspaceManifestVersionFile("Api", "version.txt", ["{Api}"]);
        var local = Definition([Api, Repository("Web", OtherHost)], connectors: [GitHub, OtherHost]) with { VersionFiles = [versionFile] };

        var all = Merge(null, local);
        Assert.Equal(local.Repositories, all.Repositories);
        Assert.Equal(local.Connectors, all.Connectors);
        Assert.Equal([versionFile], all.VersionFiles);

        var removed = Merge(null, local, new WorkspaceDefinitionEdit { RemovedRepositoryUrls = [Web.RepositoryUrl] });
        Assert.Equal([Api], removed.Repositories);
        Assert.Equal([GitHub], removed.Connectors.Select(c => c.Url));
    }

    // --- Names for codegraph.json and .gitignore ---

    [Fact]
    public void Names_are_the_entries_of_the_definition_and_a_source_uses_its_local_folder_name()
    {
        var definition = Definition(
            [
                Api with { Name = "OldApi" },
                Repository("Impact"),
                Repository("Impact") with { Name = "Impact2" },
                Repository("ws-root"),
            ]);

        // Web is unlisted: it is in the Workspace and not in the definition.
        var names = WorkspaceDefinitionMerge.RepositoryNames(definition, Definition([Api, Web]), RootUrl);

        Assert.Equal(["Api", "Impact"], names);
    }

    [Fact]
    public void Without_a_definition_the_names_are_the_sources()
    {
        var names = WorkspaceDefinitionMerge.RepositoryNames(null, Definition([Api, Web, Repository("ws-root")]), RootUrl);

        Assert.Equal(["Api", "Web"], names);
    }

    private static WorkspaceManifest Merge(
        WorkspaceManifest? existing, WorkspaceManifest local, WorkspaceDefinitionEdit? edit = null) =>
        WorkspaceDefinitionMerge.Merge(existing, local, SourceUrls, RootUrl, edit ?? WorkspaceDefinitionEdit.None);

    private static WorkspaceManifestRepository Repository(string name, string connectorUrl = GitHub) =>
        new(name, $"https://github.com/acme/{name}.git", connectorUrl);

    private static WorkspaceManifestRepository Entry(WorkspaceManifest manifest, string name) =>
        Assert.Single(manifest.Repositories, r => r.Name == name);

    /// <summary>A definition; version 2 when it holds read only data, as a file on disk would be.</summary>
    private static WorkspaceManifest Definition(
        IReadOnlyList<WorkspaceManifestRepository> repositories, bool? reference = null, string[]? connectors = null) =>
        new(
            reference is null && repositories.All(r => r.Reference is null && r.Branch is null) ? 1 : 2,
            new WorkspaceManifestWorkspace(new WorkspaceManifestProfile("basic", "none", "none"), reference),
            (connectors ?? [GitHub]).Select(url => new WorkspaceManifestConnector("github", url)).ToList(),
            repositories);

    private static void AssertReadable(WorkspaceManifest manifest)
    {
        Assert.True(File.TryParse(File.Serialize(manifest), out var parsed, out var error), error);
        Assert.Equal(manifest.Repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase), parsed!.Repositories);
    }
}
