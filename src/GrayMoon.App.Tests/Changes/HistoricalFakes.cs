using System.Runtime.CompilerServices;
using System.Text;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Changes;

/// <summary>Commits as a table of files. What is not in it is not in the commit. A read can be held back.</summary>
internal sealed class FakeHistory : IHistoricalChangesReadService
{
    public const int ApiId = 7;
    public const int WebId = 8;

    public static readonly string Parent = Rig.Sha("parent");
    public static readonly string Commit = Rig.Sha("commit");
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];

    private readonly Dictionary<(string Sha, string Path), byte[]> _files = [];
    public Dictionary<string, HistoricalAnswer<GitRevisionFileDiff>> Diffs { get; } = [];
    public List<HistoricalRepositoryChanges> Changes { get; } = [];
    public List<HistoricalSide> FileReads { get; } = [];
    public int TreeReads { get; private set; }

    /// <summary>The repositories of the last question, in the order in which they were asked.</summary>
    public IReadOnlyList<int> Asked { get; private set; } = [];

    /// <summary>Awaited before the answer about a path, or before the answer of a repository ("repo:name").</summary>
    public Dictionary<string, TaskCompletionSource> Held { get; } = [];

    /// <summary>Set when no file can be read at all.</summary>
    public HistoricalAnswer<HistoricalFileContent>? NoFiles { get; init; }

    /// <summary>A read that does not listen to its cancellation: the Worker can answer all the same.</summary>
    public bool IgnoresCancellation { get; init; }

    public FakeHistory Put(string sha, string path, string text) => Put(sha, path, Encoding.UTF8.GetBytes(text));

    public FakeHistory Put(string sha, string path, byte[] content)
    {
        _files[(sha, path)] = content;
        return this;
    }

    public TaskCompletionSource Hold(string key) => Held[key] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task WaitAsync(string key, CancellationToken cancellationToken) =>
        Held.TryGetValue(key, out var held) ? IgnoresCancellation ? held.Task : held.Task.WaitAsync(cancellationToken) : Task.CompletedTask;

    public async IAsyncEnumerable<HistoricalRepositoryChanges> GetChangeTreeAsync(
        HistoricalMoment moment, HistoricalComparison comparison, IReadOnlyList<int>? repositories = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        TreeReads++;
        Asked = repositories ?? [.. moment.RangesOf(comparison).Select(r => r.RepositoryId)];
        // One that does not answer holds up only itself.
        var answers = Changes.Where(c => Asked.Contains(c.Range.RepositoryId)).Select(AnswerAsync).ToList();
        await foreach (var answer in Task.WhenEach(answers).WithCancellation(IgnoresCancellation ? default : cancellationToken))
            yield return await answer;

        async Task<HistoricalRepositoryChanges> AnswerAsync(HistoricalRepositoryChanges changes)
        {
            await WaitAsync("repo:" + changes.Range.RepositoryName, cancellationToken);
            return changes with { Range = changes.Range with { ToSha = changes.Range.RepositoryId == moment.Commit.RepositoryId ? moment.Commit.Sha : changes.Range.ToSha } };
        }
    }

    public async Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(HistoricalMoment moment, HistoricalFile file, CancellationToken cancellationToken = default)
    {
        await WaitAsync(file.Change.Path, cancellationToken);
        if (Diffs.TryGetValue(file.Change.Path, out var set))
            return set;
        if (new[] { file.Before, file.After }.All(s => s is null || !_files.ContainsKey((s.Sha, s.Path))))
            return new(HistoricalOutcome.FileMissing, Error: "The file is in neither of the two commits.");
        var (before, after) = (Text(file.Before), Text(file.After));
        return new(HistoricalOutcome.Ok, new GitRevisionFileDiff
        {
            Document = new GitDiffDocument
            {
                Path = file.Change.Path,
                OriginalPath = file.Change.OriginalPath,
                Comparison = GitDiffComparison.Revision,
                State = file.Before is null ? GitDiffContentState.NewFile : file.After is null ? GitDiffContentState.DeletedFile : GitDiffContentState.Normal,
                OriginalContent = before,
                ModifiedContent = after,
            },
        });

        string Text(HistoricalSide? side) => side is null ? "" : Encoding.UTF8.GetString(_files[(side.Sha, side.Path)]);
    }

    public async Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(HistoricalMoment moment, HistoricalSide side, CancellationToken cancellationToken = default)
    {
        lock (FileReads)
            FileReads.Add(side);
        await WaitAsync(side.Path, cancellationToken);
        if (NoFiles is not null)
            return NoFiles;
        return _files.TryGetValue((side.Sha, side.Path), out var bytes)
            ? new(HistoricalOutcome.Ok, new HistoricalFileContent(bytes, null))
            : new(HistoricalOutcome.FileMissing, Error: $"The file is not in commit {side.Sha[..7]}: {side.Path}");
    }

    public Task<bool> IsOnBranchAsync(HistoricalMoment moment, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<HistoricalAnswer<HistoricalMoment>> OpenStepAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int stepIndex, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<HistoricalAnswer<HistoricalMoment>> OpenCommitAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>What the repositories start from. One that is not in it starts at <see cref="Parent"/>.</summary>
    public Dictionary<int, HistoricalAnswer<HistoricalMoment>> Starts { get; } = [];

    public Task<HistoricalAnswer<HistoricalMoment>> OpenStartAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Starts.GetValueOrDefault(repositoryId) ?? new(HistoricalOutcome.Ok, new HistoricalMoment
        {
            WorkspaceId = workspaceId, ContextId = contextId, Repositories = [],
            Commit = new HistoricalCommit { RepositoryId = repositoryId, RepositoryName = "api", Sha = Parent, Subject = "Start of the branch", Author = "" },
        }));

    public Task<HistoricalAnswer<HistoricalMoment>> OpenSideCommitAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public static HistoricalMoment Moment(string? sha = null, bool isSide = false, int mergedInWeb = 0, string? notice = null) => new()
    {
        WorkspaceId = 1,
        ContextId = new WorkspaceFeatureContextId(3),
        Commit = new HistoricalCommit
        {
            RepositoryId = ApiId, RepositoryName = "api", Sha = sha ?? Commit, ParentSha = Parent, Subject = "Add <b>things</b>", Author = "Ada",
            IsSideCommit = isSide, MergedBySha = isSide ? Rig.Sha("merge") : null,
        },
        Repositories = isSide ? [] :
        [
            new HistoricalRepository { RepositoryId = ApiId, Name = "api", AnchorSha = Rig.Sha("start"), Sha = sha ?? Commit },
            new HistoricalRepository { RepositoryId = WebId, Name = "web", AnchorSha = Rig.Sha("web start"), Sha = Rig.Sha("web"), IntegrationMergeCount = mergedInWeb, Notice = notice },
        ],
    };

    public static HistoricalRange ApiRange => new(ApiId, "api", Parent, Commit);
    public static HistoricalRange WebRange => new(WebId, "web", Rig.Sha("web start"), Rig.Sha("web"));

    public static GitRevisionFileChange Change(string path, GitChangeKind kind = GitChangeKind.Modified, string? from = null) => new() { Kind = kind, Path = path, OriginalPath = from };

    public FakeHistory Changed(HistoricalRange range, params GitRevisionFileChange[] files)
    {
        Changes.Add(new HistoricalRepositoryChanges(range, HistoricalOutcome.Ok, files));
        return this;
    }

}

