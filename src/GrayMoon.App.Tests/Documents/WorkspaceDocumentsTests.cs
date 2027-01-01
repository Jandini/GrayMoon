using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Documents;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Documents;

public sealed class DocumentCatalogMergerTests
{
    private static readonly DocumentRepositoryRoot RootRepository = new(1, 11, "workspace", string.Empty, HasStoredStatus: true);
    private static readonly DocumentRepositoryRoot Api = new(2, 12, "Api", "Api", HasStoredStatus: true);
    private static readonly DocumentRepositoryRoot Unscanned = new(3, 13, "Tools", "Tools", HasStoredStatus: false);

    private static DocumentCatalogEntry Entry(string path, long ticks = 100) => new(path, ticks);

    private static DocumentChange Change(
        int repository, string path, GitChangeKind index = GitChangeKind.None, GitChangeKind worktree = GitChangeKind.Modified,
        string? originalPath = null, bool conflicted = false) =>
        new(repository, path, originalPath, index, worktree, conflicted);

    [Fact]
    public void The_longest_containing_repository_owns_a_file()
    {
        var rows = DocumentCatalogMerger.Merge(
            [Entry("README.md"), Entry("Api/docs/a.md"), Entry("Apiary/b.md"), Entry("Tools/t.md")],
            new DocumentGitOverlay([RootRepository, Api, Unscanned], []));

        var byPath = rows.ToDictionary(r => r.RelativePath);
        Assert.Same(RootRepository, byPath["README.md"].Repository);
        Assert.Equal("README.md", byPath["README.md"].RepositoryPath);
        Assert.Same(Api, byPath["Api/docs/a.md"].Repository);
        Assert.Equal("docs/a.md", byPath["Api/docs/a.md"].RepositoryPath);
        // A folder whose name only starts with the repository's name is not inside it.
        Assert.Same(RootRepository, byPath["Apiary/b.md"].Repository);
        Assert.True(byPath["README.md"].IsStatusKnown);
        Assert.False(byPath["Tools/t.md"].IsStatusKnown);
    }

    [Fact]
    public void A_file_under_no_repository_has_an_unknown_status()
    {
        var row = Assert.Single(DocumentCatalogMerger.Merge([Entry("notes/a.md")], new DocumentGitOverlay([Api], [])));

        Assert.Null(row.Repository);
        Assert.False(row.IsStatusKnown);
        Assert.False(row.IsChanged);
        Assert.Empty(row.Markers);
        Assert.Equal("a.md", row.Name);
        Assert.Equal("notes", row.Directory);
    }

    [Fact]
    public void A_change_is_attached_to_its_catalog_row_by_the_context_path()
    {
        var rows = DocumentCatalogMerger.Merge(
            [Entry("Api/docs/a.md"), Entry("Api/docs/b.md")],
            new DocumentGitOverlay([Api], [Change(2, "docs/a.md")]));

        var changed = rows.Single(r => r.RelativePath == "Api/docs/a.md");
        Assert.True(changed.IsChanged);
        Assert.Equal("M", Assert.Single(changed.Markers).Letter);
        Assert.False(rows.Single(r => r.RelativePath == "Api/docs/b.md").IsChanged);
    }

    [Fact]
    public void A_path_that_is_staged_and_changed_is_one_row_with_both_indicators()
    {
        var row = Assert.Single(DocumentCatalogMerger.Merge(
            [Entry("Api/a.md")],
            new DocumentGitOverlay([Api], [Change(2, "a.md", index: GitChangeKind.Added, worktree: GitChangeKind.Modified)])));

        Assert.Equal(["A", "M"], row.Markers.Select(m => m.Letter));
        Assert.Equal(["Staged: Added", "Modified"], row.Markers.Select(m => m.Label));
    }

    [Fact]
    public void A_deleted_document_is_a_row_built_from_git_with_no_time()
    {
        var rows = DocumentCatalogMerger.Merge(
            [Entry("Api/kept.md")],
            new DocumentGitOverlay([Api], [Change(2, "docs/gone.md", worktree: GitChangeKind.Deleted)]));

        var gone = rows.Single(r => r.RelativePath == "Api/docs/gone.md");
        Assert.False(gone.InCatalog);
        Assert.Null(gone.ModifiedUtcTicks);
        Assert.True(gone.IsDeleted);
        Assert.Equal("D", Assert.Single(gone.Markers).Letter);
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void A_conflict_shows_one_indicator()
    {
        var row = Assert.Single(DocumentCatalogMerger.Merge(
            [Entry("Api/a.md")],
            new DocumentGitOverlay([Api], [Change(2, "a.md", GitChangeKind.Unmerged, GitChangeKind.Unmerged, conflicted: true)])));

        var marker = Assert.Single(row.Markers);
        Assert.Equal(("U", "Conflict", "conflict"), (marker.Letter, marker.Label, marker.CssClass));
        Assert.Equal(0, row.StatusRank);
    }

    [Fact]
    public void An_outer_repository_does_not_report_files_of_a_repository_below_it()
    {
        // The root repository lists the nested folder as untracked content; that is not a change of the document.
        var rows = DocumentCatalogMerger.Merge(
            [Entry("Api/a.md")],
            new DocumentGitOverlay([RootRepository, Api], [Change(1, "Api/a.md", worktree: GitChangeKind.Untracked)]));

        Assert.False(Assert.Single(rows).IsChanged);
    }

    [Fact]
    public void The_status_letters_are_the_ones_the_changes_tree_shows()
    {
        Assert.Equal("A", GitChangeStatusPresentation.Letter(GitChangeKind.Untracked, false));
        Assert.Equal("New file", GitChangeStatusPresentation.Label(GitChangeKind.Untracked, false));
        Assert.Equal("added", GitChangeStatusPresentation.CssClass(GitChangeKind.Untracked, false));
        Assert.Equal("R", GitChangeStatusPresentation.Letter(GitChangeKind.Renamed, false));
        Assert.Equal("renamed", GitChangeStatusPresentation.CssClass(GitChangeKind.Renamed, false));
        Assert.Equal("U", GitChangeStatusPresentation.Letter(GitChangeKind.Modified, true));
        Assert.Equal("modified", GitChangeStatusPresentation.CssClass(GitChangeKind.TypeChanged, false));
    }
}

public sealed class DocumentRowQueryTests
{
    private static readonly DocumentRepositoryRoot Repository = new(1, 11, "repo", string.Empty, HasStoredStatus: true);

