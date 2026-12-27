namespace GrayMoon.Common.Git;

/// <summary>Whether CodeGraph could answer. Everything except <see cref="Ok"/> means "file level only", never an error for the user.</summary>
public enum CodeSymbolOutcome
{
    Ok,
    NotInstalled,

    /// <summary>The context root has no index of its own.</summary>
    NotIndexed,
    Indexing,

    /// <summary>A version of CodeGraph whose output GrayMoon was not proven against.</summary>
    UnsupportedVersion,
    Failed,

    /// <summary>The text cannot be asked for: it is empty, too long, or has characters or filters that are not passed on.</summary>
    InvalidQuery,
}

public sealed record CodeSymbol
{
    public required string Name { get; init; }
    public required string Kind { get; init; }

    /// <summary>Path relative to the context root, so it starts with the folder of its repository.</summary>
    public required string Path { get; init; }
    public int Line { get; init; }
}
