namespace GrayMoon.Abstractions.Worker;

/// <summary>What the Worker's <see cref="WorkerHubMethods.PublishBranchName"/> found or did.</summary>
public static class PublishBranchNameVerdicts
{
    /// <summary>The repository has no <c>origin</c>: there is nothing to publish to.</summary>
    public const string NoRemote = "NoRemote";

    /// <summary>The branch is on <c>origin</c>, with whatever commits it has there. Nothing was pushed.</summary>
    public const string AlreadyOnRemote = "AlreadyOnRemote";

    /// <summary>Inspection only: the branch is not on <c>origin</c>, and <c>origin</c> already has all of its commits.</summary>
    public const string NeedsPublication = "NeedsPublication";

    /// <summary>The branch name was created on <c>origin</c> at the inspected commit.</summary>
    public const string Published = "Published";

    /// <summary>The branch is not on <c>origin</c> and has commits that no <c>origin</c> branch has. Nothing was pushed.</summary>
    public const string UnpushedCommits = "UnpushedCommits";

    /// <summary>The local branch is no longer at the expected commit, or no longer exists. Nothing was pushed.</summary>
    public const string Moved = "Moved";

    /// <summary>Somebody created the branch on <c>origin</c> after the inspection. It was left as it is there.</summary>
    public const string RemoteChanged = "RemoteChanged";

    /// <summary>The question could not be answered, or the push failed; the response carries the reason.</summary>
    public const string Failed = "Failed";
}
