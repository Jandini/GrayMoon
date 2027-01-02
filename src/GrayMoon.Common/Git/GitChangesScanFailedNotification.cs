using System.Text.Json.Serialization;

namespace GrayMoon.Common.Git;

/// <summary>
/// One failed read of the Git status of a checkout. Payload of the Worker to App <c>GitChangesScanFailed</c> SignalR push (see
/// <c>WorkerHubMethods.GitChangesScanFailed</c> in GrayMoon.Abstractions). The App makes one itself for a read that got no answer.
/// </summary>
public sealed class GitChangesScanFailedNotification
{
    [JsonPropertyName("workspaceId")]
    public int WorkspaceId { get; init; }

    [JsonPropertyName("repositoryId")]
    public int RepositoryId { get; init; }

    /// <summary>Absolute checkout/worktree path that could not be read; the App attributes it to a Feature context.</summary>
    [JsonPropertyName("repositoryPath")]
    public string? RepositoryPath { get; init; }

    /// <summary>From the same sequence as <see cref="GitChangeSnapshot.Version"/>: it orders the failure among the snapshots of the checkout.</summary>
    [JsonPropertyName("version")]
    public long Version { get; init; }

    /// <summary>For example one of <see cref="GitChangesScanErrorCodes"/>.</summary>
    [JsonPropertyName("errorCode")]
    public required string ErrorCode { get; init; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; init; }
}

/// <summary>The codes of a failed read that the App itself uses. It stores and shows each other code as it is.</summary>
public static class GitChangesScanErrorCodes
{
    /// <summary>The folder is not there, or is no repository.</summary>
    public const string RepositoryNotFound = "RepositoryNotFound";

    /// <summary>The App asked for a read and got no answer: a time limit, or an error on the way.</summary>
    public const string NoAnswer = "NoAnswer";

    /// <summary>The Worker stopped a scan of its own at the time limit.</summary>
    public const string ScanTimedOut = "ScanTimedOut";

    /// <summary>Whether the read ended without a word of Git or the Worker about the repository, so that the next one can be good.</summary>
    public static bool IsWithoutAnswer(string errorCode) => errorCode is NoAnswer or ScanTimedOut;
}
