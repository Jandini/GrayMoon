using GrayMoon.Application.BranchActivity;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>What is known about one path at the current position.</summary>
/// <param name="Net">The path compared with the tree at the start.</param>
/// <param name="Count">Events of the file that is or was last at the path, those before a rename included. 0 after it was renamed away.</param>
/// <param name="Lineage">
/// Which file it is: the number of the event that began it. It stays the same across renames, so two paths at two
/// positions with one lineage are one file. -1 when no file is known here.
/// </param>
internal readonly record struct ActivityPathState(ActivityNetState Net, int Count, int Lineage)
{
    /// <summary>0 to 4 for the heat of a node. It counts events and says nothing about their size or quality.</summary>
    public int Intensity => Count switch { 0 => 0, 1 => 1, <= 3 => 2, <= 7 => 3, _ => 4 };
}

/// <summary>
/// Turns the events of the payload into the state of every path at any position, for the comparison with Git. The product
/// does this in the browser (<c>wwwroot/js/activity</c>); the fixtures in <c>Fixtures/BranchActivity</c> hold both to the
/// same rules.
/// </summary>
/// <remarks>
/// For each event, in order, with <c>path</c>, <c>from</c> and the number of the event:
/// <list type="number">
/// <item>Renamed: <c>path</c> takes the lineage of <c>from</c> (a new one when <c>from</c> has none) and its count.
/// <c>from</c> loses both. Its net state becomes Transient when it was Added or Transient, else Deleted.</item>
/// <item>Copied: <c>path</c> begins a new lineage with count 0.</item>
/// <item>Every other kind: a path without a lineage begins a new one with count 0. A path that was deleted keeps the one it
/// had, so a file that is deleted and added again stays one file.</item>
/// <item>The count of <c>path</c> goes up by one, and its net state is <c>netAfter</c>.</item>
/// </list>
/// The order of the events of one step makes no difference.
/// </remarks>
internal sealed class BranchActivityReducer
{
    public const int DefaultCheckpointInterval = 256;

    private readonly int _interval;
    private readonly int[] _firstRow;
    private readonly List<(int Repository, int Spine, int FirstEvent)> _steps = [];
    private readonly List<(int Row, int From, ActivityEventKind Kind, ActivityNetState Net)> _events = [];
    private readonly List<(int[] Vector, ActivityPathState[] Paths)> _checkpoints = [];
    private readonly int[] _vector;
    private readonly ActivityPathState[] _paths;
    private int _announcedEvents;

    /// <param name="chunks">All chunks of one generation, in order.</param>
    public BranchActivityReducer(ActivityManifest manifest, IReadOnlyList<ActivityEventChunk> chunks, int checkpointInterval = DefaultCheckpointInterval)
    {
        if (chunks.Count != manifest.ChunkCount || chunks.Any(c => c.ProjectionGeneration != manifest.ProjectionGeneration))
            throw new ArgumentException("The chunks are not those of the manifest.", nameof(chunks));

        _interval = checkpointInterval;
        _firstRow = new int[manifest.Repositories.Count + 1];
        for (var r = 0; r < manifest.Repositories.Count; r++)
            _firstRow[r + 1] = _firstRow[r] + manifest.Repositories[r].PathCount;
        _vector = new int[manifest.Repositories.Count];
        _paths = new ActivityPathState[_firstRow[^1]];
        Array.Fill(_paths, Nothing);

        foreach (var chunk in chunks)
            Decode(chunk);
        if (_steps.Count != manifest.StepCount || _events.Count != _announcedEvents)
            throw new ArgumentException("The chunks do not hold every step and event.", nameof(chunks));
        for (var i = 0; i < _steps.Count; i++)
        {
            if (i % _interval == 0)
                _checkpoints.Add(([.. _vector], [.. _paths]));
            Apply(i);
        }

        Position = _steps.Count;
    }

    private static ActivityPathState Nothing => new(ActivityNetState.Untouched, 0, -1);

    public int StepCount => _steps.Count;

    /// <summary>Steps applied: 0 is the start, <see cref="StepCount"/> the end.</summary>
    public int Position { get; private set; }

    /// <summary>The moment: how many steps of its own each repository has taken.</summary>
    public IReadOnlyList<int> Vector => _vector;

    public ActivityPathState this[int repoIndex, int row] => _paths[_firstRow[repoIndex] + row];

    public void Seek(int position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position, StepCount);
        var nearest = Math.Min(position / _interval, _checkpoints.Count - 1);
        if (position < Position || nearest * _interval > Position)
        {
            var (vector, paths) = _checkpoints[nearest];
            vector.CopyTo(_vector, 0);
            paths.CopyTo(_paths, 0);
            Position = nearest * _interval;
        }

        while (Position < position)
            Apply(Position++);
    }

    private void Decode(ActivityEventChunk chunk)
    {
        var (steps, events) = (chunk.Steps, chunk.Events);
        if (chunk.FirstStep != _steps.Count || chunk.FirstEvent != _events.Count)
            throw new ArgumentException("A chunk is missing or not in order.", nameof(chunk));

        for (var i = 0; i < steps.Sha.Count; i++)
        {
            _steps.Add((steps.RepoIndex[i], steps.SpineIndex[i], _announcedEvents));
            _announcedEvents += steps.EventCount[i];
        }

        for (var i = 0; i < events.StepIndex.Count; i++)
        {
            var offset = _firstRow[_steps[events.StepIndex[i]].Repository];
            var from = events.FromPathIndex[i];
            _events.Add((offset + events.PathIndex[i], from < 0 ? -1 : offset + from, (ActivityEventKind)events.Kind[i], (ActivityNetState)events.NetAfter[i]));
        }
    }

    private void Apply(int step)
    {
        var (repository, spine, first) = _steps[step];
        var end = step + 1 < _steps.Count ? _steps[step + 1].FirstEvent : _events.Count;
        _vector[repository] = spine;
        for (var number = first; number < end; number++)
        {
            var (row, from, kind, net) = _events[number];
            var file = kind switch
            {
                ActivityEventKind.Renamed => _paths[from],
                ActivityEventKind.Copied => Nothing,
                _ => _paths[row],
            };
            if (kind == ActivityEventKind.Renamed)
            {
                var wasAdded = file.Net is ActivityNetState.Added or ActivityNetState.Transient;
                _paths[from] = Nothing with { Net = wasAdded ? ActivityNetState.Transient : ActivityNetState.Deleted };
            }

            _paths[row] = new ActivityPathState(net, file.Count + 1, file.Lineage < 0 ? number : file.Lineage);
        }
    }
}