/// <summary>The uncommitted files of "api". A test changes them like a person who saves.</summary>
internal sealed class FakeUncommitted : IUncommittedChangesReadService
{
    public static HistoricalMoment Moment { get; } = FakeHistory.Moment() with
    {
        Repositories = [],
        Commit = new HistoricalCommit { RepositoryId = FakeHistory.ApiId, RepositoryName = "api", Sha = HistoricalRange.Folder, Subject = "Uncommitted", Author = "" },
    };

    private int _saves;

    public string Head { get; set; } = FakeHistory.Parent;
    public SortedDictionary<string, (GitRevisionFileChange Change, string Mark, string Text)> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>In place of the list.</summary>
    public string? ListError { get; set; }
    public string? FileError { get; set; }
    public string? Note { get; set; }
    public UncommittedEnd? End { get; set; }
    public List<string> DiffReads { get; } = [];
    public TaskCompletionSource? HeldDiff { get; set; }

    public FakeUncommitted Save(string path, string text, GitChangeKind kind = GitChangeKind.Modified, string? from = null)
    {
        Files[path] = (FakeHistory.Change(path, kind, from), $"{kind} {++_saves}", text);
        return this;
    }

    public Task<HistoricalAnswer<HistoricalMoment>> OpenAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<UncommittedEndAnswer> FindEndAsync(HistoricalMoment moment, string path, string? fromSha, string? toSha, CancellationToken cancellationToken = default) =>
        Task.FromResult(new UncommittedEndAnswer(fromSha == toSha ? null : End));

