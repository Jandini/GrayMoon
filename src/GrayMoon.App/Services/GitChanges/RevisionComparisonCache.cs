using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// The file lists of the comparisons opened last, and the one gate for reading new ones. What differs between two commits
/// never changes, so nothing here can be out of date; it is bounded in number and in files.
/// </summary>
/// <remarks>
/// The gate is for the whole App, not for a tab: the comparisons run in the Worker pool whose four slots also serve the
/// reads the App waits for on every hook sync. It is first come, first served, and a view stands in the queue with only as
/// many reads as can run at once: a view with a hundred repositories takes turns with one that wants a single commit.
/// A comparison that another view has in the queue or reads now is waited for, without a place in the queue.
/// A read always ends, because the bridge gives up on a Worker that stays silent, and then its place is free.
/// </remarks>
public sealed class RevisionComparisonCache
{
    internal const int MaxParallelReads = 2;

    private readonly SemaphoreSlim _reads = new(MaxParallelReads, MaxParallelReads);
    private readonly Lock _gate = new();

    /// <summary>The one used last is at the end.</summary>
    private readonly List<(Key Key, IReadOnlyList<GitRevisionFileChange> Files)> _held = [];

    /// <summary>In the queue or being read; each ends when its reader is done, whatever came out.</summary>
    private readonly Dictionary<Key, Question> _asked = [];

    internal int MaxComparisons { get; init; } = 512;
    internal int MaxFiles { get; init; } = 200_000;

    internal int Count
    {
        get
        {
            lock (_gate)
                return _held.Count;
        }
    }

    internal int Asked
    {
        get
        {
            lock (_gate)
                return _asked.Count;
        }
    }

    /// <summary>One for each view that reads: how many of its reads can stand in the queue of the App.</summary>
    internal static SemaphoreSlim TurnsOfOneView() => new(MaxParallelReads, MaxParallelReads);

    /// <summary>The files from memory, or from <paramref name="read"/> when it is its turn. Only a success is kept.</summary>
    /// <param name="contextId">Whose folder is read. What fails there says nothing about the folder of another context.</param>
    /// <param name="turns">Of the view that asks, see <see cref="TurnsOfOneView"/>.</param>
    public async Task<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>> GetAsync(
        WorkspaceFeatureContextId contextId, HistoricalRange range, SemaphoreSlim turns, Func<CancellationToken, Task<HistoricalAnswer<List<GitRevisionFileChange>>>> read, CancellationToken cancellationToken)
    {
        var key = new Key(range.RepositoryId, range.FromSha, range.ToSha);
        if (Find(key) is { } held)
            return new(HistoricalOutcome.Ok, held);

        await turns.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                var (files, other, own) = Ask(key, contextId);
                if (files is not null)
                    return new(HistoricalOutcome.Ok, files);
                if (own is not null)
                    return await ReadAsync(key, own, read, cancellationToken);
                // The answer to a question that was open when this view asked is its answer too, also when it is a failure.
                // Only who got none, because the reader left, asks again: one of the waiting views reads and the others wait on.
                if (await other!.Answer.Task.WaitAsync(cancellationToken) is { } answer && (answer.Value is not null || other.ContextId == contextId))
                    return answer;
            }
        }
        finally
        {
            turns.Release();
        }
    }

    private async Task<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>> ReadAsync(
        Key key, Question question, Func<CancellationToken, Task<HistoricalAnswer<List<GitRevisionFileChange>>>> read, CancellationToken cancellationToken)
    {
        HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>? result = null;
        try
        {
            await _reads.WaitAsync(cancellationToken);
            try
            {
                var answer = await read(cancellationToken);
                if (answer.Value is { } files)
                    Hold(key, files);
                return result = new(answer.Outcome, answer.Value, answer.Error);
            }
            finally
            {
                // Before the turn of the view: whoever already waits is next, not the next read of this view.
                _reads.Release();
            }
        }
        finally
        {
            lock (_gate)
                _asked.Remove(key);
            question.Answer.SetResult(result);
        }
    }

    /// <summary>One of three: the files when they are held, the question of somebody else, or a new question the caller has to answer.</summary>
    private (IReadOnlyList<GitRevisionFileChange>? Files, Question? Other, Question? Own) Ask(Key key, WorkspaceFeatureContextId contextId)
    {
        lock (_gate)
        {
            if (Find(key) is { } files)
                return (files, null, null);
            if (_asked.TryGetValue(key, out var other))
                return (null, other, null);
            var own = new Question(contextId);
            _asked.Add(key, own);
            return (null, null, own);
        }
    }

    private IReadOnlyList<GitRevisionFileChange>? Find(Key key)
    {
        lock (_gate)
        {
            var index = _held.FindIndex(h => h.Key == key);
            if (index < 0)
                return null;
            var found = _held[index];
            _held.RemoveAt(index);
            _held.Add(found);
            return found.Files;
        }
    }

    private void Hold(Key key, IReadOnlyList<GitRevisionFileChange> files)
    {
        // It would push out all the others and then itself.
        if (files.Count > MaxFiles)
            return;
        lock (_gate)
        {
            _held.RemoveAll(h => h.Key == key);
            _held.Add((key, files));
            while (_held.Count > MaxComparisons || _held.Sum(h => (long)h.Files.Count) > MaxFiles)
                _held.RemoveAt(0);
        }
    }

    private readonly record struct Key(int RepositoryId, string? FromSha, string ToSha);

    private sealed class Question(WorkspaceFeatureContextId contextId)
    {
        public WorkspaceFeatureContextId ContextId => contextId;

        /// <summary>Null when the reader left or its read threw: then there is no answer.</summary>
        public TaskCompletionSource<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