    private static List<DocumentRow> Rows(params (string Path, long? Ticks, bool Changed)[] items)
    {
        var entries = items.Where(i => i.Ticks is not null).Select(i => new DocumentCatalogEntry(i.Path, i.Ticks!.Value)).ToList();
        var changes = items.Where(i => i.Changed)
            .Select(i => new DocumentChange(1, i.Path, null, GitChangeKind.None, i.Ticks is null ? GitChangeKind.Deleted : GitChangeKind.Modified, false))
            .ToList();
        return DocumentCatalogMerger.Merge(entries, new DocumentGitOverlay([Repository], changes));
    }

    private static IEnumerable<string> Paths(IEnumerable<DocumentRow> rows) => rows.Select(r => r.RelativePath);

    [Fact]
    public void The_default_order_is_newest_first_unknown_last_ties_by_path()
    {
        var rows = Rows(("b.md", 10, false), ("a.md", 10, false), ("new.md", 99, false), ("deleted.md", null, true), ("old.md", 1, false));

        var result = DocumentRowQuery.Apply(rows, null, null, DocumentSortColumn.Modified, descending: true);

        Assert.Equal(["new.md", "a.md", "b.md", "old.md", "deleted.md"], Paths(result));
    }

    [Fact]
    public void Oldest_first_still_puts_an_unknown_time_last()
    {
        var rows = Rows(("a.md", 10, false), ("deleted.md", null, true), ("old.md", 1, false));

        var result = DocumentRowQuery.Apply(rows, null, null, DocumentSortColumn.Modified, descending: false);

        Assert.Equal(["old.md", "a.md", "deleted.md"], Paths(result));
    }

    [Fact]
    public void Every_column_sorts()
    {
        var rows = Rows(("docs/Zeta.md", 3, false), ("api/alpha.md", 2, true), ("readme.md", 1, false));

        Assert.Equal(["api/alpha.md", "readme.md", "docs/Zeta.md"],
            Paths(DocumentRowQuery.Apply(rows, null, null, DocumentSortColumn.Name, descending: false)));
        Assert.Equal(["docs/Zeta.md", "api/alpha.md", "readme.md"],
            Paths(DocumentRowQuery.Apply(rows, null, null, DocumentSortColumn.Location, descending: true)));
        Assert.Equal("api/alpha.md",
            DocumentRowQuery.Apply(rows, null, null, DocumentSortColumn.Status, descending: false)[0].RelativePath);
    }

    private static HashSet<string> Letters(params string[] letters) => new(letters, StringComparer.Ordinal);

    [Fact]
    public void A_status_letter_combines_with_the_query_and_keeps_the_sort()
    {
        var rows = Rows(("docs/design.md", 5, true), ("docs/design-old.md", 9, false), ("api/design.md", 7, true), ("api/other.md", 8, true));

        var result = DocumentRowQuery.Apply(rows, "design", Letters("M"), DocumentSortColumn.Modified, descending: true);

        Assert.Equal(["api/design.md", "docs/design.md"], Paths(result));
    }

    [Fact]
    public void Each_status_letter_filters_on_its_own_and_several_show_their_documents_together()
    {
        var rows = Rows(("modified.md", 5, true), ("clean.md", 9, false), ("deleted.md", null, true));

        Assert.Equal(["modified.md"], Paths(DocumentRowQuery.Apply(rows, null, Letters("M"), DocumentSortColumn.Name, descending: false)));
        Assert.Equal(["deleted.md"], Paths(DocumentRowQuery.Apply(rows, null, Letters("D"), DocumentSortColumn.Name, descending: false)));
        Assert.Equal(["deleted.md", "modified.md"],
            Paths(DocumentRowQuery.Apply(rows, null, Letters("M", "D"), DocumentSortColumn.Name, descending: false)));
        Assert.Empty(DocumentRowQuery.Apply(rows, null, Letters("A"), DocumentSortColumn.Name, descending: false));
        // Nothing switched on is every document.
        Assert.Equal(3, DocumentRowQuery.Apply(rows, null, Letters(), DocumentSortColumn.Name, descending: false).Count);
    }
    [Fact]
    public void The_sort_order_does_not_change_with_the_query()
    {
        var rows = Rows(("a/plan.md", 1, false), ("b/plan-b.md", 3, false), ("c/planning.md", 2, false));

        var result = DocumentRowQuery.Apply(rows, "plan", null, DocumentSortColumn.Modified, descending: true);

        Assert.Equal(["b/plan-b.md", "c/planning.md", "a/plan.md"], Paths(result));
    }
}

public sealed class DocumentStatusFilterTests
{
    private static readonly DocumentRepositoryRoot Repository = new(1, 11, "repo", string.Empty, HasStoredStatus: true);

    private static List<DocumentRow> Rows(params DocumentChange[] changes) =>
        DocumentCatalogMerger.Merge(
            [new DocumentCatalogEntry("clean.md", 1)], new DocumentGitOverlay([Repository], changes));

    private static DocumentChange Change(string path, GitChangeKind index, GitChangeKind worktree, bool conflicted = false) =>
        new(1, path, null, index, worktree, conflicted);

    [Fact]
    public void Only_the_letters_the_documents_carry_are_offered_in_a_fixed_order_with_their_counts()
    {
        var rows = Rows(
            Change("gone.md", GitChangeKind.None, GitChangeKind.Deleted),
            Change("new.md", GitChangeKind.None, GitChangeKind.Untracked),
            Change("added.md", GitChangeKind.Added, GitChangeKind.None),
            Change("edited.md", GitChangeKind.None, GitChangeKind.Modified));

        var letters = DocumentStatusFilter.Summarize(rows);

        Assert.Equal([("M", 1, "modified"), ("A", 2, "added"), ("D", 1, "deleted")],
            letters.Select(l => (l.Letter, l.Count, l.CssClass)));
        Assert.Empty(DocumentStatusFilter.Summarize(Rows()));
    }

