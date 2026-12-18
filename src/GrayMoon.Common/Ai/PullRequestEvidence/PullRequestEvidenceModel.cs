namespace GrayMoon.Common.Ai;

/// <summary>What an <see cref="EvidenceUnit"/> states.</summary>
public enum EvidenceUnitKind
{
    /// <summary>A package or project reference changed, read from the net diff of a project file.</summary>
    DependencyDelta,

    /// <summary>An unverified signal from paths (a migration, a deleted source file, a pipeline) that the writer must check.</summary>
    RiskCandidate,

    /// <summary>Test files were edited. Never a claim that tests ran or pass.</summary>
    TestChange,

    /// <summary>A commit subject: intent and chronology, not proof of what the branch does now.</summary>
    CommitIntent,

    /// <summary>A changed file (or the same change in several repositories), from the net diff.</summary>
    NetChange,
}

/// <summary>Priority class of a unit. Lower is more important; the allocator serves it first.</summary>
public enum EvidenceTier
{
    Critical = 0,
    Substantive = 1,
    Intent = 2,
    Routine = 3,
}

/// <summary>Where a unit comes from: a repository and, as applicable, a path or a commit.</summary>
public sealed record EvidenceSource(int RepositoryId, string? Path, string? OldPath = null, string? CommitOid = null);

/// <summary>
/// One small, typed, atomic fact that can be ranked on its own and traced to its sources. <see cref="Statement"/> and
/// <see cref="Excerpt"/> are redacted and cannot close the evidence block. <see cref="Members"/> are the exact
/// repositories it applies to: a unit shared by many repositories is one unit, never repeated per repository.
/// </summary>
public sealed record EvidenceUnit(
    string Id,
    EvidenceUnitKind Kind,
    EvidenceTier Tier,
    string Statement,
    IReadOnlyList<int> Members,
    IReadOnlyList<EvidenceSource> Sources,
    string? Excerpt,
    bool ExcerptPartial,
    double Value,
    long Order,
    IReadOnlyList<string> Limitations);

/// <summary>One repository of the comparison: its alias, refs, immutable commits and totals.</summary>
public sealed record EvidenceRepository(
    string Alias,
    int RepositoryId,
    string Name,
    string? HeadRef,
    string? BaseRef,
    string? HeadOid,
    string? BaseOid,
    string? MergeBaseOid,
    int Commits,
    int MergeCommits,
    int DependencyCommits,
    int Files,
    int Added,
    int Deleted,
    bool FilesExact,
    GitEvidenceReadStatus HistoryStatus,
    IReadOnlyDictionary<GitEvidenceFileCategory, int> Categories);

/// <summary>
/// Everything known about one pull request comparison across its repositories, consolidated and deduplicated, before
/// any budget is applied. Pure data: building it calls no provider, and equal input gives an equal index whatever the
/// order of the repositories.
/// </summary>
public sealed record PullRequestEvidenceIndex(
    IReadOnlyList<EvidenceRepository> Repositories,
    IReadOnlyList<EvidenceUnit> Units,
    int RedactedLines,
    int CommitsListed,
    int CommitsNotListed,
    bool CommitsExact,
    int MergeCommits,
    int DependencyCommitsLeftOut)
{
    public int TotalCommits => Repositories.Sum(r => r.Commits);

    public int TotalFiles => Repositories.Sum(r => r.Files);

    public bool FilesExact => Repositories.All(r => r.FilesExact);

    public EvidenceRepository? Repository(int repositoryId) => Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId);

    public EvidenceUnit? Unit(string id) => Units.FirstOrDefault(u => string.Equals(u.Id, id, StringComparison.Ordinal));
}

/// <summary>How the packet is sent, which decides what one line costs: plain text, or a string inside JSON.</summary>
public enum EvidenceProjection
{
    Cli,
    Mcp,
}

/// <summary>
/// Detail coverage of a packet, separate from scope coverage (were all repositories evaluated). Counts reconcile with
/// the index; <see cref="Limitations"/> says in words what is missing. Never contains repository content.
/// </summary>
public sealed record PullRequestEvidenceCoverage(
    int Repositories,
    int Commits,
    bool CommitsExact,
    int CommitsListed,
    int CommitsShown,
    int MergeCommits,
    int DependencyCommits,
    int Files,
    bool FilesExact,
    int Units,
    int UnitsShown,
    int ExcerptsShown,
    int Deduplicated,
    int Critical,
    int CriticalShown,
    int RedactedLines,
    bool IsPartial,
    bool RequiresHierarchy,
    IReadOnlyList<string> Limitations)
{
    /// <summary>The older coverage record the UI and the logs read.</summary>
    public AiEvidenceCoverage ToAiEvidenceCoverage() =>
        new(Repositories, Files, UnitsShown, ExcerptsShown, RedactedLines, IsPartial, Commits, CommitsShown);
}

/// <summary>
/// The units chosen for one budget and the exact text they render to. <see cref="Lines"/> are rendered once and shared
/// by every projection; only their per-line cost differs. <see cref="Omitted"/> are the known units that did not fit,
/// most important first, so an agent can ask for them by id.
/// </summary>
public sealed record EvidencePacket(
    EvidenceProjection Projection,
    int Budget,
    int Used,
    string Header,
    IReadOnlyList<string> RepositoryLines,
    IReadOnlyList<EvidencePacketSection> Sections,
    IReadOnlyList<string> Omitted,
    PullRequestEvidenceCoverage Coverage)
{
    public IEnumerable<string> ShownIds => Sections.SelectMany(s => s.Entries).Select(e => e.Id).Distinct(StringComparer.Ordinal);
}

public sealed record EvidencePacketSection(string Title, IReadOnlyList<EvidencePacketEntry> Entries);

/// <summary>One shown unit: its line, and its excerpt when one was chosen.</summary>
public sealed record EvidencePacketEntry(string Id, string Line, string? Excerpt);
