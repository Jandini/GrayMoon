using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>A repository of the context with what is stored about its history.</summary>
/// <param name="History">Null when Activity never looked at it.</param>
public sealed record ActivityRepositoryRow(int RepositoryId, string Name, bool IsReference, WorkspaceGitContextBranchHistory? History);

/// <summary>How the repositories depend on each other today. Where to place them, never what a commit did.</summary>
public sealed record ActivityTopology(IReadOnlyDictionary<int, int?> Levels, ILookup<int, int> DependsOn)
{
    public static ActivityTopology None { get; } = new(new Dictionary<int, int?>(), Array.Empty<int>().ToLookup(i => i));
}

public static class BranchActivityManifest
{
    /// <param name="rows">In the order of <see cref="BranchActivityProjection.Repositories"/>.</param>
    /// <param name="hasUnstoredRead"><see cref="IBranchHistoryCache.HasUnstoredRead"/>.</param>
    public static ActivityManifest Create(
        int workspaceId, int contextId, IReadOnlyList<ActivityRepositoryRow> rows, BranchActivityProjection projection, ActivityTopology topology, Predicate<BranchHistoryKey>? hasUnstoredRead = null)
    {
        var known = rows.Select(r => r.RepositoryId).ToHashSet();
        var firstPages = projection.FirstPathPages();
        return new ActivityManifest
        {
            WorkspaceId = workspaceId,
            ContextId = contextId,
            ProjectionGeneration = projection.Generation,
            Repositories = rows.Select((row, index) => Describe(row, projection.Repositories[index], firstPages[index], topology, known, hasUnstoredRead)).ToList(),
            StepCount = projection.StepCount,
            EventCount = projection.EventCount,
            ChunkCount = projection.ChunkCount,
            PathPageCount = projection.PathPageCount,
            Limits = projection.Limits,
        };
    }

    private static ActivityRepository Describe(
        ActivityRepositoryRow row, RepositoryTimeline timeline, int? firstPage, ActivityTopology topology, HashSet<int> known, Predicate<BranchHistoryKey>? hasUnstoredRead)
    {
        var history = row.History;
        // Before the first answer the columns hold their defaults, and the default of the coverage says "complete".
        var isAnswered = history is not null && (history.Generation > 0 || history.Coverage != GitHistoryCoverage.Complete);
        var condition = BranchHistoryCondition.Of(
            history?.State, history?.LastError, history is not null && hasUnstoredRead?.Invoke(new BranchHistoryKey(history.WorkspaceFeatureContextId, history.WorkspaceRepositoryId)) == true);
        return new ActivityRepository
        {
            Id = row.RepositoryId,
            Name = row.Name,
            IsReference = row.IsReference,
            State = condition.State.ToString(),
            Coverage = isAnswered ? history!.Coverage.ToString() : null,
            Policy = isAnswered ? history!.RangePolicy.ToString() : null,
            Reason = history?.Reason,
            Error = condition.Error,
            Branch = history?.BranchName,
            ParentRef = history?.ParentRef,
            ParentSource = isAnswered ? history!.ParentSource.ToString() : null,
            TipSha = history?.TipSha,
            AnchorSha = history?.AnchorSha,
            SpineCount = timeline.StepCount,
            SideCount = timeline.SideCount,
            PathCount = timeline.RowCount,
            PathPage = firstPage,
            Level = topology.Levels.GetValueOrDefault(row.RepositoryId),
            DependsOn = topology.DependsOn[row.RepositoryId].Where(known.Contains).Distinct().Order().ToList(),
        };
    }
}
