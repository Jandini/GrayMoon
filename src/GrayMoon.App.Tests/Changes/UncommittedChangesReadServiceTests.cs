using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Activity.Rig;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The stored list of uncommitted files as a review, and what is asked of the Worker about a file. Over the real stores and a database.</summary>
public sealed class UncommittedChangesReadServiceTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private Rig _rig = default!;
    private AsyncServiceScope _scope;
    private readonly List<(string Command, JsonElement Args)> _asked = [];

    private IUncommittedChangesReadService Service => _scope.ServiceProvider.GetRequiredService<IUncommittedChangesReadService>();

    public async ValueTask InitializeAsync()
    {
        _rig = await CreateAsync();
        _scope = _rig.Ctx.CreateScope();
        Answer("GetGitFileDiff", args => new { success = true, diff = new GitDiffDocument { Path = args.GetProperty("path").GetString()!, Comparison = GitDiffComparison.WorkingTree, State = GitDiffContentState.NewFile, ModifiedContent = "text", Note = "a note" } });
        Answer("GetFileContents", _ => new { contentBase64 = Convert.ToBase64String([1, 2]), contentType = "image/png" });
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _rig.DisposeAsync();
    }

    private void Answer(string command, Func<JsonElement, object> answer) => _rig.Ctx.WorkerBridge.Respond(command, args =>
    {
        var json = JsonSerializer.SerializeToElement(args);
        _asked.Add((command, json));
        return new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(answer(json), Web), null);
    });

    private static GitChangeEntry Entry(string path, GitChangeKind index, GitChangeKind worktree, string? from = null, bool isConflicted = false, GitFileStamp? stamp = null) =>
        new() { Path = path, OriginalPath = from, IndexChange = index, WorktreeChange = worktree, IsConflicted = isConflicted, Stamp = stamp };

    private async Task<HistoricalMoment> OpenAsync(WorkspaceFeatureContextId? context = null) =>
        (await Service.OpenAsync(_rig.Ctx.WorkspaceId, context ?? _rig.Workspace, _rig.Ctx.RepositoryId)).Value!;

    private async Task<HistoricalRepositoryChanges> ListAsync(HistoricalMoment moment)
    {
        List<HistoricalRepositoryChanges> all = [];
        await foreach (var changes in Service.GetChangeTreeAsync(moment, HistoricalComparison.ThisCommit))
            all.Add(changes);
        return Assert.Single(all);
    }

    [Fact]
    public async Task The_list_is_the_stored_one_of_the_repository_and_the_moment_is_no_moment_of_the_Workspace()
    {
        await _rig.StoreAsync(_rig.Workspace, 5, Sha("head"),
        [
            Entry("a.cs", GitChangeKind.Modified, GitChangeKind.Modified, stamp: new(1, 1)), Entry("both.cs", GitChangeKind.Unmerged, GitChangeKind.Unmerged, isConflicted: true),
            Entry("gone.cs", GitChangeKind.None, GitChangeKind.Deleted), Entry("name.cs", GitChangeKind.Renamed, GitChangeKind.None, from: "old.cs"), Entry("new.cs", GitChangeKind.None, GitChangeKind.Untracked),
        ]);
        var moment = await OpenAsync();
        var list = await ListAsync(moment);

        Assert.True(moment is { IsUncommitted: true, IsWorkspaceMoment: false, Commit.IsSideCommit: false });
        Assert.Equal(new HistoricalRange(_rig.Ctx.RepositoryId, "graymoon-api", Sha("head"), HistoricalRange.Folder), list.Range);
        Assert.Equal(HistoricalOutcome.Ok, list.Outcome);
        Assert.Equal(
            [("a.cs", GitChangeKind.Modified, null), ("both.cs", GitChangeKind.Modified, null), ("gone.cs", GitChangeKind.Deleted, null), ("name.cs", GitChangeKind.Renamed, "old.cs"), ("new.cs", GitChangeKind.Added, null)],
            list.Files.Select(f => (f.Path, f.Kind, f.OriginalPath)));
        Assert.Contains("everything since the last commit", list.Uncommitted["a.cs"].Note);
        Assert.Contains("In conflict", list.Uncommitted["both.cs"].Note);
        Assert.Null(list.Uncommitted["new.cs"].Note);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task A_save_has_another_mark_and_staging_has_not()
    {
        var moment = await OpenAsync();
        async Task<string> MarkAsync(long version, GitChangeKind index, GitChangeKind worktree, long time)
        {
            await _rig.StoreAsync(_rig.Workspace, version, Sha("head"), [Entry("a.cs", index, worktree, stamp: new(time, 1))]);
            return (await ListAsync(moment)).Uncommitted["a.cs"].Mark;
        }

        var changed = await MarkAsync(1, GitChangeKind.None, GitChangeKind.Modified, 1);

        Assert.Equal(changed, await MarkAsync(2, GitChangeKind.Modified, GitChangeKind.None, 1));
        Assert.NotEqual(changed, await MarkAsync(3, GitChangeKind.None, GitChangeKind.Modified, 2));
    }

    [Fact]
    public async Task A_list_that_is_not_known_and_one_that_is_too_long_say_so()
    {
        var moment = await OpenAsync();
        var unknown = await ListAsync(moment);
        await _rig.StoreAsync(_rig.Workspace, 5, Sha("head"), [.. Enumerable.Range(0, PendingFiles.MostPerRepository + 1).Select(i => Entry($"{i}.cs", GitChangeKind.None, GitChangeKind.Untracked))]);
        var tooMany = await ListAsync(moment);

        Assert.Equal((HistoricalOutcome.Failed, 0), (unknown.Outcome, unknown.Files.Count));
        Assert.Contains("not known", unknown.Error);
        Assert.Equal((HistoricalOutcome.Failed, 0), (tooMany.Outcome, tooMany.Files.Count));
        Assert.Contains("too many", tooMany.Error);
    }

    [Fact]
    public async Task A_file_is_read_in_the_folder_of_its_own_context()
    {
        var feature = await _rig.AddFeatureAsync("next");
        await _rig.StoreAsync(_rig.Workspace, 5, Sha("head"), "a.cs");
        var moment = await OpenAsync(feature);
        var range = new HistoricalRange(_rig.Ctx.RepositoryId, "graymoon-api", Sha("head"), HistoricalRange.Folder);
        var file = new HistoricalFile(range, new GitRevisionFileChange { Kind = GitChangeKind.Renamed, Path = "b.md", OriginalPath = "a.md" });

        Assert.NotEqual(HistoricalOutcome.Ok, (await ListAsync(moment)).Outcome); // that of the Workspace is not the one of the Feature
        var diff = await Service.GetFileDiffAsync(moment, file);
        var image = await Service.GetFileAsync(moment, file.After! with { Path = "i.png" });

        Assert.Equal((HistoricalOutcome.Ok, "text", "a note"), (diff.Outcome, diff.Value!.Document.ModifiedContent, diff.Value.Note));
        Assert.Equal([1, 2], image.Value!.Bytes);
        Assert.Equal(["GetGitFileDiff", "GetFileContents"], _asked.Select(a => a.Command));
        Assert.Equal(("b.md", "a.md", (int)GitDiffComparison.WorkingTree), (_asked[0].Args.GetProperty("path").GetString(), _asked[0].Args.GetProperty("originalPath").GetString(), _asked[0].Args.GetProperty("comparison").GetInt32()));
        // The Worker checks every path; there is nothing to ask for.
        Assert.False(_asked[1].Args.TryGetProperty("insideRepositoryOnly", out _));
        Assert.All(_asked, a => Assert.Contains("next", a.Args.GetProperty("workspaceRoot").GetString() + a.Args.GetProperty("workspaceName").GetString()));
    }

    [Fact]
    public async Task A_repository_of_another_Workspace_or_none_is_not_asked_about()
    {
        var other = new WorkspaceFeatureContextId(9999);
        Assert.Equal(HistoricalOutcome.NotFound, (await Service.OpenAsync(_rig.Ctx.WorkspaceId, other, _rig.Ctx.RepositoryId)).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await Service.OpenAsync(_rig.Ctx.WorkspaceId, _rig.Workspace, 9999)).Outcome);
        var moment = await OpenAsync() with { ContextId = other };
        var file = new HistoricalFile(new HistoricalRange(_rig.Ctx.RepositoryId, "graymoon-api", null, HistoricalRange.Folder), Change("a.cs"));

        Assert.Equal(HistoricalOutcome.NotFound, (await Service.GetFileDiffAsync(moment, file)).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await Service.GetFileAsync(moment, file.After!)).Outcome);
        Assert.Empty(_asked);
    }

    private static GitRevisionFileChange Change(string path, string? from = null) => new() { Kind = GitChangeKind.Modified, Path = path, OriginalPath = from };

    [Fact]
    public async Task A_refusal_is_said_in_the_words_of_the_Worker_and_an_absent_Worker_is_its_own_answer()
    {
        var moment = await OpenAsync();
        var file = new HistoricalFile(new HistoricalRange(_rig.Ctx.RepositoryId, "graymoon-api", null, HistoricalRange.Folder), Change("a.cs"));
        Answer("GetFileContents", _ => new { errorMessage = "The path leaves the repository through a link." });
        Assert.Equal((HistoricalOutcome.Failed, "The path leaves the repository through a link."), (await Service.GetFileAsync(moment, file.After!)) is var r ? (r.Outcome, r.Error) : default);

        // A file that a build holds: the Worker answers with a document that is only the reason.
        Answer("GetGitFileDiff", _ => new { success = true, diff = new GitDiffDocument { Path = "a.cs", Comparison = GitDiffComparison.WorkingTree, State = GitDiffContentState.Error, ErrorMessage = "in use" } });
        Assert.Equal((HistoricalOutcome.Failed, "in use", null), (await Service.GetFileDiffAsync(moment, file)) is var held ? (held.Outcome, held.Error, held.Value) : default);

        Answer("GetGitFileDiff", _ => new { success = false, errorMessage = "Neither.", diff = new GitDiffDocument { Path = "a.cs", Comparison = GitDiffComparison.WorkingTree, State = GitDiffContentState.Error, ErrorMessage = "Neither.", ErrorCode = "FileMissing" } });
        Assert.Equal((HistoricalOutcome.FileMissing, "Neither."), (await Service.GetFileDiffAsync(moment, file)) is var missing ? (missing.Outcome, missing.Error) : default);

        _rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        Assert.Equal(HistoricalOutcome.WorkerUnavailable, (await Service.GetFileDiffAsync(moment, file)).Outcome);
    }

    /// <summary>The commit that the text was compared with is not in the branch any more, so nothing says whether the changes are in another one.</summary>
    [Theory]
    [InlineData("amend", "two again", "one")]
    [InlineData("reset", "one")]
    [InlineData("branch", "other")]
    public async Task After_the_history_was_rewritten_it_is_not_known_what_became_of_a_file(string way, params string[] commits)
    {
        _rig.WorkspaceCheckout.Excluded = [Sha("base")];
        _rig.WorkspaceCheckout.Commits = [Commit("two", "one"), Commit("one", "base")];
        await _rig.OpenAsync(_rig.Workspace);
        await _rig.StoreAsync(_rig.Workspace, 5, Sha("two"), "src/two.cs");
        var moment = await OpenAsync();
        var read = (await ListAsync(moment)).Range.FromSha;

        _rig.WorkspaceCheckout.Commits = [.. commits.Select((name, i) => Commit(name, i + 1 < commits.Length ? commits[i + 1] : "base"))];
        await _rig.ScanAsync(_rig.Workspace, Sha(commits[0]), way == "branch" ? "feature/y" : "feature/x");
        await _rig.SettleAsync();
        Assert.Equal(Sha(commits[0]), (await _rig.RowAsync(_rig.Workspace)).TipSha);

        Assert.Equal(Sha("two"), read);
        Assert.Equal(new UncommittedEndAnswer(null), await Service.FindEndAsync(moment, "src/two.cs", read, Sha(commits[0])));
    }

    [Fact]
    public async Task The_commit_that_took_a_file_is_the_newest_one_after_the_text_was_read()
    {
        _rig.WorkspaceCheckout.Excluded = [Sha("base")];
        _rig.WorkspaceCheckout.Commits =
        [
            Commit("four", "three") with { Files = [Change("other.cs")] }, Commit("three", "two") with { Files = [Change("new.cs", from: "old.cs")] },
            Commit("two", "one") with { Files = [Change("a.cs")] }, Commit("one", "base") with { Files = [Change("a.cs"), Change("first.cs")] },
        ];
        await _rig.OpenAsync(_rig.Workspace);
        var moment = await OpenAsync();
        Task<UncommittedEndAnswer> AskAsync(string path, string? from, string? to = "four") => Service.FindEndAsync(moment, path, from is null ? null : Sha(from), to is null ? null : Sha(to));
        async Task<UncommittedEnd?> EndAsync(string path, string? from)
        {
            var answer = await AskAsync(path, from);
            Assert.True(answer.IsKnown);
            return answer.End;
        }

        Assert.Equal(new UncommittedEnd(Sha("two"), "a.cs"), await EndAsync("a.cs", "base"));
        Assert.Equal(new UncommittedEnd(Sha("two"), "a.cs"), await EndAsync("a.cs", "one"));
        Assert.Null(await EndAsync("a.cs", "two"));
        Assert.Equal(new UncommittedEnd(Sha("three"), "new.cs"), await EndAsync("old.cs", "one"));
        Assert.Null(await EndAsync("a.cs", "four"));
        Assert.Null(await EndAsync("a.cs", "rewritten"));
        // The stored history is of another commit, or there is none: the read is still to come.
        var notKnown = new UncommittedEndAnswer(null, IsKnown: false);
        Assert.Equal(notKnown, await AskAsync("a.cs", "one", "five"));
        Assert.Equal(notKnown, await AskAsync("a.cs", "one", null));
        Assert.Equal(notKnown, await Service.FindEndAsync(moment with { ContextId = new(9999) }, "a.cs", Sha("one"), Sha("four")));
        // It was tried: nothing says what the newest commit took.
        foreach (var state in new[] { BranchHistoryState.Failed, BranchHistoryState.Deferred })
        {
            await using (var db = await _scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
                await db.WorkspaceGitContextBranchHistories.ExecuteUpdateAsync(s => s.SetProperty(h => h.State, state));
            Assert.Equal(new UncommittedEndAnswer(null), await AskAsync("a.cs", "one", "five"));
            Assert.Equal(Sha("two"), (await EndAsync("a.cs", "one"))!.Sha);
        }

        // The way to it.
        var commits = _scope.ServiceProvider.GetRequiredService<IHistoricalChangesReadService>();
        var opened = await commits.OpenCommitAsync(_rig.Ctx.WorkspaceId, _rig.Workspace, _rig.Ctx.RepositoryId, Sha("two"));
        Assert.Equal((Sha("two"), Sha("one"), false), (opened.Value!.Commit.Sha, opened.Value.Commit.ParentSha, opened.Value.IsUncommitted));
        Assert.Equal(HistoricalOutcome.NotFound, (await commits.OpenCommitAsync(_rig.Ctx.WorkspaceId, _rig.Workspace, _rig.Ctx.RepositoryId, Sha("rewritten"))).Outcome);
    }
}
