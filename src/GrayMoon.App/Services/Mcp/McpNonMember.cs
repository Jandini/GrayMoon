using System.Text.Json.Serialization;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

public sealed record McpNamedRepository(int Id, string Name);

/// <summary>A repository of the Workspace that is not a member of the Feature: what it is to it, and what to do next.</summary>
/// <param name="State">absent, admitting, needs_repair or leaving.</param>
/// <param name="Error">What stopped its last addition or Repair.</param>
/// <param name="NextAction">The wire name of a <see cref="McpNextAction"/>.</param>
public sealed record McpNonMember(int Id, string Name, string State, string? Error, string Message, string NextAction,
    [property: JsonIgnore] RepositoryNotInFeatureException Reason)
{
    public const string AddTool = "gm_feature_add_repositories";

    [JsonIgnore]
    public bool IsAbsent => Reason.Membership == FeatureRepositoryMembership.Absent;

    public static McpNonMember Of(int repositoryId, RepositoryNotInFeatureException reason, string? lastError)
    {
        var next = NextActionOf(reason);
        return new McpNonMember(
            repositoryId, reason.RepositoryName, McpResult.Name(reason.Membership), lastError,
            next == McpNextAction.Repair ? $"{reason.Message} Call gm_feature_repair with this contextId." : reason.Message, McpResult.Name(next), reason);
    }

    /// <summary>The refusal of a call that names these repositories. What has to come first gives the code and the next action.</summary>
    public static CallToolResult Refuse(IReadOnlyList<McpNonMember> nonMembers, string nothingDone)
    {
        var next = FeatureAddRepositoriesTool.FirstOf(nonMembers.Select(n => NextActionOf(n.Reason)).ToHashSet());
        var first = nonMembers.First(n => NextActionOf(n.Reason) == next);
        var message = nonMembers.Count == 1 ? first.Message : $"{nonMembers.Count} of the named repositories are not usable in this Feature. {first.Message}";
        return McpResult.Refused(first.Reason.Code, next, message + nothingDone, new { repositories = nonMembers });
    }

    /// <summary>The absent repositories that the repositories of an Update depend on, for its receipt.</summary>
    public static IEnumerable<OperationTargetResult> TargetsOf(DependencyUpdateRunResult? update) =>
        (update?.AbsentDependencies ?? []).Select(a => new OperationTargetResult(a.RepositoryName, OperationOutcomeStatus.Skipped, a.Message)
        {
            Detail = new OperationTargetDetail(a.RepositoryId) { Reason = RepositoryNotInFeatureException.NotInFeatureCode },
        });

    private static McpNextAction NextActionOf(RepositoryNotInFeatureException reason) => reason.Membership switch
    {
        FeatureRepositoryMembership.Absent or FeatureRepositoryMembership.Admitting => McpNextAction.AddRepositories,
        // Repair refuses a Feature whose removal did not finish, and only a person removes one.
        FeatureRepositoryMembership.NeedsRepair => reason.IsRemovalIncomplete ? McpNextAction.AskUser : McpNextAction.Repair,
        FeatureRepositoryMembership.Leaving => McpNextAction.AskUser,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason.Membership, "A member has nothing to do."),
    };
}

/// <summary>
/// The first repositories of a list that can be long. A cut list never reads as the whole: its count is that of all of them,
/// and the ids of the rest are named, so the caller can ask about them with <c>repositoryIds</c>.
/// </summary>
/// <param name="MoreIds">The ids that are not shown; null when all are.</param>
public sealed record McpCutList<T>(IReadOnlyList<T> Shown, int Count, IReadOnlyList<int>? MoreIds)
{
    public static McpCutList<T> Of(IReadOnlyList<T> all, Func<T, int> idOf) => new(
        [.. all.Take(McpCutList.Shown)], all.Count, all.Count > McpCutList.Shown ? [.. all.Skip(McpCutList.Shown).Select(idOf)] : null);
}

public static class McpCutList
{
    public const int Shown = 20;

    public const string Note = "A list with MoreIds shows its first 20 only. Pass the other ids as repositoryIds to read about them.";

    /// <summary>The note of an answer in which at least one list is cut; else null.</summary>
    public static string? NoteFor(params IReadOnlyList<int>?[] moreIds) => moreIds.Any(m => m is not null) ? Note : null;
}

/// <summary>What a Feature lacks, for an answer about all of it. Each part is null when there is nothing to say, as in a Feature with every repository.</summary>
/// <param name="AbsentRepositories">Not an error: the Feature was made without them. Cut as <see cref="McpCutList{T}"/> says.</param>
/// <param name="UnfinishedRepositories">They have a place in the Feature and no usable worktree.</param>
public sealed record McpFeatureGaps(
    IReadOnlyList<McpNamedRepository>? AbsentRepositories, int? AbsentCount, IReadOnlyList<int>? AbsentMoreIds, string? AddAbsentWith, IReadOnlyList<McpNonMember>? UnfinishedRepositories)
{
    public static McpFeatureGaps Of(IReadOnlyList<McpNonMember> nonMembers)
    {
        var absent = McpCutList<McpNamedRepository>.Of([.. nonMembers.Where(n => n.IsAbsent).Select(n => new McpNamedRepository(n.Id, n.Name))], n => n.Id);
        var unfinished = nonMembers.Where(n => !n.IsAbsent).ToList();
        return new McpFeatureGaps(
            absent.Count == 0 ? null : absent.Shown,
            absent.Count == 0 ? null : absent.Count,
            absent.MoreIds,
            absent.Count == 0 ? null : McpNonMember.AddTool,
            unfinished.Count == 0 ? null : unfinished);
    }
}