    public async IAsyncEnumerable<HistoricalRepositoryChanges> GetChangeTreeAsync(
        HistoricalMoment moment, HistoricalComparison comparison, IReadOnlyList<int>? repositories = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        var range = new HistoricalRange(FakeHistory.ApiId, "api", Head, HistoricalRange.Folder);
        yield return ListError is not null
            ? new(range, HistoricalOutcome.Failed, [], ListError)
            : new(range, HistoricalOutcome.Ok, [.. Files.Values.Select(f => f.Change)]) { Uncommitted = Files.ToDictionary(f => f.Key, f => new UncommittedFile(f.Value.Mark, Note)) };
    }

    public async Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(HistoricalMoment moment, HistoricalFile file, CancellationToken cancellationToken = default)
    {
        DiffReads.Add(file.Change.Path);
        var answer = FileError is not null
            ? new HistoricalAnswer<GitRevisionFileDiff>(HistoricalOutcome.Failed, Error: FileError)
            : new(HistoricalOutcome.Ok, new GitRevisionFileDiff
            {
                Document = new GitDiffDocument
                {
                    Path = file.Change.Path, Comparison = GitDiffComparison.WorkingTree, State = GitDiffContentState.Normal, OriginalContent = "before",
                    ModifiedContent = Files.TryGetValue(file.Change.Path, out var now) ? now.Text : "",
                },
            });
        if (HeldDiff is { } held)
            await held.Task.WaitAsync(cancellationToken);
        return answer;
    }

    public Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(HistoricalMoment moment, HistoricalSide side, CancellationToken cancellationToken = default) =>
        Task.FromResult(new HistoricalAnswer<HistoricalFileContent>(HistoricalOutcome.Ok, new HistoricalFileContent(side.Sha == HistoricalRange.Folder ? FakeHistory.Png : [], "image/png")));
}

/// <summary>In place of the virtualized list, which draws nothing before a browser reports its size.</summary>
internal sealed class AllRows<T> : ComponentBase
{
    [Parameter] public ICollection<T> Items { get; set; } = [];
    [Parameter] public RenderFragment<T>? ChildContent { get; set; }
    [Parameter(CaptureUnmatchedValues = true)] public Dictionary<string, object>? Rest { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        foreach (var row in Items)
            builder.AddContent(0, ChildContent!(row));
    }
}

/// <summary>Answers the scripts of the viewers and keeps what they were given.</summary>
internal sealed class Script : IJSRuntime, IJSObjectReference
{
    public List<(string Name, object?[] Args)> Calls { get; } = [];

    /// <summary>What the script answers when asked to go to another change of the file.</summary>
    public bool HasMoreChanges { get; set; }
    public string? Preference { get; set; }

    /// <summary>Text is selected, so a viewer takes no newer one.</summary>
    public bool RefusesUpdates { get; set; }

    /// <summary>Monaco takes a diff only after this, when it is set.</summary>
    public TaskCompletionSource? HeldDiff { get; set; }

    /// <summary>The answer to a step to another change comes only after this, when it is set.</summary>
    public TaskCompletionSource? HeldStep { get; set; }

    /// <summary>The documents given to the preview, in order.</summary>
    public List<string> Documents => Named("setHtml").Select(a => (string)a[1]!).ToList();

    /// <summary>Both sides of every diff given to Monaco, in order.</summary>
    public List<(string Before, string After)> Diffs => Named("setDiff").Select(a => ((string)a[1]!, (string)a[2]!)).ToList();

    public List<object?[]> Named(string name)
    {
        lock (Calls)
            return Calls.Where(c => c.Name == name).Select(c => c.Args).ToList();
    }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        lock (Calls)
            Calls.Add((identifier, args ?? []));
        object? answer = identifier switch
        {
            "import" => this,
            "graymoonStorageGet" => Preference,
            "goToNextChange" or "goToPreviousChange" => HasMoreChanges,
            "updateDiff" or "updateHtml" => !RefusesUpdates,
            _ when typeof(TValue) == typeof(bool) => true,
            _ => default(TValue),
        };
        var waits = identifier switch { "setDiff" => HeldDiff, "goToNextChange" => HeldStep, _ => null };
        return waits is { } held ? new(AfterAsync(held.Task)) : ValueTask.FromResult((TValue)answer!);

        async Task<TValue> AfterAsync(Task held)
        {
            await held.ConfigureAwait(false);
            return (TValue)answer!;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
