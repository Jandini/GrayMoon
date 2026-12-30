namespace GrayMoon.App.Services.Ci;

/// <summary>
/// The state of a run, a job or a whole commit in any CI system. Every provider maps its own words to these, so nothing
/// above <see cref="IWorkspaceCiProvider"/> knows which system answered.
/// </summary>
public enum CiState
{
    /// <summary>The provider did not answer, or answered something this build does not know. Never read as green.</summary>
    Unknown,

    /// <summary>No run is expected for the commit: no pipeline is defined, or none starts on a push to the branch.</summary>
    None,

    /// <summary>No run exists for the commit yet, and one may still start.</summary>
    NotStarted,

    Queued,
    Running,

    /// <summary>The run waits for a person in the CI system (a protected environment, a manual gate).</summary>
    WaitingForPerson,

    Passed,
    Failed,
    Cancelled,
    Skipped,
}

/// <summary>The commit a caller asks about. The provider finds the repository and its connector itself.</summary>
public sealed record CiCommitQuery(int RepositoryId, string Branch, string Commit);

/// <summary>One run (GitHub Actions workflow run, GitLab pipeline, Azure DevOps build) of a commit. Ids are opaque to callers.</summary>
public sealed record CiRun(string Id, string Name, CiState State, string? Url);

/// <summary>
/// What CI says about one commit: its latest run per pipeline and the state of them together.
/// <paramref name="Detail"/> says why when there is no run or no answer.
/// </summary>
/// <param name="NoAnswer">
/// The provider did not answer this read, so the next one may. <see cref="CiState.Unknown"/> alone does not say that: a
/// missing connector and a conclusion this build does not know give it too.
/// </param>
public sealed record CiCommitStatus(CiState State, IReadOnlyList<CiRun> Runs, string? Detail = null, bool NoAnswer = false)
{
    public static CiCommitStatus WithoutAnswer(string detail) => new(CiState.Unknown, [], detail, NoAnswer: true);

    public static CiCommitStatus Unknown(string detail) => new(CiState.Unknown, [], detail);

    public static CiCommitStatus Of(IReadOnlyList<CiRun> runs) => new(CiStates.Combine(runs.Select(r => r.State)), runs);
}

/// <summary>
/// One failed job. <paramref name="Log"/> holds the lines of its failed part without the provider's own markup
/// (timestamps, group markers); null when the provider has no log for it.
/// </summary>
public sealed record CiJobFailure(string Id, string Name, string? Step, IReadOnlyList<string>? Log);

public static class CiStates
{
    /// <summary>The state can still change without a new commit, so waiting makes sense.</summary>
    public static bool IsPending(CiState state) => state is CiState.NotStarted or CiState.Queued or CiState.Running;

    /// <summary>
    /// The state of several runs together, worst first: one failure decides at once, anything unfinished comes before a
    /// result, and an unknown run is never hidden behind a passed one.
    /// </summary>
    public static CiState Combine(IEnumerable<CiState> states)
    {
        var all = states.ToHashSet();
        CiState[] order =
        [
            CiState.Failed, CiState.WaitingForPerson, CiState.Running, CiState.Queued, CiState.NotStarted,
            CiState.Unknown, CiState.Cancelled, CiState.Passed, CiState.Skipped, CiState.None,
        ];
        return all.Count == 0 ? CiState.None : order.First(all.Contains);
    }
}
