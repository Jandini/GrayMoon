using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Components.Changes;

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

    /// <summary>A read began, or a repository answered. Who adds a handler removes it in Dispose.</summary>
    public event Action? Changed;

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
            await AskAsync([.. Ranges.Select(r => r.RepositoryId)]);
            done.SetResult();
        }
    }

    /// <summary>Asks again what could not be read.</summary>
    /// <param name="repositoryId">Null for all of them.</param>
    public Task RetryAsync(int? repositoryId = null) => _first is null
        ? ReadAsync()
        : AskAsync([.. Ranges.Select(r => r.RepositoryId).Where(id => (repositoryId ?? id) == id && !_asked.ContainsKey(id) && _answers.GetValueOrDefault(id)?.Outcome != HistoricalOutcome.Ok)]);

    /// <summary>The answer of one repository, without waiting for the others. Starts the read when nobody did. Null when it takes no part.</summary>
    public async Task<HistoricalRepositoryChanges?> GetAsync(int repositoryId, CancellationToken cancellationToken)
    {
        if (Ranges.All(r => r.RepositoryId != repositoryId))
            return null;
        _ = ReadAsync();
        if (_asked.TryGetValue(repositoryId, out var asked))
            await asked.Task.WaitAsync(cancellationToken);
        return _answers[repositoryId];
    }

    private async Task AskAsync(List<int> repositories)
    {
        if (_isDisposed || repositories.Count == 0)
            return;
        foreach (var id in repositories)
            _asked[id] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Changed?.Invoke();

        var error = "The files could not be read.";
        try
        {
            await foreach (var answer in source.GetChangeTreeAsync(Moment, Comparison, repositories, _stop.Token))
            {
                if (_isDisposed)
                    return;
                Take(answer);
            }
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

        // Nobody may wait for a repository that will not answer any more.
        foreach (var id in repositories.Where(_asked.ContainsKey))
            Take(new(Ranges.First(r => r.RepositoryId == id), HistoricalOutcome.Failed, [], error));
    }

    private void Take(HistoricalRepositoryChanges answer)
    {
        var id = answer.Range.RepositoryId;
        _answers[id] = answer;
        if (_asked.Remove(id, out var asked))
            asked.SetResult();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _stop.Cancel();
        _stop.Dispose();
        foreach (var asked in _asked.Values)
            asked.SetCanceled(CancellationToken.None);
        _asked.Clear();
    }
}
