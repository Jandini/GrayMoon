using GrayMoon.App.Services;
using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Components.Changes;

/// <summary>The page left the moment before the answer came. Nothing failed, and there is another reader for where the page is now.</summary>
public sealed class MomentEndedException() : OperationCanceledException("The page left this moment.");

/// <summary>
/// The files that changed at one moment under one comparison, read once for the list and for the viewer. What differs between two commits
/// never changes, so an answer stays good while this lives; only a repository that could not be read is asked again, and only on request.
/// The page makes one for each moment and comparison and ends it. Everything is called on the circuit, and <see cref="Changed"/> is raised there.
/// </summary>
public sealed class CommitChangesReader(IReviewSource source, HistoricalMoment moment, HistoricalComparison comparison, ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<int, HistoricalRepositoryChanges> _answers = [];

    /// <summary>The repositories that are being read, also one that is read again and keeps its failed answer until then.</summary>
    private readonly Dictionary<int, TaskCompletionSource> _asked = [];
    private Task? _first;
    private bool _isDisposed;

    public HistoricalMoment Moment { get; } = moment;
    public HistoricalComparison Comparison { get; } = comparison;

    /// <summary>What is compared, the selected commit first. Empty when nothing can be, which does not mean that nothing changed.</summary>
    public IReadOnlyList<HistoricalRange> Ranges { get; } = moment.RangesOf(comparison);

    public bool IsReading => _asked.Count > 0;

    /// <summary>A read began, or repositories answered: once for all answers that come together. Who adds a handler removes it in Dispose.</summary>
    public event Action? Changed;

    /// <summary>The repository with this id could not be read before, and now it could. Who adds a handler removes it in Dispose.</summary>
    public event Action<int>? Renewed;

    /// <summary>Null while it is read for the first time, and for a repository that takes no part.</summary>
    public HistoricalRepositoryChanges? AnswerOf(int repositoryId) => _answers.GetValueOrDefault(repositoryId);

    /// <summary>Reads everything, once. Every later call is the same read. A failure is an answer of its repository and no exception.</summary>
    public Task ReadAsync()
    {
        if (_first is not null)
            return _first;

        // Set before the read begins: who hears of the first answer can ask again.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _first = done.Task;
        _ = RunAsync();
        return _first;

        async Task RunAsync()
        {
            try
            {
                await AskAsync([.. Ranges.Select(r => r.RepositoryId)]);
            }
            finally
            {
                done.SetResult();
            }
        }
    }

    /// <summary>Asks again what could not be read.</summary>
    /// <param name="repositoryId">Null for all of them.</param>
    public Task RetryAsync(int? repositoryId = null) => _first is null
        ? ReadAsync()
        : AskAsync([.. Ranges.Select(r => r.RepositoryId).Where(id => (repositoryId ?? id) == id && !_asked.ContainsKey(id) && _answers.GetValueOrDefault(id)?.Outcome != HistoricalOutcome.Ok)]);

    /// <summary>The answer of one repository, without waiting for the others. Starts the read when nobody did. Null when it takes no part.</summary>
    /// <exception cref="MomentEndedException">This ended before the repository answered.</exception>
    public async Task<HistoricalRepositoryChanges?> GetAsync(int repositoryId, CancellationToken cancellationToken)
    {
        if (Ranges.All(r => r.RepositoryId != repositoryId))
            return null;
        _ = ReadAsync();
        if (_asked.TryGetValue(repositoryId, out var asked))
            await asked.Task.WaitAsync(cancellationToken);
        return !_isDisposed || _answers.ContainsKey(repositoryId) ? _answers[repositoryId] : throw new MomentEndedException();
    }

    private async Task AskAsync(List<int> repositories)
    {
        if (_isDisposed || repositories.Count == 0)
            return;
        var asked = repositories.ToDictionary(id => id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        foreach (var (id, answered) in asked)
            _asked[id] = answered;

        var error = "The files could not be read.";
        try
        {
            Tell();
            await using var answers = source.GetChangeTreeAsync(Moment, Comparison, repositories, _stop.Token).GetAsyncEnumerator(_stop.Token);
            List<HistoricalRepositoryChanges> together = [];
            for (var isMore = true; isMore;)
            {
                // Each time it is told, every listener makes its rows again, so a hundred repositories that are there at once are told once.
                var next = answers.MoveNextAsync();
                if (!next.IsCompleted && together.Count > 0)
                {
                    Take(together);
                    together = [];
                }

                isMore = await next;
                if (_isDisposed)
                    return;
                if (isMore)
                    together.Add(answers.Current);
            }

            Take(together);
        }
        catch (Exception) when (_isDisposed)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The files of a commit could not be read. ContextId={ContextId}", Moment.ContextId.Value);
            error = "The files could not be read. See the log for details.";
        }
        finally
        {
            // Nobody may wait for a repository that will not answer any more. Who waits when this ends is told by Dispose. One that answered here
            // can be asked again already, and that read has its own end.
            if (!_isDisposed)
                Take([.. repositories.Where(id => _asked.GetValueOrDefault(id) == asked[id]).Select(id => new HistoricalRepositoryChanges(Ranges.First(r => r.RepositoryId == id), HistoricalOutcome.Failed, [], error))]);
        }
    }

    /// <summary>One that fails is its own trouble: neither the read nor the others end with it.</summary>
    private void Tell() => Listeners.Tell(Changed, listener => listener(), logger);

    private void Take(IReadOnlyList<HistoricalRepositoryChanges> answers)
    {
        if (answers.Count == 0)
            return;

        List<int> renewed = [];
        foreach (var answer in answers)
        {
            var id = answer.Range.RepositoryId;
            if (answer.Outcome == HistoricalOutcome.Ok && _answers.TryGetValue(id, out var before) && before.Outcome != HistoricalOutcome.Ok)
                renewed.Add(id);
            _answers[id] = answer;
            if (_asked.Remove(id, out var asked))
                asked.SetResult();
        }

        Tell();
        foreach (var id in renewed)
            Listeners.Tell(Renewed, listener => listener(id), logger);
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _stop.Cancel();
        _stop.Dispose();
        foreach (var asked in _asked.Values)
            asked.SetResult();
        _asked.Clear();
    }
}
