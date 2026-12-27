using GrayMoon.Application.BranchActivity;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>One step of the Workspace: one repository moves to its next commit.</summary>
/// <param name="Commit">Index in <see cref="RepositoryTimeline.Commits"/>.</param>
/// <param name="FirstEvent">Counted over the events of all steps.</param>
internal readonly record struct ProjectedStep(int Repository, int Commit, long? Time, int Group, int Author, int FirstEvent);

internal readonly record struct ChunkRange(int FirstStep, int StepCount, int FirstEvent, int EventCount, int FirstAuthor, int AuthorCount);

internal readonly record struct PathRange(int Repository, int FirstRow, int RowCount);

/// <summary>
/// The story of all repositories of a context in one order, cut into the pieces the browser asks for. Immutable; a piece
/// is written only when it is asked for.
/// </summary>
public sealed class BranchActivityProjection
{
    internal BranchActivityProjection(
        string generation, ActivityLimits limits, RepositoryTimeline[] repositories, ProjectedStep[] steps, string[] authors, ChunkRange[] chunks, PathRange[][] pathPages)
    {
        Generation = generation;
        Limits = limits;
        Repositories = repositories;
        Steps = steps;
        Authors = authors;
        Chunks = chunks;
        PathPages = pathPages;
        EventCount = repositories.Sum(r => r.EventCount);
        Weight = 1000 + repositories.Sum(r => r.Weight) + steps.Length * 48L + authors.Sum(a => 40L + a.Length * 2);
    }

    /// <summary>Equal generations mean equal pieces.</summary>
    public string Generation { get; }
    public ActivityLimits Limits { get; }
    public IReadOnlyList<RepositoryTimeline> Repositories { get; }
    public int EventCount { get; }
    public int StepCount => Steps.Length;
    public int ChunkCount => Chunks.Length;
    public int PathPageCount => PathPages.Length;
    internal ProjectedStep[] Steps { get; }
    internal string[] Authors { get; }
    internal ChunkRange[] Chunks { get; }
    internal PathRange[][] PathPages { get; }

    /// <summary>About how many bytes this holds in memory.</summary>
    internal long Weight { get; }

    /// <summary>The page on which the rows of each repository start; null without rows.</summary>
    public int?[] FirstPathPages()
    {
        var first = new int?[Repositories.Count];
        for (var page = 0; page < PathPages.Length; page++)
        {
            foreach (var range in PathPages[page])
                first[range.Repository] ??= page;
        }

        return first;
    }

    /// <summary>Null when there is no such page.</summary>
    public ActivityPathPage? PathPage(int page) => page < 0 || page >= PathPages.Length ? null : new ActivityPathPage
    {
        ProjectionGeneration = Generation,
        Page = page,
        PageCount = PathPages.Length,
        Sections = Array.ConvertAll(PathPages[page], range => new ActivityPathSection
        {
            RepoIndex = range.Repository,
            FirstRow = range.FirstRow,
            ParentIndex = new ArraySegment<int>(Repositories[range.Repository].RowParent, range.FirstRow, range.RowCount),
            Name = new ArraySegment<string>(Repositories[range.Repository].RowName, range.FirstRow, range.RowCount),
        }),
    };

    /// <summary>Null when there is no such chunk.</summary>
    public ActivityEventChunk? Chunk(int chunk)
    {
        if (chunk < 0 || chunk >= Chunks.Length)
            return null;

        var range = Chunks[chunk];
        var steps = Steps.AsSpan(range.FirstStep, range.StepCount).ToArray();
        TimelineCommit CommitOf(ProjectedStep step) => Repositories[step.Repository].Commits[step.Commit];

        var stepIndex = new int[range.EventCount];
        var pathIndex = new int[range.EventCount];
        var kind = new int[range.EventCount];
        var from = new int[range.EventCount];
        var net = new int[range.EventCount];
        // The first event can belong to a step of a chunk before this one.
        var step = Array.FindLastIndex(Steps, s => s.FirstEvent <= range.FirstEvent);
        for (var i = 0; i < range.EventCount; i++)
        {
            while (step + 1 < Steps.Length && Steps[step + 1].FirstEvent <= range.FirstEvent + i)
                step++;
            var repository = Repositories[Steps[step].Repository];
            var own = repository.FirstEvent[Steps[step].Commit] + range.FirstEvent + i - Steps[step].FirstEvent;
            stepIndex[i] = step;
            pathIndex[i] = repository.EventPath[own];
            kind[i] = repository.EventKind[own];
            from[i] = repository.EventFrom[own];
            net[i] = repository.EventNet[own];
        }

        return new ActivityEventChunk
        {
            ProjectionGeneration = Generation,
            Chunk = chunk,
            ChunkCount = Chunks.Length,
            FirstStep = range.FirstStep,
            FirstEvent = range.FirstEvent,
            FirstAuthor = range.FirstAuthor,
            Authors = new ArraySegment<string>(Authors, range.FirstAuthor, range.AuthorCount),
            Steps = new ActivitySteps
            {
                RepoIndex = Array.ConvertAll(steps, s => s.Repository),
                SpineIndex = Array.ConvertAll(steps, s => s.Commit + 1),
                Sha = Array.ConvertAll(steps, s => CommitOf(s).Sha),
                Time = Array.ConvertAll(steps, s => s.Time),
                CommittedAt = Array.ConvertAll(steps, s => Repositories[s.Repository].CommittedAt[s.Commit]),
                AuthorIndex = Array.ConvertAll(steps, s => s.Author),
                Flags = Array.ConvertAll(steps, s => (int)CommitOf(s).Flags),
                GroupId = Array.ConvertAll(steps, s => s.Group),
                Subject = Array.ConvertAll(steps, s => CommitOf(s).Subject),
                EventCount = Array.ConvertAll(steps, EventCountOf),
                SideCount = Array.ConvertAll(steps, s => CommitOf(s).SideCount),
            },
            Events = new ActivityEvents { StepIndex = stepIndex, PathIndex = pathIndex, Kind = kind, FromPathIndex = from, NetAfter = net },
        };
    }

    private int EventCountOf(ProjectedStep step)
    {
        var firstEvent = Repositories[step.Repository].FirstEvent;
        return firstEvent[step.Commit + 1] - firstEvent[step.Commit];
    }
}