    [Fact]
    public void A_document_staged_and_changed_counts_once_per_letter()
    {
        var rows = Rows(
            Change("twice.md", GitChangeKind.Modified, GitChangeKind.Modified),
            Change("both.md", GitChangeKind.Added, GitChangeKind.Modified),
            Change("fight.md", GitChangeKind.Unmerged, GitChangeKind.Unmerged, conflicted: true));

        var letters = DocumentStatusFilter.Summarize(rows);

        Assert.Equal([("M", 2), ("A", 1), ("U", 1)], letters.Select(l => (l.Letter, l.Count)));
        Assert.Equal("conflict", letters[2].CssClass);
        // A document with two letters is found by either.
        var both = rows.Single(r => r.RelativePath == "both.md");
        Assert.True(DocumentStatusFilter.Matches(both, new HashSet<string> { "A" }));
        Assert.True(DocumentStatusFilter.Matches(both, new HashSet<string> { "M" }));
        Assert.False(DocumentStatusFilter.Matches(both, new HashSet<string> { "D" }));
    }

    [Fact]
    public void A_letter_that_is_switched_on_stays_offered_when_no_document_carries_it_any_more()
    {
        var present = DocumentStatusFilter.Summarize(Rows(Change("edited.md", GitChangeKind.None, GitChangeKind.Modified)));

        var toggles = DocumentStatusFilter.Toggles(present, new HashSet<string> { "D", "M" });

        Assert.Equal([("M", 1), ("D", 0)], toggles.Select(l => (l.Letter, l.Count)));
        Assert.Equal(["M"], DocumentStatusFilter.Toggles(present, new HashSet<string>()).Select(l => l.Letter));
    }
}

public sealed class DocumentSearchMatcherTests
{
    private static DocumentRow Row(string path) =>
        Assert.Single(DocumentCatalogMerger.Merge([new DocumentCatalogEntry(path, 1)], DocumentGitOverlay.Empty));

    [Theory]
    [InlineData("docs/authentication/design.md", "design", true)]
    [InlineData("docs/authentication/design.md", "DESIGN", true)]
    [InlineData("docs/authentication/design.md", ".md", true)]
    // A plain term is the file name only: a folder name does not match.
    [InlineData("docs/authentication/design.md", "authentication", false)]
    [InlineData("docs/authentication/design.md", "path:authentication", true)]
    [InlineData("docs/authentication/design.md", "path:docs/auth", true)]
    [InlineData("docs/authentication/design.md", "path:docs\\auth", true)]
    // path: is the directory only: the file name does not match.
    [InlineData("docs/authentication/design.md", "path:design", false)]
    [InlineData("docs/authentication/design.md", "design path:authentication", true)]
    [InlineData("docs/authentication/design.md", "design path:billing", false)]
    [InlineData("docs/authentication/design.md", "plan or design", true)]
    [InlineData("docs/authentication/design.md", "(plan or design) and path:docs", true)]
    [InlineData("docs/authentication/design.md", "(plan or notes) and path:docs", false)]
    // A file at the root has no directory.
    [InlineData("README.md", "path:readme", false)]
    [InlineData("README.md", "readme", true)]
    public void A_plain_term_is_the_name_and_path_is_the_directory(string path, string query, bool expected) =>
        Assert.Equal(expected, DocumentSearchMatcher.Matches(Row(path), query));

    [Theory]
    // In the tree a plain term matches anywhere in the path: the folder or the file.
    [InlineData("docs/authentication/design.md", "authentication", true)]
    [InlineData("docs/authentication/design.md", "design", true)]
    [InlineData("docs/authentication/design.md", "tion\\des", true)]
    [InlineData("docs/authentication/design.md", "docs design", true)]
    [InlineData("docs/authentication/design.md", "docs billing", false)]
    [InlineData("docs/authentication/design.md", "path:authentication", true)]
    [InlineData("docs/authentication/design.md", "path:design", false)]
    [InlineData("docs/authentication/design.md", "status:design", false)]
    [InlineData("docs/authentication/design.md", "", true)]
    public void The_tree_filter_matches_a_plain_term_anywhere_in_the_path(string path, string query, bool expected) =>
        Assert.Equal(expected, DocumentSearchMatcher.MatchesInTree(Row(path), query));

    [Theory]
    [InlineData("status:design")]
    [InlineData("repo:docs")]
    [InlineData("name:design")]
    public void An_unknown_field_matches_nothing(string query) =>
        Assert.False(DocumentSearchMatcher.Matches(Row("docs/design.md"), query));

    [Fact]
    public void An_empty_query_matches_everything()
    {
        Assert.True(DocumentSearchMatcher.Matches(Row("a.md"), null));
        Assert.True(DocumentSearchMatcher.Matches(Row("a.md"), "  "));
    }

    /// <summary>Issue 611: a folder clicked in the tree becomes the search, with the phrase that was there.</summary>
    [Theory]
    [InlineData(null, "docs/architecture", "path:docs/architecture")]
    [InlineData("  ", "docs", "path:docs")]
    [InlineData("design", "docs/architecture", "path:docs/architecture design")]
    [InlineData("", "docs\\architecture", "path:docs\\architecture")]
    // The folder replaces the path: terms of a plain phrase, and the "and" that joined them goes with them.
    [InlineData("path:old design", "docs", "path:docs design")]
    [InlineData("design and PATH:old\\x", "docs", "path:docs design")]
    // A phrase with "or" or parentheses is kept whole.
    [InlineData("plan or design", "docs", "path:docs and (plan or design)")]
    [InlineData("(plan or design) path:old", "docs", "path:docs and ((plan or design) path:old)")]
    // No quoting in the grammar: what would end a term divides the folder into terms that all have to match.
    [InlineData("", "My Docs/user guide (v2)", "path:My path:Docs/user path:guide path:v2")]
    public void A_folder_becomes_path_terms_in_front_of_the_phrase(string? phrase, string folder, string expected) =>
        Assert.Equal(expected, DocumentSearchMatcher.InFolder(phrase, folder));

    [Theory]
    [InlineData("docs/architecture", "docs/architecture/design.md", true)]
    [InlineData("docs\\architecture", "docs/architecture/design.md", true)]
    [InlineData("docs/architecture", "docs/architecture/deep/er.md", true)]
    [InlineData("docs/architecture", "docs/todo/design.md", false)]
    [InlineData("My Docs/user guide (v2)", "My Docs/user guide (v2)/intro.md", true)]
    [InlineData("My Docs/user guide (v2)", "My Docs/admin guide (v2)/intro.md", false)]
    public void The_search_of_a_folder_is_valid_and_lists_the_documents_of_that_folder(string folder, string path, bool expected)
    {
        Assert.True(DocumentSearchMatcher.IsCompleteQuery(DocumentSearchMatcher.InFolder(null, folder)));
        Assert.Equal(expected, DocumentSearchMatcher.Matches(Row(path), DocumentSearchMatcher.InFolder(null, folder)));
        // With a phrase that has to be kept whole, the folder still applies to all of it.
        var withPhrase = DocumentSearchMatcher.InFolder("intro or design or er", folder);
        Assert.True(DocumentSearchMatcher.IsCompleteQuery(withPhrase));
        Assert.Equal(expected, DocumentSearchMatcher.Matches(Row(path), withPhrase));
    }

