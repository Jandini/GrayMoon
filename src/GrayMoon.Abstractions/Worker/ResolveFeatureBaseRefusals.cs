namespace GrayMoon.Abstractions.Worker;

/// <summary>Why the Worker's <see cref="WorkerHubMethods.ResolveFeatureBase"/> gave no base commit.</summary>
public static class ResolveFeatureBaseRefusals
{
    /// <summary>A branch with the name of the Feature, or one git cannot hold next to it, exists already.</summary>
    public const string Collision = "Collision";

    /// <summary><c>origin</c> could not be asked. A branch that <c>origin</c> does not have is an answer, not this.</summary>
    public const string FetchFailed = "FetchFailed";

    /// <summary>GrayMoon has no connector token for the repository, so <c>origin</c> was not asked. A retry changes nothing.</summary>
    public const string NoToken = "NoToken";

    /// <summary>The parent branch is only local and has commits that no branch on <c>origin</c> has. Nothing was pushed.</summary>
    public const string UnpushedCommits = "UnpushedCommits";

    /// <summary>The parent branch is only local and the request does not allow its publication. Nothing was pushed.</summary>
    public const string PublicationRequired = "PublicationRequired";

    /// <summary>The repository could not be read, or the publication failed; the response carries the reason.</summary>
    public const string Failed = "Failed";
}
