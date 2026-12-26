using System.Text.Json.Serialization;
using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class GetGitBranchHistoryResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("history")]
    public GitBranchHistory? History { get; set; }
}

public sealed class CompareGitRevisionsResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>One of <see cref="GitRevisionErrorCodes"/>, or null.</summary>
    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("comparison")]
    public GitRevisionComparison? Comparison { get; set; }
}

public sealed class GetGitRevisionFileDiffResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>One of <see cref="GitRevisionErrorCodes"/>, or null.</summary>
    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("diff")]
    public GitRevisionFileDiff? Diff { get; set; }
}

public sealed class GetGitRevisionTreeResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>One of <see cref="GitRevisionErrorCodes"/>, or null.</summary>
    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("page")]
    public GitRevisionTreePage? Page { get; set; }
}

public sealed class GetGitRevisionFileResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>One of <see cref="GitRevisionErrorCodes"/>, or null.</summary>
    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("contentBase64")]
    public string? ContentBase64 { get; set; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }
}

public sealed class QueryCodeSymbolsResponse : ICommandOutcome
{
    /// <summary>True also when CodeGraph is not there: that is an answer, see <see cref="Outcome"/>.</summary>
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("outcome")]
    public CodeSymbolOutcome Outcome { get; set; }

    [JsonPropertyName("freshness")]
    public CodeSymbolFreshness Freshness { get; set; } = CodeSymbolFreshness.NotVerified;

    [JsonPropertyName("symbols")]
    public List<CodeSymbol> Symbols { get; set; } = [];

    /// <summary>True when CodeGraph has more than the bounded number returned here.</summary>
    [JsonPropertyName("isTruncated")]
    public bool IsTruncated { get; set; }
}