    [Theory]
    [InlineData("design", true)]
    [InlineData("design path:auth", true)]
    [InlineData("(a or b)", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    // An unfinished field, or text the grammar refuses, is not worth a scan of the disk.
    [InlineData("path:", false)]
    [InlineData("design path:", false)]
    [InlineData("(design", false)]
    [InlineData("design and", false)]
    public void Only_a_complete_valid_query_may_start_a_scan(string query, bool expected) =>
        Assert.Equal(expected, DocumentSearchMatcher.IsCompleteQuery(query));

    [Fact]
    public void Only_plain_terms_are_highlighted_in_the_name()
    {
        Assert.Equal(["design", "plan"], DocumentSearchMatcher.GetNameTerms("design path:auth or plan"));
        Assert.Empty(DocumentSearchMatcher.GetNameTerms("path:auth"));
        Assert.Empty(DocumentSearchMatcher.GetNameTerms(null));
    }

    [Fact]
    public void Highlight_marks_every_match_and_joins_overlaps()
    {
        var segments = DocumentSearchMatcher.Highlight("Design-design.md", ["design", "sign-d"]);

        Assert.Equal(
            [new DocumentNameSegment("Design-design", true), new DocumentNameSegment(".md", false)],
            segments);
        Assert.Equal(
            [new DocumentNameSegment("readme.md", false)],
            DocumentSearchMatcher.Highlight("readme.md", ["design"]));
        Assert.Equal(
            [new DocumentNameSegment("read", false), new DocumentNameSegment("ME", true), new DocumentNameSegment(".md", false)],
            DocumentSearchMatcher.Highlight("readME.md", ["me"]));
    }
}

public sealed class DocumentTreeTests
{
    private static List<DocumentRow> Rows(params string[] paths) =>
        DocumentCatalogMerger.Merge(paths.Select(p => new DocumentCatalogEntry(p, 1)).ToList(), DocumentGitOverlay.Empty);

    private static IEnumerable<string> Lines(DocumentTree tree, params string[] expanded) =>
        tree.Flatten(new HashSet<string>(expanded, StringComparer.OrdinalIgnoreCase))
            .Select(r => $"{new string(' ', r.Depth * 2)}{r.Label}{(r.IsFolder ? $"/ ({r.DocumentCount})" : null)}");

    [Fact]
    public void Folders_come_before_files_and_only_expanded_folders_show_their_content()
    {
        var tree = DocumentTree.Build(Rows("zeta.md", "docs/b.md", "docs/a.md", "docs/deep/c.md", "Api/readme.md", "alpha.md"));

        Assert.Equal(["Api/ (1)", "docs/ (3)", "alpha.md", "zeta.md"], Lines(tree));
        Assert.Equal(
            ["Api/ (1)", "docs/ (3)", "  deep/ (1)", "    c.md", "  a.md", "  b.md", "alpha.md", "zeta.md"],
            Lines(tree, "docs", "docs/deep"));
        Assert.Equal(6, tree.DocumentCount);
    }

    [Fact]
    public void A_chain_of_folders_with_nothing_else_is_one_line()
    {
        var tree = DocumentTree.Build(Rows("src/app/docs/a.md", "src/app/docs/b.md", "src/lib/c.md"));

        Assert.Equal(["src/ (3)"], Lines(tree));
        Assert.Equal(["src/ (3)", "  app/docs/ (2)", "  lib/ (1)"], Lines(tree, "src"));
    }

    [Fact]
    public void Expanding_the_ancestors_of_a_document_makes_it_visible()
    {
        var tree = DocumentTree.Build(Rows("src/app/docs/a.md", "src/lib/c.md", "top.md"));
        var expanded = new HashSet<string>(DocumentTree.AncestorsOf("src/app/docs/a.md"), StringComparer.OrdinalIgnoreCase);

        Assert.Equal(["src", "src/app", "src/app/docs"], expanded.Order());
        Assert.Contains(tree.Flatten(expanded), r => r is { IsFolder: false, Path: "src/app/docs/a.md" });
        Assert.Empty(DocumentTree.AncestorsOf("top.md"));
    }

    [Fact]
    public void The_line_of_a_repository_is_known_also_when_it_is_joined_with_another_folder()
    {
        DocumentRepositoryRoot At(int id, string prefix) => new(id, id, prefix, prefix, HasStoredStatus: true);
        var rows = DocumentCatalogMerger.Merge(
            new[] { "api/docs/a.md", "api/b.md", "group/web/docs/c.md", "notes/d.md", "e.md" }.Select(p => new DocumentCatalogEntry(p, 1)).ToList(),
            new DocumentGitOverlay([At(1, ""), At(2, "API"), At(3, "group/web")], []));

        var lines = DocumentTree.Build(rows).Flatten(new HashSet<string>(["api"], StringComparer.OrdinalIgnoreCase));

        // The repository at the root of the Workspace is no folder in the tree.
        Assert.Equal(["api", "group/web/docs"], lines.Where(l => l.IsRepository).Select(l => l.Label));
        Assert.Equal(["docs", "b.md", "notes", "e.md"], lines.Where(l => !l.IsRepository).Select(l => l.Label));
    }

    /// <summary>Issue 600: a breadcrumb names a folder by its path, and the tree is scrolled to the line that shows it.</summary>
    [Fact]
    public void A_breadcrumb_is_every_folder_of_the_path_and_then_the_document()
    {
        Assert.Equal(
            [new DocumentCrumb("src", "src", false), new DocumentCrumb("app", "src/app", false), new DocumentCrumb("a.md", "src/app/a.md", true)],
            DocumentCrumb.Of("src/app/a.md"));
        Assert.Equal([new DocumentCrumb("top.md", "top.md", true)], DocumentCrumb.Of("top.md"));
    }

    [Fact]
    public void A_folder_is_found_on_its_own_line_or_on_the_line_it_is_joined_into()
    {
        var tree = DocumentTree.Build(Rows("src/app/docs/a.md", "src/app/docs/b.md", "src/lib/c.md", "srcx/d.md", "top.md"));
        var rows = tree.Flatten(new HashSet<string>(["src"], StringComparer.OrdinalIgnoreCase));

        // src/, app/docs/, lib/, srcx/, top.md
        Assert.Equal(0, DocumentTree.IndexOfFolder(rows, "src"));
        Assert.Equal(1, DocumentTree.IndexOfFolder(rows, "src/app"));
        Assert.Equal(1, DocumentTree.IndexOfFolder(rows, "SRC/app/docs"));
        Assert.Equal(2, DocumentTree.IndexOfFolder(rows, "src/lib"));
        Assert.Equal(3, DocumentTree.IndexOfFolder(rows, "srcx"));
        Assert.Equal(-1, DocumentTree.IndexOfFolder(rows, "sr"));
        Assert.Equal(-1, DocumentTree.IndexOfFolder(rows, "top.md"));
    }

    [Fact]
    public void A_document_is_found_only_while_its_folders_are_open()
    {
        var tree = DocumentTree.Build(Rows("docs/a.md", "docs/b.md", "top.md"));

        Assert.Equal(-1, DocumentTree.IndexOfDocument(tree.Flatten(new HashSet<string>()), "docs/b.md"));
        Assert.Equal(2, DocumentTree.IndexOfDocument(tree.Flatten(new HashSet<string>(["docs"])), "docs/b.md"));
        Assert.Equal(1, DocumentTree.IndexOfDocument(tree.Flatten(new HashSet<string>()), "top.md"));
    }

    [Fact]
    public void Folders_that_differ_only_in_case_are_one_folder()
    {
        var tree = DocumentTree.Build(Rows("Docs/a.md", "docs/b.md"));

        Assert.Single(tree.Flatten(new HashSet<string>()));
    }

    [Fact]
    public void A_very_deep_path_does_not_overflow_the_stack()
    {
        var deep = string.Join('/', Enumerable.Repeat("d", 3000)) + "/a.md";

        var tree = DocumentTree.Build(Rows(deep));

        Assert.Single(tree.Flatten(new HashSet<string>()));
    }
}

public sealed class DocumentTrailTests
{
    private static DocumentTrail<string> Trail(int capacity = 100) =>
        new(capacity, (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));

    private static string[] Entries(DocumentTrail<string> trail) => Enumerable.Range(0, trail.Count).Select(i => trail[i]).ToArray();

    [Fact]
    public void Nothing_read_means_nowhere_to_go()
    {
        var trail = Trail();

        Assert.False(trail.CanGoBack(isReading: false));
        Assert.False(trail.CanGoForward);
        Assert.Equal(-1, trail.Index);
    }

    [Fact]
    public void From_the_list_back_returns_to_the_document_that_was_being_read()
    {
        var trail = Trail();
        trail.Record("a.md", DocumentTrailStep.Push);

        // Reading the only document: nothing is before it. Back on the list (a search was typed): it is.
        Assert.False(trail.CanGoBack(isReading: true));
        Assert.True(trail.CanGoBack(isReading: false));
        Assert.Equal(0, trail.TargetIndex(-1, isReading: false));
    }

    [Fact]
    public void Back_and_forward_move_along_the_documents_read()
    {
        var trail = Trail();
        trail.Record("a.md", DocumentTrailStep.Push);
        trail.Record("b.md", DocumentTrailStep.Push);
        trail.Record("c.md", DocumentTrailStep.Push);

        var back = trail.TargetIndex(-1, isReading: true);
        trail.Record(trail[back], DocumentTrailStep.Jump, back);
        Assert.Equal("b.md", trail[trail.Index]);
        Assert.True(trail.CanGoForward);

        var forward = trail.TargetIndex(1, isReading: true);
        trail.Record(trail[forward], DocumentTrailStep.Jump, forward);
        Assert.Equal("c.md", trail[trail.Index]);
        Assert.False(trail.CanGoForward);
        Assert.Equal(["a.md", "b.md", "c.md"], Entries(trail));
    }

    [Fact]
    public void A_new_choice_after_going_back_drops_what_was_ahead()
    {
        var trail = Trail();
        trail.Record("a.md", DocumentTrailStep.Push);
        trail.Record("b.md", DocumentTrailStep.Push);
        trail.Record("a.md", DocumentTrailStep.Jump, 0);

        trail.Record("c.md", DocumentTrailStep.Push);

        Assert.Equal(["a.md", "c.md"], Entries(trail));
        Assert.Equal(1, trail.Index);
        Assert.False(trail.CanGoForward);
    }

    [Fact]
    public void Opening_the_current_document_again_or_reloading_it_is_not_a_new_step()
    {
        var trail = Trail();
        trail.Record("a.md", DocumentTrailStep.Push);
        trail.Record("A.md", DocumentTrailStep.Push);
        trail.Record("a.md#staged", DocumentTrailStep.Replace);

        Assert.Equal(["a.md#staged"], Entries(trail));
        Assert.Equal(0, trail.Index);
    }

    [Fact]
    public void A_document_that_is_gone_is_taken_out_and_the_position_stays_on_the_same_document()
    {
        var trail = Trail();
        trail.Record("a.md", DocumentTrailStep.Push);
        trail.Record("gone.md", DocumentTrailStep.Push);
        trail.Record("c.md", DocumentTrailStep.Push);

        trail.RemoveAt(1);

        Assert.Equal(["a.md", "c.md"], Entries(trail));
        Assert.Equal("c.md", trail[trail.Index]);
        Assert.Equal(0, trail.TargetIndex(-1, isReading: true));

        // The only document read is gone, seen from the list: nothing is left to go back to.
        var single = Trail();
        single.Record("gone.md", DocumentTrailStep.Push);
        single.RemoveAt(0);
        Assert.False(single.CanGoBack(isReading: false));
        Assert.False(single.CanGoForward);
    }

    [Fact]
    public void The_oldest_entry_is_dropped_at_the_capacity_and_clear_forgets_everything()
    {
        var trail = Trail(capacity: 2);
        trail.Record("a.md", DocumentTrailStep.Push);
        trail.Record("b.md", DocumentTrailStep.Push);
        trail.Record("c.md", DocumentTrailStep.Push);

        Assert.Equal(["b.md", "c.md"], Entries(trail));
        Assert.Equal(1, trail.Index);

        trail.Clear();
        Assert.Equal(0, trail.Count);
        Assert.Equal(-1, trail.Index);
    }
}

public sealed class WorkspaceDocumentsViewMemoryTests
{
    [Fact]
    public void The_last_view_of_a_workspace_is_kept_apart_from_other_workspaces()
    {
        var memory = new WorkspaceDocumentsViewMemory();
        var context = new WorkspaceFeatureContextId(7);
        Assert.Null(memory.Get(1));

        memory.Set(1, new WorkspaceDocumentsViewMemory.View(context, "docs/a.md", false, "design", new HashSet<string> { "M" }));
        memory.Set(1, new WorkspaceDocumentsViewMemory.View(context, "docs/b.md", true, "plan", new HashSet<string>()));

        var view = memory.Get(1);
        Assert.NotNull(view);
        Assert.Equal(("docs/b.md", true, "plan"), (view.DocumentPath, view.Staged, view.Query));
        Assert.Equal(context, view.ContextId);
        Assert.Null(memory.Get(2));
    }
}

public sealed class DocumentOutlineTests
{
    [Fact]
    public void Reads_the_headings_that_carry_an_id_in_document_order()
    {
        const string html = """
            <h1 id="title">The <em>Title</em> &amp; more</h1>
            <p>text</p>
            <h2 class="x" id="setup">Setup</h2>
            <h3>No id here</h3>
            <h3 id="deep"><ins>Added</ins> <del>Old</del> part</h3>
            """;

        var outline = DocumentOutline.Extract(html);

        Assert.Equal(
            [new DocumentHeading(1, "title", "The Title & more"), new DocumentHeading(2, "setup", "Setup"), new DocumentHeading(3, "deep", "Added Old part")],
            outline);
    }

    [Fact]
    public void An_empty_document_has_no_outline_and_no_length()
    {
        Assert.Empty(DocumentOutline.Extract(null));
        Assert.Empty(DocumentOutline.Extract("<p>no headings</p>"));
        Assert.Null(DocumentOutline.Measure(" \n "));
    }

    [Fact]
    public void Counts_words_and_never_reports_zero_minutes()
    {
        var shortText = DocumentOutline.Measure("# Title\n\nIt's a well-known fact.");
        Assert.Equal(new DocumentReadingStats(5, 1), shortText);

        var longText = DocumentOutline.Measure(string.Join(' ', Enumerable.Repeat("word", 2200)));
        Assert.Equal(new DocumentReadingStats(2200, 10), longText);
    }
}

public sealed class DocumentTimeTextTests
{
    private static readonly ManualClock Clock = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));

