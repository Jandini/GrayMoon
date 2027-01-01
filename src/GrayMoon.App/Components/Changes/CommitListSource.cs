using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Changes;

/// <summary>
/// The files that changed at one moment under one comparison, for the one list. Another moment or comparison is another source. The repositories come one
/// after the other, and the row of each is there from the start. Its rows are <see cref="GitChangesTreeRow.IsOfCommit"/>.
/// The reader belongs to the page, which ends it.
/// </summary>
public sealed class CommitListSource : IChangeListSource, IDisposable
{
    /// <summary>A repository with more files opens closed.</summary>
    internal const int CollapsedAbove = 2000;

    private static readonly IReadOnlySet<string> NothingClosed = new HashSet<string>();

    private readonly CommitChangesReader _changes;
    private readonly WorkerNoticeService _workerNotice;
    private readonly HashSet<string> _closed;
    private readonly bool _areFoldersChosen;
    private readonly ChangeListIdentity _identity;

    /// <summary>The answers that the rows are of: another answer of a repository is another object.</summary>
    private readonly Dictionary<int, HistoricalRepositoryChanges> _known = [];
    private readonly Dictionary<int, List<GitChangesTreeRow>> _rowsOf = [];
    private readonly HashSet<int> _readAgain = [];

    /// <summary>The rows of all files by path, with the answer that they are of. Made when the first file is looked for: each step and each click looks for one.</summary>
    private readonly Dictionary<int, (HistoricalRepositoryChanges Answer, Dictionary<string, GitChangesTreeRow> Rows)> _rowByPath = [];

    // For the steps from file to file, which a held key asks for each time.
    private List<GitChangesTreeRow>? _files;
    private string? _search;
    private int _arrivals;
    private bool _wasReading = true;
    private bool _isDisposed;

    /// <param name="closed">The keys of the folders that were closed the last time. Null: nobody chose, and only a repository with many files is closed.</param>
    public CommitListSource(CommitChangesReader changes, WorkerNoticeService workerNotice, IReadOnlyCollection<string>? closed = null)
    {
        (_changes, _workerNotice) = (changes, workerNotice);
        _closed = new(closed ?? [], StringComparer.Ordinal);
        _areFoldersChosen = closed is not null;
        _identity = new(changes.Moment.WorkspaceId, changes.Moment.ContextId.Value);
        State = new([], ChangeListPhase.Reading, null, 0, _identity);
        _changes.Changed += OnAnswer;
        _ = _changes.ReadAsync(); // a failure is an answer, not an exception
        Take();
    }

    public ChangeListState State { get; private set; }

    public event Action? Changed;

    /// <summary>All closed folders, when the person closed or opened one.</summary>
    public event Action<IReadOnlyCollection<string>>? ClosedChanged;

    /// <summary>How many files there are, or how far the read is. Null when there is nothing to say.</summary>
    public string? CountText
    {
        get
        {
            var (read, all) = (_changes.Ranges.Count(r => _changes.AnswerOf(r.RepositoryId)?.Outcome == HistoricalOutcome.Ok), _changes.Ranges.Count);
            if (_changes.IsReading)
                return all > 1 ? $"Reading {read} of {all} repositories..." : "Reading the commit...";
            if (!HasFiles)
                return null;
            var count = _known.Values.Sum(a => a.Files.Count);
            var shown = string.IsNullOrWhiteSpace(_search) ? count : Files.Count;
            return $"{(shown < count ? $"{shown} of " : "")}{count} {(count == 1 ? "file" : "files")}{(read < all ? $" in {read} of {all} repositories" : "")}";
        }
    }

    /// <summary>What to know about the comparison as a whole.</summary>
    public IReadOnlyList<(string Title, string Text)> Notes
    {
        get
        {
            if (_changes.Comparison != HistoricalComparison.BranchToHere)
                return [];
            var notes = new List<(string, string)>();
            var incomplete = _changes.Moment.Repositories.Where(r => r.Notice is not null).ToList();
            if (incomplete.Count > 0)
                notes.Add(($"The history of {Counted(incomplete.Count)} is not complete.", string.Join(" ", incomplete.Select(r => $"{r.Name}: {Said(r.Notice)}"))));
            var merged = _changes.Moment.Repositories.Where(r => r.IntegrationMergeCount > 0).Select(r => r.Name).ToList();
            if (merged.Count > 0)
                notes.Add(("Includes merged changes.", $"The parent branch was merged into {string.Join(", ", merged)}, and what it brought is part of the comparison."));
            return notes;
        }
    }

    public Task ToggleAsync(GitChangesTreeRow folder)
    {
        if (!folder.HasChildren)
            return Task.CompletedTask;
        if (!_closed.Remove(folder.Key))
            _closed.Add(folder.Key);
        _rowsOf.Remove(folder.RepositoryId);
        Show();
        ClosedChanged?.Invoke([.. _closed]);
        return Task.CompletedTask;
    }

