using GrayMoon.Application.BranchActivity;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>
/// Puts the steps of all repositories into one order and cuts the result into pieces. Pure: the same timelines give the
/// same projection.
/// </summary>
public static class BranchActivityProjectionBuilder
{
    public static readonly ActivityLimits DefaultLimits = new(ChunkSteps: 512, ChunkBytes: 1024 * 1024, PathPageBytes: 1024 * 1024);

    /// <summary>Steps of one repository and author with less time between them form a group.</summary>
    private const long GroupGapSeconds = 10 * 60;

    /// <summary>Everything in a piece that is not counted for its steps, events or rows. More than it ever is.</summary>
    private const int EnvelopeBytes = 640;

    /// <summary>The names and brackets of one section of a page of paths, with room for its numbers.</summary>
    private const int SectionBytes = 90;

    /// <param name="generation">Has to be another one for other timelines.</param>
    /// <param name="repositories">Their order is the <c>repoIndex</c> of the pieces and does not influence the order of the steps.</param>
    public static BranchActivityProjection Build(string generation, IReadOnlyList<RepositoryTimeline> repositories, ActivityLimits? limits = null)
    {
        limits ??= DefaultLimits;
        var (steps, authors) = Order(repositories);
        return new BranchActivityProjection(
            generation, limits, [.. repositories], steps, authors, CutChunks(repositories, steps, authors, limits), CutPathPages(repositories, limits));
    }

    /// <summary>
    /// A fixed order over all steps: time, name of the repository, its id, position on its main line. It depends on nothing
    /// around a step, so new commits never change the order of the others. The time of a repository never goes back
    /// (<see cref="RepositoryTimeline.Time"/>), so a commit always comes after its parent, and commits of one repository
    /// that a rebase gave one date stay together. Steps without any known time come first.
    /// </summary>
    private static (ProjectedStep[] Steps, string[] Authors) Order(IReadOnlyList<RepositoryTimeline> repositories)
    {
        var order = new List<(int Repository, int Commit)>(repositories.Sum(r => r.StepCount));
        for (var i = 0; i < repositories.Count; i++)
        {
            for (var commit = 0; commit < repositories[i].StepCount; commit++)
                order.Add((i, commit));
        }

        order.Sort((a, b) =>
        {
            var (first, second) = (repositories[a.Repository], repositories[b.Repository]);
            // Null is the lowest.
            var result = Nullable.Compare(first.Time[a.Commit], second.Time[b.Commit]);
            if (result == 0)
                result = string.CompareOrdinal(first.Name, second.Name);
            if (result == 0)
                result = first.RepositoryId.CompareTo(second.RepositoryId);
            return result == 0 ? a.Commit.CompareTo(b.Commit) : result;
        });

        var steps = new ProjectedStep[order.Count];
        var authors = new Dictionary<string, int>(StringComparer.Ordinal);
        var authorNames = new List<string>();
        var (group, firstEvent) = (-1, 0);
        for (var i = 0; i < steps.Length; i++)
        {
            var (repository, commit) = order[i];
            var timeline = repositories[repository];
            var name = timeline.Commits[commit].AuthorName;
            if (!authors.TryGetValue(name, out var author))
            {
                authors.Add(name, author = authorNames.Count);
                authorNames.Add(name);
            }

            // By their own times: after a clock in the future all steps have one time on the timeline.
            var isSameGroup = i > 0 && steps[i - 1].Repository == repository && steps[i - 1].Author == author
                && Math.Abs(timeline.OwnTime[commit] - timeline.OwnTime[commit - 1] ?? long.MaxValue) < GroupGapSeconds;
            if (!isSameGroup)
                group++;
            steps[i] = new ProjectedStep(repository, commit, timeline.Time[commit], group, author, firstEvent);
            firstEvent += timeline.FirstEvent[commit + 1] - timeline.FirstEvent[commit];
        }

        return (steps, [.. authorNames]);
    }