    private static long Ago(TimeSpan age) => Clock.GetUtcNow().Subtract(age).UtcTicks;

    [Fact]
    public void Recent_times_are_relative()
    {
        Assert.Equal("just now", DocumentTimeText.Relative(Ago(TimeSpan.FromSeconds(20)), Clock));
        Assert.Equal("5 min ago", DocumentTimeText.Relative(Ago(TimeSpan.FromMinutes(5)), Clock));
        Assert.Equal("3 h ago", DocumentTimeText.Relative(Ago(TimeSpan.FromHours(3)), Clock));
        Assert.Equal("6 days ago", DocumentTimeText.Relative(Ago(TimeSpan.FromDays(6)), Clock));
    }

    [Fact]
    public void Older_times_are_dates_and_a_broken_value_is_a_dash()
    {
        Assert.Equal("Oct 4", DocumentTimeText.Relative(new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero).UtcTicks, Clock));
        Assert.Equal("Mar 9, 2024", DocumentTimeText.Relative(new DateTimeOffset(2024, 3, 9, 12, 0, 0, TimeSpan.Zero).UtcTicks, Clock));
        Assert.Equal("-", DocumentTimeText.Relative(-1, Clock));
        Assert.Equal("Unknown", DocumentTimeText.Exact(long.MaxValue, Clock));
    }
}