    /// <summary>The list of a commit is always whole.</summary>
    public Task LoadMoreAsync(GitChangesTreeRow sentinel) => Task.CompletedTask;

    public async Task RetryAsync(GitChangesTreeRow? row)
    {
        if (_workerNotice.RefuseIfUnavailable())
            return;
        var again = Failed.Select(a => a.Range.RepositoryId).Where(id => (row?.RepositoryId ?? id) == id && !_readAgain.Contains(id)).ToList();
        if (again.Count == 0)
            return;
        _readAgain.UnionWith(again);
        Show();
        await _changes.RetryAsync(row?.RepositoryId);
        // A read that somebody else began for one of them can still run: its row changes with the answer.
        _readAgain.ExceptWith(again);
        Show();
    }

    public Task SearchAsync(string? text)
    {
        if (text == _search)
            return Task.CompletedTask;
        _search = text;
        _rowsOf.Clear();
        _files = null;
        Show();
        return Task.CompletedTask;
    }

    /// <summary>Waits for its repository, and opens the folders above the file, so that its row can be shown. Also finds one that the search hides.</summary>
    /// <param name="isStaged">Says nothing here.</param>
    /// <returns>Null also when the stop was left.</returns>
    public async Task<GitChangesTreeRow?> FindAsync(int repositoryId, string path, bool? isStaged)
    {
        if (_isDisposed)
            return null;
        HistoricalRepositoryChanges? answer;
        try
        {
            answer = await _changes.GetAsync(repositoryId, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            return null; // the reader ended
        }

        if (_isDisposed)
            return null;
        if (answer is null || !RowByPathOf(answer).TryGetValue(path, out var row))
            return null;
        var before = _closed.Count;
        _closed.ExceptWith(GitChangesTreeBuilder.AncestorKeysOfCommit(row.FilePath!, repositoryId));
        if (_closed.Count != before)
        {
            _rowsOf.Remove(repositoryId);
            Show();
        }

        return row;
    }

    /// <summary>Under the old path too, unless a file has that path now.</summary>
    private Dictionary<string, GitChangesTreeRow> RowByPathOf(HistoricalRepositoryChanges answer)
    {
        var id = answer.Range.RepositoryId;
        if (_rowByPath.TryGetValue(id, out var known) && ReferenceEquals(known.Answer, answer))
            return known.Rows;
        List<GitRevisionFileChange> files = [.. answer.Files];
        var rows = new Dictionary<string, GitChangesTreeRow>(files.Count, StringComparer.Ordinal);
        foreach (var row in RowsOf(answer with { Files = files }, NothingClosed, search: null).Where(r => r.Kind == GitChangesTreeRowKind.File))
            rows.TryAdd(row.FilePath!, row);
        foreach (var file in files.Where(f => f.OriginalPath is not null))
        {
            if (rows.TryGetValue(file.Path, out var row))
                rows.TryAdd(file.OriginalPath!, row);
        }

        _rowByPath[id] = (answer, rows);
        return rows;
    }

    /// <summary>Of the repositories that are read by now; the others can take minutes.</summary>
    public Task<IReadOnlyList<GitChangesTreeRow>> FilesInOrderAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<GitChangesTreeRow>>(Files);

    /// <summary>The paths of a file, or of all files of a folder or a repository, in the repository: what a commit has is at no place on this computer.</summary>
    public IReadOnlyList<string> PathsOf(GitChangesTreeRow row)
    {
        if (row.Kind == GitChangesTreeRowKind.File)
            return [row.FilePath!];
        var prefix = row.Kind == GitChangesTreeRowKind.Folder ? GitChangesTreeBuilder.FolderRelativePathOf(row) + "/" : string.Empty;
        return _known.GetValueOrDefault(row.RepositoryId)?.Files.Select(f => f.Path).Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).ToList() ?? [];
    }

    public bool HasFiles => _known.Values.Any(a => a.Files.Count > 0);
    private List<HistoricalRepositoryChanges> Failed => _known.Values.Where(a => a.Outcome != HistoricalOutcome.Ok).ToList();

    private void OnAnswer()
    {
        Take();
        Changed?.Invoke();
    }

    private void Take()
    {
        foreach (var id in _changes.Ranges.Select(r => r.RepositoryId))
        {
            if (_changes.AnswerOf(id) is not { } answer || ReferenceEquals(_known.GetValueOrDefault(id), answer))
                continue;
            _known[id] = answer;
            _readAgain.Remove(id);
            _rowsOf.Remove(id);
            _files = null;
            _arrivals++;
            if (answer.Files.Count > CollapsedAbove && !_areFoldersChosen)
                _closed.Add(GitChangesTreeBuilder.CommitKeyOf(id));
        }

        Build();
        var isReading = _changes.IsReading;
        // The Worker card says why; the list only what is missing.
        if (_wasReading && !isReading && Failed.Any(a => a.Outcome == HistoricalOutcome.WorkerUnavailable))
            _workerNotice.RefuseIfUnavailable();
        _wasReading = isReading;
    }

