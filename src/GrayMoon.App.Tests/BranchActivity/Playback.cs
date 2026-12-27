using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Application.BranchActivity;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// Plays a projection as the browser does: from the manifest, the pages of paths and the chunks alone. Nothing here
/// looks into the projection.
/// </summary>
internal sealed class Playback
{
    private readonly List<List<string>> _paths;

    public Playback(ActivityManifest manifest, IReadOnlyList<ActivityPathPage> pages, IReadOnlyList<ActivityEventChunk> chunks, int checkpointInterval = 256)
    {
        Manifest = manifest;
        Chunks = chunks;
        _paths = manifest.Repositories.Select(_ => new List<string>()).ToList();
        foreach (var section in pages.SelectMany(p => p.Sections))
        {
            var rows = _paths[section.RepoIndex];
            Assert.Equal(rows.Count, section.FirstRow);
            for (var i = 0; i < section.Name.Count; i++)
                rows.Add(section.ParentIndex[i] < 0 ? section.Name[i] : rows[section.ParentIndex[i]] + "/" + section.Name[i]);
        }

        Assert.Equal(manifest.Repositories.Select(r => r.PathCount), _paths.Select(p => p.Count));
        Reducer = new BranchActivityReducer(manifest, chunks, checkpointInterval);
    }

    public ActivityManifest Manifest { get; }
    public IReadOnlyList<ActivityEventChunk> Chunks { get; }
    public BranchActivityReducer Reducer { get; }

    public static Playback Of(IReadOnlyList<RepositoryTimeline> timelines, ActivityLimits? limits = null, int checkpointInterval = 256) =>
        Of(BranchActivityProjectionBuilder.Build("g", timelines, limits), checkpointInterval);

    public static Playback Of(BranchActivityProjection projection, int checkpointInterval = 256)
    {
        var rows = projection.Repositories.Select(r => new ActivityRepositoryRow(r.RepositoryId, r.Name, false, null)).ToList();
        return new Playback(BranchActivityManifest.Create(1, 1, rows, projection, ActivityTopology.None), PagesOf(projection), ChunksOf(projection), checkpointInterval);
    }

    public static List<ActivityPathPage> PagesOf(BranchActivityProjection projection) =>
        Enumerable.Range(0, projection.PathPageCount).Select(p => projection.PathPage(p)!).ToList();

    public static List<ActivityEventChunk> ChunksOf(BranchActivityProjection projection) =>
        Enumerable.Range(0, projection.ChunkCount).Select(c => projection.Chunk(c)!).ToList();

    /// <summary>The state of every touched path of a repository at the current position.</summary>
    public SortedDictionary<string, ActivityPathState> Touched(int repoIndex)
    {
        var result = new SortedDictionary<string, ActivityPathState>(StringComparer.Ordinal);
        for (var row = 0; row < _paths[repoIndex].Count; row++)
        {
            if (Reducer[repoIndex, row] is { Net: not ActivityNetState.Untouched } state)
                result.Add(_paths[repoIndex][row], state);
        }

        return result;
    }

    /// <summary><c>path net count lineage</c> of every touched path of the first repository after a number of steps.</summary>
    public string[] At(int position, int repoIndex = 0)
    {
        Reducer.Seek(position);
        return Touched(repoIndex).Select(p => $"{p.Key} {p.Value.Net} {p.Value.Count} {p.Value.Lineage}").ToArray();
    }

    public string PathOf(int repoIndex, int row) => _paths[repoIndex][row];

    /// <summary>One column of the steps over all chunks.</summary>
    public List<T> Steps<T>(Func<ActivitySteps, IReadOnlyList<T>> column) => Chunks.SelectMany(c => column(c.Steps)).ToList();

    public List<T> Events<T>(Func<ActivityEvents, IReadOnlyList<T>> column) => Chunks.SelectMany(c => column(c.Events)).ToList();
}