public sealed class WorkspaceDocumentsOperationsTests
{
    private static readonly WorkspaceFeatureContextId Context = new(7);

    private sealed class PathResolver(string contextRoot, Dictionary<int, string>? repositoryPaths = null) : IWorkspaceContextPathResolver
    {
        public Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            Task.FromResult(contextRoot);

        public Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
            Task.FromResult(repositoryPaths![workspaceRepositoryId]);

        public Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkerWorkspaceArgs(@"C:\ws-root", "ws", "ws-repo"));
    }

    private static WorkspaceDocumentsOperations Operations(
        FakeWorkerBridge bridge, IDbContextFactory<Data.AppDbContext>? factory = null, IWorkspaceContextPathResolver? resolver = null,
        IWorkspaceOperationLock? operationLock = null) =>
        new(bridge, resolver ?? new PathResolver(@"C:\ws-root\ws"), factory!, null!, null!, operationLock ?? NewLock(), NullLogger<WorkspaceDocumentsOperations>.Instance);

    private static OperationCoordinator NewLock() =>
        TestCoordinator.Over(new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance));

    [Fact]
    public async Task A_removal_waits_for_the_scan_that_writes_into_the_Feature_and_then_no_scan_starts()
    {
        var operationLock = NewLock();
        var bridge = new FakeWorkerBridge();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.RespondAsync(WorkerHubMethods.ReconcileDocumentCatalog, async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return new WorkerCommandResponse(true, new { outcome = "success", documentCount = 1 }, null);
        });
        var operations = Operations(bridge, operationLock: operationLock);
        var scan = operations.ScanAsync(Context, CancellationToken.None);
        await entered.Task;

        Assert.True(operationLock.TryBeginClosing(Context, workspaceId: 1, out var closing));
        Assert.Equal(["Scanning documents"], closing.WaitsFor);
        Assert.False(closing.WhenQuiet.IsCompleted);

        var refused = await operations.ScanAsync(Context, CancellationToken.None);
        Assert.Equal((DocumentStates.RemovalInProgress, "This Feature is being removed."), (refused.Outcome, refused.Message));
        Assert.Single(bridge.Calls);

        release.SetResult();
        Assert.Equal("success", (await scan).Outcome);
        await closing.WhenQuiet;
    }

    private static WorkerCommandResponse Page(long generation, string? nextAfter, params string[] paths) =>
        new(true, new
        {
            state = "ready",
            rows = paths.Select(p => new { p, t = 5L }).ToArray(),
            nextAfter,
            generation,
            lastFullScanUtcTicks = 123L,
            lastScanWasPartial = false,
        }, null);

    private static string? After(object args) => (string?)args.GetType().GetProperty("after")!.GetValue(args);

    [Fact]
    public async Task The_catalog_is_read_page_by_page_until_the_worker_names_no_next_page()
    {
        var bridge = new FakeWorkerBridge();
        bridge.Respond(WorkerHubMethods.ReadDocumentCatalog, args => After(args) switch
        {
            null => Page(1, "b.md", "a.md", "b.md"),
            "b.md" => Page(1, null, "c.md"),
            var other => throw new InvalidOperationException($"Unexpected cursor {other}"),
        });

        var snapshot = await Operations(bridge).ReadCatalogAsync(Context, CancellationToken.None);

        Assert.True(snapshot.IsReady);
        Assert.Equal(["a.md", "b.md", "c.md"], snapshot.Entries.Select(e => e.RelativePath));
        Assert.Equal(123, snapshot.LastFullScanUtcTicks);
        // Every send carries the Workspace repository name (WorkerSendSiteGuardTests holds the source to this).
        Assert.All(bridge.Calls, call =>
            Assert.Equal("ws-repo", call.Args.GetType().GetProperty("workspaceRepositoryName")!.GetValue(call.Args)));
    }

    [Fact]
    public async Task A_write_between_two_pages_starts_the_read_over()
    {
        var bridge = new FakeWorkerBridge();
        var firstPages = 0;
        bridge.Respond(WorkerHubMethods.ReadDocumentCatalog, args =>
        {
            if (After(args) is null)
                return ++firstPages == 1 ? Page(1, "a.md", "a.md") : Page(2, "a.md", "a.md");
            // The second page of the first attempt already belongs to the next generation.
            return Page(2, null, "b.md");
        });

        var snapshot = await Operations(bridge).ReadCatalogAsync(Context, CancellationToken.None);

        Assert.True(snapshot.IsReady);
        Assert.Equal(["a.md", "b.md"], snapshot.Entries.Select(e => e.RelativePath));
        Assert.Equal(2, firstPages);
    }

    [Fact]
    public async Task A_catalog_that_never_stops_changing_is_reported_as_busy()
    {
        var bridge = new FakeWorkerBridge();
        long generation = 0;
        bridge.Respond(WorkerHubMethods.ReadDocumentCatalog, _ => Page(++generation, "a.md", "a.md"));

        var snapshot = await Operations(bridge).ReadCatalogAsync(Context, CancellationToken.None);

        Assert.Equal(DocumentStates.Busy, snapshot.State);
        Assert.Empty(snapshot.Entries);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("conflict")]
    [InlineData("rootMissing")]
    [InlineData("removalInProgress")]
    public async Task A_state_of_the_worker_is_passed_on_with_its_message(string state)
    {
        var bridge = new FakeWorkerBridge();
        bridge.Respond(WorkerHubMethods.ReadDocumentCatalog, new { state, message = "why" });

        var snapshot = await Operations(bridge).ReadCatalogAsync(Context, CancellationToken.None);

        Assert.Equal(state, snapshot.State);
        Assert.Equal("why", snapshot.Message);
        Assert.False(snapshot.IsReady);
    }

    [Fact]
    public async Task Without_a_worker_nothing_is_sent()
    {
        var bridge = new FakeWorkerBridge { IsWorkerConnected = false };
        var operations = Operations(bridge);

        Assert.Equal(DocumentStates.Unavailable, (await operations.ReadCatalogAsync(Context, CancellationToken.None)).State);
        Assert.Equal(DocumentStates.Unavailable, (await operations.ScanAsync(Context, CancellationToken.None)).Outcome);
        Assert.Equal(DocumentStates.Unavailable, (await operations.ReadFileAsync(Context, "a.md", false, CancellationToken.None)).State);
        Assert.Empty(bridge.Calls);
    }

    [Fact]
    public async Task A_scan_result_is_mapped_and_a_partial_one_is_published_but_not_complete()
    {
        var bridge = new FakeWorkerBridge();
        bridge.Respond(WorkerHubMethods.ReconcileDocumentCatalog, new
        {
            outcome = "partial",
            message = "1 folder(s) could not be read",
            documentCount = 12,
            added = 2,
            updated = 1,
            removed = 3,
            rebuilt = false,
            inaccessiblePrefixes = new[] { "locked/" },
            inaccessibleCount = 1,
            durationMilliseconds = 40L,
        });

        var result = await Operations(bridge).ScanAsync(Context, CancellationToken.None);

        Assert.True(result.Published);
        Assert.False(result.IsComplete);
        Assert.Equal((12, 2, 1, 3), (result.DocumentCount, result.Added, result.Updated, result.Removed));
        Assert.Equal(["locked/"], result.InaccessiblePrefixes);
    }

    [Fact]
    public async Task A_failed_command_is_a_failed_scan_not_an_empty_success()
    {
        var bridge = new FakeWorkerBridge();
        bridge.Respond(WorkerHubMethods.ReconcileDocumentCatalog, null, success: false, error: "boom");

        var result = await Operations(bridge).ScanAsync(Context, CancellationToken.None);

        Assert.Equal(DocumentStates.Failed, result.Outcome);
        Assert.Equal("boom", result.Message);
        Assert.False(result.Published);
    }

    [Fact]
    public async Task An_image_comes_back_as_bytes_and_a_missing_file_as_missing()
    {
        var bridge = new FakeWorkerBridge();
        byte[] png = [0x89, 0x50, 0x4E, 0x47];
        bridge.Respond(WorkerHubMethods.ReadDocumentFile, args =>
            (string)args.GetType().GetProperty("relativePath")!.GetValue(args)! == "img/logo.png"
                ? new WorkerCommandResponse(true, new { state = "ok", contentBase64 = Convert.ToBase64String(png), contentType = "image/png" }, null)
                : new WorkerCommandResponse(true, new { state = "missing", message = "gone.md no longer exists." }, null));
        var operations = Operations(bridge);

        var image = await operations.ReadFileAsync(Context, "img/logo.png", asImage: true, CancellationToken.None);
        var gone = await operations.ReadFileAsync(Context, "gone.md", asImage: false, CancellationToken.None);

        Assert.True(image.IsOk);
        Assert.Equal(png, image.Bytes);
        Assert.Equal("image/png", image.ContentType);
        Assert.True(gone.IsMissing);
        Assert.False(gone.IsOk);
    }

    [Theory]
    [InlineData(@"C:\root\ws", @"C:\root\ws", "")]
    [InlineData(@"C:\root\ws", @"C:\root\ws\Api", "Api")]
    [InlineData(@"C:\root\ws", @"c:\ROOT\ws\libs\Core", "libs/Core")]
    [InlineData(@"C:\root\ws", @"C:\root\ws-other\Api", null)]
    [InlineData(@"C:\root\ws", @"D:\elsewhere\Api", null)]
    [InlineData("/home/u/ws", "/home/u/ws/Api", "Api")]
    [InlineData("/home/u/ws", "/home/u/WS/Api", null)]
    [InlineData("/home/u/ws", "/home/u/wsx", null)]
    public void A_repository_folder_is_mapped_relative_to_the_context_root(string root, string path, string? expected) =>
        Assert.Equal(expected, WorkspaceDocumentsOperations.TryGetRelativePrefix(root, path));

    [Fact]
    public async Task The_overlay_holds_only_markdown_changes_of_the_context_and_knows_which_repositories_were_scanned()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, new FakeHubContext<WorkspaceSyncHub>());
        var scannedAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567);
        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = new GitChangeSnapshot
            {
                Version = 1,
                BranchName = "main",
                HeadCommit = "abc123",
                ScannedAt = scannedAt,
                Changes =
                [
                    new GitChangeEntry { Path = "docs/design.md", WorktreeChange = GitChangeKind.Modified },
                    new GitChangeEntry { Path = "docs/RULES.MDC", IndexChange = GitChangeKind.Added },
                    new GitChangeEntry { Path = "src/Program.cs", WorktreeChange = GitChangeKind.Modified },
                    new GitChangeEntry { Path = "docs/mdnotes.txt", WorktreeChange = GitChangeKind.Untracked },
                ],
            },
        }, CancellationToken.None);

        int contextId;
        await using (var db = factory.CreateDbContext())
        {
            contextId = await db.WorkspaceGitContextRepositoryStatuses.Select(s => s.WorkspaceFeatureContextId).SingleAsync();
        }

        var resolver = new PathResolver(@"C:\gm-test-root\test-workspace", new() { [ctx.WorkspaceRepositoryId] = @"C:\gm-test-root\test-workspace\graymoon-api" });
        var operations = Operations(new FakeWorkerBridge(), factory, resolver);

        var overlay = await operations.GetGitOverlayAsync(ctx.WorkspaceId, new WorkspaceFeatureContextId(contextId), CancellationToken.None);

        var repository = Assert.Single(overlay.Repositories);
        Assert.Equal("graymoon-api", repository.RelativePrefix);
        Assert.True(repository.HasStoredStatus);
        Assert.Equal(["docs/RULES.MDC", "docs/design.md"], overlay.Changes.Select(c => c.RepositoryPath).Order(StringComparer.Ordinal));
        // The Worker's time of the status, to the tick: it is compared with the start of a document scan.
        Assert.Equal(scannedAt.UtcTicks, overlay.NewestStatusUtcTicks);

        // Another context of the same Workspace has no stored status: its files are "unknown", and it sees no change.
        WorkspaceFeatureContextId feature;
        await using (var db = factory.CreateDbContext())
        {
            feature = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, "other");
            await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, feature, ctx.WorkspaceRepositoryId, @"C:\gm-test-root\test-workspace\graymoon-api");
        }

        var other = await operations.GetGitOverlayAsync(ctx.WorkspaceId, feature, CancellationToken.None);
        Assert.False(Assert.Single(other.Repositories).HasStoredStatus);
        Assert.Empty(other.Changes);
        Assert.Null(other.NewestStatusUtcTicks);

        // A first read that failed is no status either.
        await using (var db = factory.CreateDbContext())
        {
            db.WorkspaceGitContextRepositoryStatuses.Add(new GrayMoon.App.Models.WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, LastErrorCode = "NoAnswer", LastErrorVersion = 1,
            });
            await db.SaveChangesAsync();
        }

        other = await operations.GetGitOverlayAsync(ctx.WorkspaceId, feature, CancellationToken.None);
        Assert.False(Assert.Single(other.Repositories).HasStoredStatus);
        Assert.Null(other.NewestStatusUtcTicks);
    }

    [Fact]
    public async Task A_repository_outside_the_context_root_is_not_part_of_the_overlay()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        var resolver = new PathResolver(@"C:\gm-test-root\test-workspace", new() { [ctx.WorkspaceRepositoryId] = @"D:\external\graymoon-api" });
        WorkspaceFeatureContextId feature;
        await using (var db = factory.CreateDbContext())
        {
            feature = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, "outside");
            await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, feature, ctx.WorkspaceRepositoryId, @"D:\external\graymoon-api");
        }

        var overlay = await Operations(new FakeWorkerBridge(), factory, resolver)
            .GetGitOverlayAsync(ctx.WorkspaceId, feature, CancellationToken.None);

        Assert.Empty(overlay.Repositories);
        Assert.Empty(overlay.Changes);
    }
}

public sealed class MarkdownImageEmbedderFileSourceTests
{
    [Fact]
    public async Task A_local_image_is_asked_for_by_its_path_relative_to_the_document_root()
    {
        var asked = new List<string>();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var embedder = new MarkdownImageEmbedder(
            null!, null!, NullLogger<MarkdownImageEmbedder>.Instance, Microsoft.Extensions.Options.Options.Create(new GrayMoon.App.Models.WorkspaceOptions()));

        var html = await embedder.EmbedAsync(
            """<p><img src="../img/logo.png" alt="logo"> <img src="missing.png" alt="none"></p>""",
            "docs/guide/intro.md",
            (path, _) =>
            {
                asked.Add(path);
                return Task.FromResult(path == "missing.png" || path.EndsWith("/missing.png", StringComparison.Ordinal)
                    ? null
                    : new MarkdownLocalImage(png, "image/png"));
            });

        Assert.Equal(["docs/guide/missing.png", "docs/img/logo.png"], asked.Order(StringComparer.Ordinal));
        Assert.Equal(1, html.Split("data:image/png;base64,").Length - 1);
    }
}
