using GrayMoon.App.Models;

namespace GrayMoon.App.Tests.Operations;

/// <summary>What GitHub permits, for the fakes of the merge run and the merge tools: every method, with squash as the default.</summary>
internal static class TestMergeMethods
{
    public static readonly MergeMethodOptions All = new([MergeMethod.Merge, MergeMethod.Squash, MergeMethod.Rebase], MergeMethod.Squash, RulesRead: true);

    public static MergeMethodOptions Only(MergeMethod method) => new([method], method, RulesRead: true);

    public static IReadOnlyDictionary<int, MergeMethodOptions> Answer(
        IReadOnlyList<MergeMethodRequest> requests, IReadOnlyDictionary<int, MergeMethodOptions>? special = null) =>
        requests.ToDictionary(r => r.RepositoryId, r => special is not null && special.TryGetValue(r.RepositoryId, out var options) ? options : All);

    public static IReadOnlyDictionary<int, MergeMethod> Methods(IEnumerable<int> repositoryIds, MergeMethod method) =>
        repositoryIds.ToDictionary(id => id, _ => method);
}
