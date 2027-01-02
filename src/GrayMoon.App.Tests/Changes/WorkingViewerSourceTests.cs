using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Activity.Rig;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What the viewer gets for a file at Now. Over the real stores and a database, with a Worker that answers from two tables of texts.</summary>
public sealed class WorkingViewerSourceTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private Rig _rig = default!;
    private AsyncServiceScope _scope;
    private readonly List<(GitDiffComparison Comparison, string Path, string? OriginalPath)> _asked = [];

    /// <summary>What the last commit and the folder have. The index has "index of" and the path.</summary>
    private readonly Dictionary<string, string> _head = [];
    private readonly Dictionary<string, string> _folder = [];

    private readonly Dictionary<string, string> _index = [];
    private readonly Dictionary<string, GitDiffDocument> _special = [];

    private WorkingViewerSource Source(WorkspaceFeatureContextId? context = null) =>
        new(_rig.Ctx.WorkspaceId, context ?? _rig.Workspace, ActivatorUtilities.CreateInstance<WorkingFileReader>(
            _scope.ServiceProvider, new MarkdownProseDiffService(), ActivatorUtilities.CreateInstance<MarkdownImageEmbedder>(_scope.ServiceProvider, new NoInternet())));

    public async ValueTask InitializeAsync()
    {
        _rig = await CreateAsync();
        _scope = _rig.Ctx.CreateScope();
        _rig.Ctx.WorkerBridge.Respond("GetGitFileDiff", args =>
        {
            var json = JsonSerializer.SerializeToElement(args);
            var (path, from, comparison) = (json.GetProperty("path").GetString()!, json.GetProperty("originalPath").GetString(), (GitDiffComparison)json.GetProperty("comparison").GetInt32());
            _asked.Add((comparison, path, from));
            return new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(new { success = true, diff = Diff(path, from, comparison) }, Web), null);
        });
        _rig.Ctx.WorkerBridge.Respond("GetFileContents", _ => new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(new { contentBase64 = Convert.ToBase64String(FakeHistory.Png), contentType = "image/png" }, Web), null));
    }

    private GitDiffDocument Diff(string path, string? from, GitDiffComparison comparison)
    {
        if (_special.TryGetValue(path, out var special))
            return special;
        var (before, after) = comparison switch
        {
            GitDiffComparison.Staged => (_head.GetValueOrDefault(from ?? path), _index.GetValueOrDefault(path, $"index of {path}")),
            GitDiffComparison.Unstaged => ($"index of {path}", _folder.GetValueOrDefault(path)),
            _ => (_head.GetValueOrDefault(from ?? path), _folder.GetValueOrDefault(path)),
        };
        return before is null && after is null
            ? new() { Path = path, Comparison = comparison, State = GitDiffContentState.Error, ErrorMessage = "Neither.", ErrorCode = GitRevisionErrorCodes.FileMissing }
            : new()
            {
                Path = path, OriginalPath = from, Comparison = comparison, OriginalContent = before ?? "", ModifiedContent = after ?? "",
                State = before is null ? GitDiffContentState.NewFile : after is null ? GitDiffContentState.DeletedFile : GitDiffContentState.Normal,
                Note = before?.Replace("\r", "") == after?.Replace("\r", "") ? GitDiffDocument.SameTextNote : null,
            };
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _rig.DisposeAsync();
    }

    private static GitChangeEntry Entry(string path, GitChangeKind index, GitChangeKind worktree, string? from = null, bool isConflicted = false) =>
        new() { Path = path, OriginalPath = from, IndexChange = index, WorktreeChange = worktree, IsConflicted = isConflicted };

    private sealed class NoInternet : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("These documents have images of the folder only.");
    }

    private long _version;

    private Task ScanAsync(string? head, params GitChangeEntry[] entries) => _rig.StoreAsync(_rig.Workspace, ++_version, head, entries);

    private ViewerFile File(string path, bool isStaged = false) => new(_rig.Ctx.RepositoryId, path, null, isStaged, Sha: null);

    private async Task<ViewerDocument> OpenAsync(string path, bool isStaged = false)
    {
        var answer = await Source().OpenAsync(File(path, isStaged), isRetry: false, CancellationToken.None);
        Assert.True(answer.Value is not null, $"{answer.Outcome}: {answer.Error}");
        return answer.Value;
    }

    private static (string?, string?) Texts(ViewerDocument document) => (document.Diff.OriginalContent, document.Diff.ModifiedContent);
    private static (string, string) Labels(ViewerDocument document) => (document.BeforeLabel, document.AfterLabel);

    /// <summary>The index has three texts of such a file and none of its own, so one that is compared with it looks like a new file.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_in_conflict_is_compared_with_the_last_commit_and_says_so(bool isStaged)
    {
        (_head["a.cs"], _folder["a.cs"]) = ("ours", "<<<<<<< ours");
        await ScanAsync(Sha("head"), Entry("a.cs", GitChangeKind.Unmerged, GitChangeKind.Unmerged, isConflicted: true));

        var document = await OpenAsync("a.cs", isStaged);

        Assert.Equal(("ours", "<<<<<<< ours"), Texts(document));
        Assert.Equal(("(HEAD)", "(Working Tree)"), Labels(document));
        Assert.Equal(GitDiffContentState.Normal, document.Diff.State);
        Assert.StartsWith("In conflict.", document.Note);
        Assert.Equal((null, Sha("head"), false), (document.Label, document.ReadAt, document.File.IsStagedSide));
        Assert.Equal([(GitDiffComparison.WorkingTree, "a.cs", null)], _asked);
    }

    /// <summary>F-12: the open side stays as long as the file has it, and then the viewer shows the one that it has.</summary>
    [Theory]
    [InlineData(GitChangeKind.Modified, GitChangeKind.Modified, true, true)]
    [InlineData(GitChangeKind.Modified, GitChangeKind.Modified, false, false)]
    [InlineData(GitChangeKind.Modified, GitChangeKind.None, false, true)]
    [InlineData(GitChangeKind.Modified, GitChangeKind.None, true, true)]
    [InlineData(GitChangeKind.None, GitChangeKind.Modified, true, false)]
    [InlineData(GitChangeKind.None, GitChangeKind.Untracked, true, false)]
    public async Task The_side_is_the_one_that_was_open_as_long_as_it_exists(GitChangeKind index, GitChangeKind worktree, bool wasStaged, bool isStaged)
    {
        (_head["a.cs"], _folder["a.cs"]) = ("old", "new");
        await ScanAsync(Sha("head"), Entry("a.cs", index, worktree));

        var document = await OpenAsync("a.cs", wasStaged);

        Assert.Equal(isStaged, document.File.IsStagedSide);
        Assert.Equal(isStaged ? ("old", "index of a.cs") : ("index of a.cs", "new"), Texts(document));
        Assert.Equal(isStaged ? ("(HEAD)", "(Index)") : ("(Index)", "(Working Tree)"), Labels(document));
        Assert.Equal((null, Sha("head"), false), (document.Label, document.ReadAt, document.IsIsolated));
    }

    [Fact]
    public async Task A_file_that_was_renamed_is_shown_under_its_new_path_and_compared_with_the_old_one()
    {
        _head["old.cs"] = "text";
        await ScanAsync(Sha("head"), Entry("new.cs", GitChangeKind.Renamed, GitChangeKind.None, from: "old.cs"));

        var document = await OpenAsync("old.cs");

        Assert.Equal(("new.cs", "old.cs", true), (document.File.Path, document.File.OriginalPath, document.File.IsStagedSide));
        Assert.Equal("text", document.Diff.OriginalContent);
        Assert.Null(await Source().FindNewsAsync(File("old.cs"), Sha("head"), CancellationToken.None));

        // And when there is another file under the old path, that one is meant.
        _folder["old.cs"] = "another";
        await ScanAsync(Sha("head"), Entry("new.cs", GitChangeKind.Renamed, GitChangeKind.None, from: "old.cs"), Entry("old.cs", GitChangeKind.None, GitChangeKind.Untracked));
        Assert.Equal("another", (await OpenAsync("old.cs")).Diff.ModifiedContent);
    }

    [Fact]
    public async Task A_file_without_changes_is_the_text_of_the_folder_on_both_sides()
    {
        (_head["same.cs"], _folder["same.cs"]) = ("text\n", "text\n");
        (_head["lines.cs"], _folder["lines.cs"]) = ("text\n", "text\r\n"); // git does not count this
        await ScanAsync(Sha("head"), Entry("a.cs", GitChangeKind.None, GitChangeKind.Modified));

        foreach (var path in new[] { "same.cs", "lines.cs" })
        {
            var document = await OpenAsync(path);
            Assert.Equal((_folder[path], _folder[path]), Texts(document));
            Assert.Equal(("not changed here", GitDiffContentState.Normal, null, null), (document.Label, document.Diff.State, document.ReadAt, document.Note));
        }
    }

    /// <summary>Saved a moment ago, and the scan that will find it is on its way. And one that git ignores.</summary>
    [Fact]
    public async Task A_change_that_no_scan_found_yet_is_shown_and_not_denied()
    {
        (_head["a.cs"], _folder["a.cs"]) = ("old", "new");
        _folder["new.cs"] = "new";
        await ScanAsync(Sha("head"));

        foreach (var (path, before) in new[] { ("a.cs", "old"), ("new.cs", "") })
        {
            var document = await OpenAsync(path);
            Assert.Equal((before, "new"), Texts(document));
            // No commit at which it was read: the scan that does not know it yet would call it gone.
            Assert.Equal((null, "(HEAD)", null), (document.Label, document.BeforeLabel, document.ReadAt));
        }
    }

    [Theory]
    [InlineData(GitDiffContentState.Binary, 5L, 5L, "no changes known")]
    [InlineData(GitDiffContentState.TooLarge, 5L, 6L, "no changes known")]
    [InlineData(GitDiffContentState.Binary, null, 5L, null)]
    [InlineData(GitDiffContentState.Normal, 5L, 5L, "no changes known")] // a pointer of Git LFS
    public async Task Where_the_texts_cannot_be_compared_only_what_the_scan_knows_is_said(GitDiffContentState state, long? before, long? after, string? label)
    {
        _special["a.bin"] = new()
        {
            Path = "a.bin", Comparison = GitDiffComparison.WorkingTree, State = state, OriginalSizeBytes = before, ModifiedSizeBytes = after,
            OriginalContent = state == GitDiffContentState.Normal ? "version https://git-lfs.github.com/spec/v1" : null, ModifiedContent = state == GitDiffContentState.Normal ? "text" : null,
        };
        await ScanAsync(Sha("head"));
        Assert.Equal(label, (await OpenAsync("a.bin")).Label);
    }

    [Fact]
    public async Task A_link_of_the_side_before_is_named_from_where_the_file_was()
    {
        (_head["old/a.md"], _folder["new/a.md"]) = ("[gone](b.md)\n\nsame [both](c.md)", "same [both](c.md)");
        foreach (var path in new[] { "old/b.md", "new/b.md", "new/c.md" })
            (_head[path], _folder[path]) = (path, path);
        _index["new/a.md"] = _folder["new/a.md"];
        await ScanAsync(Sha("head"), Entry("new/a.md", GitChangeKind.Renamed, GitChangeKind.None, from: "old/a.md"));
        var document = await OpenAsync("new/a.md");

        var html = (await document.RenderAsync(MarkdownProsePreviewMode.Changes, CancellationToken.None)).Value!.Html!;
        var links = System.Text.RegularExpressions.Regex.Matches(html, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        var opened = new List<string>();
        foreach (var link in links)
            opened.Add((await document.FollowLinkAsync(link, MarkdownProsePreviewMode.Changes, CancellationToken.None)).Value!.Document!.File.Path);

        Assert.Equal(["old/b.md", "new/c.md"], opened);
        Assert.Equal("old/b.md", (await document.FollowLinkAsync("b.md", MarkdownProsePreviewMode.Before, CancellationToken.None)).Value!.Document!.File.Path);
    }

    [Fact]
    public async Task An_image_of_the_side_before_is_read_from_where_the_file_was()
    {
        _head["old/a.md"] = "![gone](img/gone.png?raw=1)\n\n![out](../../out.png)\n\n![web](https://example.com/web.png)\n\nsame ![both](both.png)";
        _index["new/deep/a.md"] = "same ![both](both.png)";
        await ScanAsync(Sha("head"), Entry("new/deep/a.md", GitChangeKind.Renamed, GitChangeKind.None, from: "old/a.md"));
        var read = new List<string>();
        _rig.Ctx.WorkerBridge.Respond("GetFileContents", args =>
        {
            lock (read)
                read.Add(JsonSerializer.SerializeToElement(args).GetProperty("filePath").GetString()!);
            return new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(new { contentBase64 = Convert.ToBase64String(FakeHistory.Png), contentType = "image/png" }, Web), null);
        });
        var document = await OpenAsync("new/deep/a.md", isStaged: true);

        var html = (await document.RenderAsync(MarkdownProsePreviewMode.Changes, CancellationToken.None)).Value!.Html!;

        // One that was outside the repository is not another one that is inside it from here.
        Assert.Equal(["new/deep/both.png", "old/img/gone.png"], read.Order(StringComparer.Ordinal));
        Assert.Equal(2, html.Split("src=\"data:image/png").Length - 1);
        Assert.Contains("alt=\"out\"", html);
        Assert.Contains(">web</span>", html);

        read.Clear();
        await document.RenderAsync(MarkdownProsePreviewMode.Before, CancellationToken.None);
        Assert.Equal(["old/both.png", "old/img/gone.png"], read.Order(StringComparer.Ordinal));
    }

    /// <summary>The index has it under the new path, so nothing on the other side of a later edit has the old one.</summary>
    [Fact]
    public async Task The_unstaged_side_of_a_renamed_file_has_one_path()
    {
        _folder["new/a.md"] = "edited";
        await ScanAsync(Sha("head"), Entry("new/a.md", GitChangeKind.Renamed, GitChangeKind.Modified, from: "old/a.md"));
        Assert.Equal(new ViewerFile(_rig.Ctx.RepositoryId, "new/a.md", null, false, null), (await OpenAsync("new/a.md")).File);
        Assert.Equal("old/a.md", (await OpenAsync("new/a.md", isStaged: true)).File.OriginalPath);
    }

    /// <summary>Nothing says "not changed" of a file that nobody looked at.</summary>
    [Fact]
    public async Task Without_a_scan_the_folder_says_whether_the_file_has_changes()
    {
        (_head["a.cs"], _folder["a.cs"]) = ("old", "new");
        (_head["same.cs"], _folder["same.cs"]) = ("text", "text");

        Assert.Equal((null, ""), ((await OpenAsync("a.cs")).Label, (await OpenAsync("a.cs")).ReadAt));
        Assert.Equal(("old", "new"), Texts(await OpenAsync("a.cs")));
        Assert.Equal("not changed here", (await OpenAsync("same.cs")).Label);

        // A scan that failed is no better, and a file that was just deleted is not known to it yet.
        await ScanAsync(Sha("head"));
        await _rig.FailAsync(_rig.Workspace, ++_version, "Broken");
        Assert.Null((await OpenAsync("a.cs")).Label);
        Assert.Equal(new ViewerNews("", ViewerNewsKind.NotKnownYet, IsKnown: false), await Source().FindNewsAsync(File("a.cs"), Sha("head"), CancellationToken.None));
        await ScanAsync(Sha("head"));
        _head["gone.cs"] = "text";
        Assert.Equal((null, GitDiffContentState.DeletedFile), (await OpenAsync("gone.cs")) is var gone ? (gone.Label, gone.Diff.State) : default);
    }

    /// <summary>The list is not given then, and a file of it opens all the same.</summary>
    [Fact]
    public async Task A_file_of_a_list_that_is_too_long_has_its_side()
    {
        _folder["7.cs"] = "new";
        await ScanAsync(Sha("head"), [.. Enumerable.Range(0, PendingFiles.MostPerRepository + 1).Select(i => Entry($"{i}.cs", GitChangeKind.None, GitChangeKind.Modified))]);

        Assert.Equal(("index of 7.cs", "new"), Texts(await OpenAsync("7.cs")));
    }

    [Fact]
    public async Task A_file_that_is_not_there_and_a_read_that_failed_are_two_answers()
    {
        await ScanAsync(Sha("head"), Entry("a.cs", GitChangeKind.None, GitChangeKind.Modified));
        Task<ViewerAnswer<ViewerDocument>> AskAsync(string path) => Source().OpenAsync(File(path), isRetry: false, CancellationToken.None);

        Assert.Equal((HistoricalOutcome.FileMissing, "Not in the folder"), (await AskAsync("no.cs")) is var missing ? (missing.Outcome, missing.Error) : default);

        _rig.Ctx.WorkerBridge.Respond("GetGitFileDiff", _ => new WorkerCommandResponse(true,
            JsonSerializer.SerializeToElement(new { success = true, diff = new GitDiffDocument { Path = "a.cs", Comparison = GitDiffComparison.Unstaged, State = GitDiffContentState.Error, ErrorMessage = "Git could not read the change." } }, Web), null));
        Assert.Equal((HistoricalOutcome.Failed, "Git could not read the change."), (await AskAsync("a.cs")) is var failed ? (failed.Outcome, failed.Error) : default);

        _rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        Assert.Equal(HistoricalOutcome.WorkerUnavailable, (await AskAsync("a.cs")).Outcome);
        Assert.Equal(HistoricalOutcome.WorkerUnavailable, (await AskAsync("no.cs")).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await Source(new(9999)).OpenAsync(File("a.cs"), isRetry: false, CancellationToken.None)).Outcome);
    }

    /// <summary>F-6 and F-7.</summary>
    [Fact]
    public async Task The_news_say_what_became_of_the_changes()
    {
        _rig.WorkspaceCheckout.Excluded = [Sha("base")];
        _rig.WorkspaceCheckout.Commits =
        [
            Commit("three", "two") with { Files = [File2("other.cs")] },
            Commit("two", "one") with { Files = [File2("a.cs"), new() { Kind = GitChangeKind.Renamed, Path = "new.cs", OriginalPath = "old.cs" }] }, Commit("one", "base"),
        ];
        await _rig.OpenAsync(_rig.Workspace);
        await ScanAsync(Sha("three"), Entry("again.cs", GitChangeKind.None, GitChangeKind.Modified));
        Task<ViewerNews?> NewsAsync(string path, string? readAt) => Source().FindNewsAsync(File(path), readAt, CancellationToken.None);

        Assert.Equal(new ViewerNews("This file was committed", ViewerNewsKind.Committed, Sha("two"), "a.cs"), await NewsAsync("a.cs", Sha("one")));
        Assert.Equal(new ViewerNews("This file was committed", ViewerNewsKind.Committed, Sha("two"), "new.cs"), await NewsAsync("old.cs", Sha("one")));
        // The commits since did not touch it, so its changes went in another way.
        Assert.Equal(new ViewerNews("No uncommitted changes any more", ViewerNewsKind.NoChanges), await NewsAsync("a.cs", Sha("two")));
        Assert.Equal(ViewerNewsKind.NoChanges, (await NewsAsync("a.cs", Sha("three")))!.Kind);
        // It still has them, and a text that was no change has no news.
        Assert.Null(await NewsAsync("again.cs", Sha("one")));
        Assert.Null(await NewsAsync("a.cs", null));

        await ScanAsync(Sha("three"), Entry("a.cs", GitChangeKind.None, GitChangeKind.Modified));
        (_head["a.cs"], _folder["a.cs"]) = ("text", "newer");
        Assert.Equal(new ViewerNews("This file was committed, and it has new changes", ViewerNewsKind.Committed, Sha("two"), "a.cs"), await NewsAsync("a.cs", Sha("one")));
        // A scan that ran during the commit has the change, and the folder has nothing new.
        (_head["a.cs"], _folder["a.cs"]) = ("text", "text");
        Assert.Equal(new ViewerNews("This file was committed", ViewerNewsKind.Committed, Sha("two"), "a.cs"), await NewsAsync("a.cs", Sha("one")));
        // Without an answer of the Worker nothing says that the folder has more than the commit.
        _special["a.cs"] = new() { Path = "a.cs", Comparison = GitDiffComparison.WorkingTree, State = GitDiffContentState.Error, ErrorMessage = "in use" };
        Assert.Equal("This file was committed", (await NewsAsync("a.cs", Sha("one")))!.Text);
        _rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        Assert.Equal("This file was committed", (await NewsAsync("a.cs", Sha("one")))!.Text);
        _rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        _special.Clear();

        // The history of the newest commit was not read yet. New changes are shown all the same.
        await ScanAsync(Sha("four"), Entry("again.cs", GitChangeKind.None, GitChangeKind.Modified));
        Assert.Equal(new ViewerNews("No uncommitted changes any more", ViewerNewsKind.NoChanges, IsKnown: false), await NewsAsync("a.cs", Sha("one")));
        Assert.Equal(new ViewerNews("", ViewerNewsKind.NotKnownYet, IsKnown: false), await NewsAsync("again.cs", Sha("one")));
    }

    /// <summary>The page asks at every scan, and the answer changes only with the file or the last commit.</summary>
    [Fact]
    public async Task The_folder_is_compared_again_only_when_the_file_or_the_last_commit_changed()
    {
        _rig.WorkspaceCheckout.Excluded = [Sha("base")];
        _rig.WorkspaceCheckout.Commits = [Commit("two", "one") with { Files = [File2("a.cs")] }, Commit("one", "base")];
        await _rig.OpenAsync(_rig.Workspace);
        (_head["a.cs"], _folder["a.cs"]) = ("text", "newer");
        var source = Source();
        async Task<(string Text, int Reads)> AskAsync(GitFileStamp? stamp)
        {
            await ScanAsync(Sha("two"), new GitChangeEntry { Path = "a.cs", IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Modified, Stamp = stamp });
            _asked.Clear();
            var text = (await source.FindNewsAsync(File("a.cs"), Sha("one"), CancellationToken.None))!.Text;
            return (text, _asked.Count);
        }

        const string both = "This file was committed, and it has new changes";
        Assert.Equal((both, 1), await AskAsync(new(1, 5)));
        Assert.Equal((both, 0), await AskAsync(new(1, 5)));
        _folder["a.cs"] = "text";
        Assert.Equal(("This file was committed", 1), await AskAsync(new(2, 4)));
        Assert.Equal(("This file was committed", 0), await AskAsync(new(2, 4)));

        // Nothing says that a file without its time and size is the same one, and a read that failed is no answer to keep.
        Assert.Equal(1, (await AskAsync(null)).Reads);
        Assert.Equal(1, (await AskAsync(null)).Reads);
        _special["a.cs"] = new() { Path = "a.cs", Comparison = GitDiffComparison.WorkingTree, State = GitDiffContentState.Error, ErrorMessage = "in use" };
        Assert.Equal(("This file was committed", 1), await AskAsync(new(3, 5)));
        _special.Clear();
        _folder["a.cs"] = "newer";
        Assert.Equal((both, 1), await AskAsync(new(3, 5)));
    }

    private static GitRevisionFileChange File2(string path) => new() { Kind = GitChangeKind.Modified, Path = path };

    [Fact]
    public async Task A_document_has_the_images_of_the_folder_and_its_links_stay_in_it()
    {
        (_head["docs/a.md"], _folder["docs/a.md"]) = ("before", "![p](p.png) [b](b.md#part) [gone](gone.md) [code](../x.cs) [out](../../x.md) [me](a.md#top)");
        (_head["docs/b.md"], _folder["docs/b.md"]) = ("same", "same");
        await ScanAsync(Sha("head"), Entry("docs/a.md", GitChangeKind.None, GitChangeKind.Modified));
        var document = await OpenAsync("docs/a.md");

        var html = (await document.RenderAsync(MarkdownProsePreviewMode.After, CancellationToken.None)).Value!.Html;
        Assert.Contains("data:image/png;base64", html);

        async Task<ViewerLink> FollowAsync(string href) => (await document.FollowLinkAsync(href, MarkdownProsePreviewMode.After, CancellationToken.None)).Value!;
        var linked = await FollowAsync("b.md#part");
        Assert.Equal(("docs/b.md", "not changed here", "part"), (linked.Document!.File.Path, linked.Document.Label, linked.Heading));
        Assert.Equal(new ViewerLink(null, "top"), await FollowAsync("a.md#top"));
        Assert.Contains("docs/gone.md is not in the folder", (await FollowAsync("gone.md")).Message);
        Assert.Contains("not a markdown file", (await FollowAsync("../x.cs")).Message);
        Assert.Contains("outside the repository", (await FollowAsync("../../x.md")).Message);
    }

    [Fact]
    public async Task A_document_that_is_too_large_for_a_preview_says_so()
    {
        _folder["a.md"] = new string('a', MarkdownProseDiffService.SoftCharLimitPerSide + 1);
        await ScanAsync(Sha("head"), Entry("a.md", GitChangeKind.None, GitChangeKind.Untracked));

        var rendered = (await (await OpenAsync("a.md")).RenderAsync(MarkdownProsePreviewMode.Changes, CancellationToken.None)).Value!;

        Assert.Null(rendered.Html);
        Assert.Contains("too large", rendered.TooLarge);
    }
}
