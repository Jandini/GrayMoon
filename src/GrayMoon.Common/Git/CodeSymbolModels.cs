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

    /// <summary>The index does not hold this file or symbol. That is not the same as a file without symbols.</summary>
    NotInIndex,
}

/// <summary>What an answer proves about the moment that was asked for.</summary>
public enum CodeSymbolFreshness
{
    /// <summary>The current code was asked for, and the index matches the files on disk. It says nothing about a commit.</summary>
    Current,

    /// <summary>The index holds this file with the content it has in the commit asked for, so its own symbols are those of that commit.</summary>
    VerifiedForCommit,

    /// <summary>
    /// The index is behind the files on disk, or a commit was asked for and nothing proves the answer for it. The
    /// symbols may be shown as current code, never as those of the commit.
    /// </summary>
    NotVerified,
}

public enum CodeSymbolQueryKind
{
    /// <summary>Symbols whose name matches a text, in every repository of the context. Always about the current code.</summary>
    Search,

    /// <summary>The symbols one file declares. The only kind that can be verified for a commit.</summary>
    File,

    /// <summary>Who uses a symbol. Always about the current code.</summary>
    Callers,

    /// <summary>What a symbol uses. Always about the current code.</summary>
    Callees,
}

public sealed record CodeSymbol
{
    public required string Name { get; init; }
    public required string Kind { get; init; }

    /// <summary>Path relative to the context root, so it starts with the folder of its repository.</summary>
    public required string Path { get; init; }
    public int Line { get; init; }
}