    private static ChunkRange[] CutChunks(IReadOnlyList<RepositoryTimeline> repositories, ProjectedStep[] steps, string[] authors, ActivityLimits limits)
    {
        var chunks = new List<ChunkRange>();
        var chunk = default(ChunkRange);
        var size = (long)EnvelopeBytes;
        void Close()
        {
            chunks.Add(chunk);
            chunk = new ChunkRange(chunk.FirstStep + chunk.StepCount, 0, chunk.FirstEvent + chunk.EventCount, 0, chunk.FirstAuthor + chunk.AuthorCount, 0);
            size = EnvelopeBytes;
        }

        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            var timeline = repositories[step.Repository];
            var first = timeline.FirstEvent[step.Commit];
            var end = timeline.FirstEvent[step.Commit + 1];
            var isNewAuthor = step.Author == chunk.FirstAuthor + chunk.AuthorCount;
            var stepSize = SizeOf(step, timeline, end - first) + (isNewAuthor ? ActivityPayloadSize.Of(authors[step.Author]) + 1 : 0);
            var eventSizes = 0L;
            for (var e = first; e < end; e++)
                eventSizes += SizeOfEvent(index, timeline, e);

            // A step goes into one chunk whenever a chunk can hold it.
            if (chunk.StepCount + chunk.EventCount > 0 && (chunk.StepCount >= limits.ChunkSteps || size + stepSize + eventSizes > limits.ChunkBytes))
                Close();

            size += stepSize;
            chunk = chunk with { StepCount = chunk.StepCount + 1, AuthorCount = chunk.AuthorCount + (isNewAuthor ? 1 : 0) };
            for (var e = first; e < end; e++)
            {
                var eventSize = SizeOfEvent(index, timeline, e);
                if (size + eventSize > limits.ChunkBytes)
                    Close();
                size += eventSize;
                chunk = chunk with { EventCount = chunk.EventCount + 1 };
            }
        }

        if (chunk.StepCount + chunk.EventCount > 0)
            chunks.Add(chunk);
        return [.. chunks];
    }

    /// <summary>The entries of a step in all columns, with their commas.</summary>
    private static int SizeOf(in ProjectedStep step, RepositoryTimeline timeline, int eventCount)
    {
        const int Columns = 11;
        ref readonly var commit = ref timeline.Commits[step.Commit];
        return Columns
            + ActivityPayloadSize.Of(step.Repository)
            + ActivityPayloadSize.Of(step.Commit + 1)
            + ActivityPayloadSize.Of(commit.Sha)
            + ActivityPayloadSize.Of(step.Time)
            + ActivityPayloadSize.Of(timeline.CommittedAt[step.Commit])
            + ActivityPayloadSize.Of(step.Author)
            + ActivityPayloadSize.Of((int)commit.Flags)
            + ActivityPayloadSize.Of(step.Group)
            + ActivityPayloadSize.Of(commit.Subject)
            + ActivityPayloadSize.Of(eventCount)
            + ActivityPayloadSize.Of(commit.SideCount);
    }

    private static int SizeOfEvent(int step, RepositoryTimeline timeline, int index)
    {
        const int Columns = 5;
        return Columns
            + ActivityPayloadSize.Of(step)
            + ActivityPayloadSize.Of(timeline.EventPath[index])
            + ActivityPayloadSize.Of(timeline.EventKind[index])
            + ActivityPayloadSize.Of(timeline.EventFrom[index])
            + ActivityPayloadSize.Of(timeline.EventNet[index]);
    }

    private static PathRange[][] CutPathPages(IReadOnlyList<RepositoryTimeline> repositories, ActivityLimits limits)
    {
        var pages = new List<PathRange[]>();
        var page = new List<PathRange>();
        var size = (long)EnvelopeBytes;
        for (var repository = 0; repository < repositories.Count; repository++)
        {
            var timeline = repositories[repository];
            for (var row = 0; row < timeline.RowCount; row++)
            {
                var rowSize = 2 + ActivityPayloadSize.Of(timeline.RowParent[row]) + ActivityPayloadSize.Of(timeline.RowName[row]);
                if (page.Count > 0 && size + rowSize + (row == 0 ? SectionBytes : 0) > limits.PathPageBytes)
                {
                    pages.Add([.. page]);
                    page.Clear();
                    size = EnvelopeBytes;
                }

                if (row == 0 || page.Count == 0)
                {
                    page.Add(new PathRange(repository, row, 0));
                    size += SectionBytes;
                }

                size += rowSize;
                page[^1] = page[^1] with { RowCount = page[^1].RowCount + 1 };
            }
        }

        if (page.Count > 0)
            pages.Add([.. page]);
        return [.. pages];
    }
}