    private void Show()
    {
        Build();
        Changed?.Invoke();
    }

    private void Build()
    {
        var failed = _changes.IsReading ? [] : Failed;
        var error = _changes.IsReading ? null : failed.Count > 0 ? TextOf(failed) : WhyUnknown;
        var phase = failed.Count > 0 ? ChangeListPhase.Failed : _changes.IsReading && _known.Count == 0 ? ChangeListPhase.Reading : ChangeListPhase.Ready;
        // That nothing changed is said once, and not by every repository.
        var rows = !_changes.IsReading && !HasFiles && failed.Count == 0
            ? []
            : _changes.Ranges.OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase).SelectMany(RowsOf).ToList();
        State = new(rows, phase, error, _arrivals, _identity);
    }

    private static string TextOf(List<HistoricalRepositoryChanges> failed) => failed.All(f => f.Outcome == HistoricalOutcome.WorkerUnavailable)
        ? $"The files of {Counted(failed.Count)} were not read yet."
        : $"The files of {Counted(failed.Count)} could not be read.";

    /// <summary>Why there is no file although it is not known that nothing changed. "No changes" is said only when every comparison was made and is empty.</summary>
    private string? WhyUnknown => HasFiles ? null
        : _changes.Comparison == HistoricalComparison.ThisCommit && _changes.Moment.Commit.IsParentMissing
            ? "What this commit changed is not known. The clone is shallow and does not have the commit before it."
        : _changes.Ranges.Count == 0 ? "There is nothing that can be compared."
        : _changes.Comparison == HistoricalComparison.BranchToHere && _changes.Moment.Repositories.Any(r => r.Notice is not null) ? "Nothing changed in the part of the history that is known."
        : null;

    /// <summary>The files of a repository, or its row alone, which says why there are none.</summary>
    private List<GitChangesTreeRow> RowsOf(HistoricalRange range)
    {
        var id = range.RepositoryId;
        var isReadAgain = _readAgain.Contains(id);
        if (_known.GetValueOrDefault(id) is not { } answer)
            return [StateRow("Reading...") with { IsLoadingChildren = true }];
        if (answer.Outcome != HistoricalOutcome.Ok)
        {
            return
            [
                StateRow(isReadAgain ? "Reading..." : answer.Outcome == HistoricalOutcome.WorkerUnavailable ? "Not read yet" : GitChangesTreeBuilder.NotRead) with
                {
                    StateTitle = Said(answer.Error), CanRetry = !isReadAgain, IsRetrying = isReadAgain, IsLoadingChildren = isReadAgain,
                },
            ];
        }

        if (answer.Files.Count == 0)
            return string.IsNullOrWhiteSpace(_search) ? [StateRow("0 files")] : [];
        if (_rowsOf.TryGetValue(id, out var rows))
            return rows;
        rows = RowsOf(answer, _closed, _search);
        // Always, and not only while it is closed: what it has can be more than the list is high.
        if (string.IsNullOrWhiteSpace(_search))
            rows[0] = rows[0] with { Count = answer.Files.Count };
        return _rowsOf[id] = rows;

        GitChangesTreeRow StateRow(string text) => new()
        {
            Key = GitChangesTreeBuilder.CommitKeyOf(id),
            Kind = GitChangesTreeRowKind.Repository,
            Depth = 0,
            Label = range.RepositoryName,
            RepositoryName = range.RepositoryName,
            RepositoryId = id,
            StateText = text,
        };
    }

    /// <summary>Every file that the search finds, in the order of the list, also in closed folders.</summary>
    private List<GitChangesTreeRow> Files => _files ??= _known.Values
        .Where(a => a.Files.Count > 0)
        .OrderBy(a => a.Range.RepositoryName, StringComparer.OrdinalIgnoreCase)
        .SelectMany(a => RowsOf(a, NothingClosed, _search))
        .Where(r => r.Kind == GitChangesTreeRowKind.File)
        .ToList();

    private static List<GitChangesTreeRow> RowsOf(HistoricalRepositoryChanges changes, IReadOnlySet<string> closed, string? search) => GitChangesTreeBuilder.BuildOfCommit(
        changes.Range.RepositoryId,
        changes.Range.RepositoryName,
        [.. changes.Files.Select(f => new WorkspaceGitChangeEntryView { Path = f.Path, OriginalPath = f.OriginalPath, WorktreeChange = f.Kind, IsTracked = true })],
        search,
        closed);

    private static string Counted(int repositories) => repositories == 1 ? "1 repository" : $"{repositories} repositories";
    private static string? Said(string? reason) => MessageText.IsWorkerUnavailable(reason) ? "The Worker did not answer." : reason;

    public void Dispose()
    {
        _isDisposed = true;
        _changes.Changed -= OnAnswer;
    }
}
