using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GrayMoon.Common.Ai;

/// <summary>
/// Chooses which units of a <see cref="PullRequestEvidenceIndex"/> fit one budget and renders them, for the provider
/// prompt and the agent overview alike. The budget is in UTF-8 bytes of the rendered text (inside JSON strings for
/// <see cref="EvidenceProjection.Mcp"/>, escaping included), never in repositories: one fact shared by a hundred
/// repositories costs one line.
/// <para>Order of spending: the scope (header, compare groups, one line per repository or per group of repositories
/// with the same facts) and a reserve for the coverage, which are never cut silently; then every candidate to check;
/// then one fact for each repository that has none yet; then a cost-aware deficit round-robin over queues of units
/// that share the same repositories, so a repository with one migration is served before a repository's hundredth
/// routine commit. Each round gives a queue credits by the priority of its next unit, plus credits for rounds it waited;
/// a unit is taken when its marginal rendered cost (section header included) fits the queue's credits and the budget;
/// a unit that can never fit is dropped and named in <see cref="EvidencePacket.Omitted"/>. Lines come before excerpts of
/// the same priority. Deterministic: ties break on the unit id.</para>
/// </summary>
public static class PullRequestEvidencePacker
{
    public const string FactsTitle = "## shared facts";
    public const string CandidatesTitle = "## candidates to check (signals from paths, unverified)";
    public const string HistoryTitle = "## history (oldest first; each line summarizes one whole commit; intent, not proof)";
    public const string ChangesTitle = "## changes (net diff from the merge base)";
    private const string RepositoriesTitle = "## repositories";

    private const int Quantum = 64;
    private const int MinExcerptBytes = 240;
    private const int CoverageReserve = 720;
    private const int MaxLimitationBytes = 360;
    private const int MaxRounds = 200_000;

    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    /// <summary>The scope header every projection starts with.</summary>
    public static string Header(PullRequestEvidenceIndex index)
    {
        var count = index.Repositories.Count;
        var builder = new StringBuilder()
            .Append("operation: one pull request in each of ").Append(count).Append(count == 1 ? " repository" : " repositories")
            .Append(", all with the same title and description\n")
            .Append("changes: each repository's source branch compared with its own target branch from their merge base; target-only and earlier history are excluded\n")
            .Append("compare: ");
        var groups = index.Repositories
            .GroupBy(r => (r.HeadRef ?? "?", r.BaseRef ?? "?"))
            .OrderBy(g => g.Min(r => AliasNumber(r.Alias)))
            .Select(g => $"{g.Key.Item1} -> {g.Key.Item2} ({PullRequestEvidenceAggregator.Aliases(g.Select(r => AliasNumber(r.Alias)))})");
        builder.Append(string.Join("; ", groups)).Append('\n');
        return builder.ToString();
    }

    /// <summary>
    /// One line per repository, or one line for a group of repositories whose counts and facts are exactly the same (a
    /// fleet of dependency-only repositories reads as one line). Names past the first few of a group are counted; the
    /// exact membership stays in the index.
    /// </summary>
    public static IReadOnlyList<string> RepositoryLines(PullRequestEvidenceIndex index)
    {
        var byRepository = UnitsByRepository(index);
        var memberOf = index.Repositories.ToDictionary(
            r => r.RepositoryId,
            r => string.Join(",", byRepository.GetValueOrDefault(r.RepositoryId, []).Select(u => u.Id)));
        var lines = new List<string>();
        foreach (var group in index.Repositories.GroupBy(r => (Shape(r), memberOf[r.RepositoryId])).OrderBy(g => g.Min(r => AliasNumber(r.Alias))))
        {
            var members = group.ToList();
            if (members.Count == 1)
            {
                lines.Add($"{members[0].Alias} {members[0].Name}: {group.Key.Item1}");
                continue;
            }

            var names = members.Count <= 6
                ? string.Join(", ", members.Select(r => r.Name))
                : $"{string.Join(", ", members.Take(3).Select(r => r.Name))}, ... {members[^1].Name}";
            lines.Add($"{PullRequestEvidenceAggregator.Aliases(members.Select(r => AliasNumber(r.Alias)))} ({members.Count} repositories: {names}): each {group.Key.Item1}");
        }

        return lines;
    }

    private static string Shape(EvidenceRepository r)
    {
        var builder = new StringBuilder()
            .Append(r.Commits).Append(r.Commits == 1 ? " commit" : " commits");
        if (r.MergeCommits > 0)
            builder.Append(" (").Append(r.MergeCommits).Append(r.MergeCommits == 1 ? " merge)" : " merges)");
        builder.Append(", ").Append(r.Files).Append(r.Files == 1 ? " file" : " files")
            .Append(" +").Append(r.Added).Append(" -").Append(r.Deleted);
        if (r.Categories.Count > 0)
            builder.Append(" (").Append(string.Join(", ", r.Categories.Select(c => $"{AiPromptBuilder.CategoryLabel(c.Key)} {c.Value}"))).Append(')');
        if (!r.FilesExact)
            builder.Append("; file counts are lower bounds");
        if (r.HistoryStatus == GitEvidenceReadStatus.Failed)
            builder.Append("; history could not be read");
        else if (r.HistoryStatus == GitEvidenceReadStatus.Truncated)
            builder.Append("; history read in part");
        return builder.ToString();
    }

    public static EvidencePacket Pack(PullRequestEvidenceIndex index, int budget, EvidenceProjection projection)
    {
        var header = Header(index);
        var allRepositoryLines = RepositoryLines(index);
        var repositoryLines = allRepositoryLines.ToList();
        var used = Cost(header, projection) + SectionCost(RepositoriesTitle, projection) + repositoryLines.Sum(l => LineCost(l, projection));
        var requiresHierarchy = false;
        var requiresScopeCut = false;
        var limit = Math.Max(0, budget - CoverageReserve);
        if (used > limit)
        {
            // Even the scope does not fit: keep what fits, say how many are left, and ask for the hierarchical path.
            requiresHierarchy = true;
            requiresScopeCut = true;
            used = Cost(header, projection) + SectionCost(RepositoriesTitle, projection);
            var kept = new List<string>();
            foreach (var line in repositoryLines)
            {
                if (used + LineCost(line, projection) + 64 > limit)
                    break;
                kept.Add(line);
                used += LineCost(line, projection);
            }

            var rest = repositoryLines.Count - kept.Count;
            var more = $"... {rest} more repository lines not shown (ask for the scope)";
            kept.Add(more);
            used += LineCost(more, projection);
            repositoryLines = kept;
        }

        var state = new PackState(index, projection, limit, used);

        // Every candidate to check first: they are few, cheap and the reason a small change is not crowded out.
        foreach (var unit in index.Units.Where(u => u.Tier == EvidenceTier.Critical).OrderByDescending(u => u.Value).ThenBy(u => u.Id, StringComparer.Ordinal))
        {
            if (!state.TrySelectLine(unit))
            {
                state.Omit(unit);
                requiresHierarchy = true;
            }
        }

        // One fact for every repository that has none yet, its most important one.
        var byRepository = UnitsByRepository(index);
        foreach (var repository in index.Repositories)
        {
            if (state.Covers(repository.RepositoryId))
                continue;
            var best = byRepository.GetValueOrDefault(repository.RepositoryId, [])
                .Where(u => !state.IsDecided(u.Id))
                .OrderBy(u => u.Tier).ThenByDescending(u => u.Value).ThenBy(u => u.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best is not null && !state.TrySelectLine(best))
                state.Omit(best);
        }

        RoundRobin(state);

        var omittedLines = state.OmittedLines;
        if (omittedLines.Any(u => u.Tier <= EvidenceTier.Substantive))
            requiresHierarchy = true;
        var coverage = BuildCoverage(index, state, requiresHierarchy, requiresScopeCut);
        var sections = state.Sections();
        var omitted = omittedLines
            .OrderBy(u => u.Tier).ThenByDescending(u => u.Value).ThenBy(u => u.Id, StringComparer.Ordinal)
            .Select(u => u.Id)
            .Concat(state.OmittedExcerpts.Select(u => u.Id + ":excerpt"))
            .ToList();
        var coverageText = CoverageText(coverage);
        return new EvidencePacket(
            projection,
            budget,
            state.Used + Cost(coverageText, projection),
            header,
            repositoryLines,
            sections,
            omitted,
            coverage);
    }

    /// <summary>The text placed inside the evidence block of a provider prompt.</summary>
    public static string RenderText(EvidencePacket packet)
    {
        var builder = new StringBuilder(packet.Header);
        builder.Append('\n').Append(RepositoriesTitle).Append('\n');
        foreach (var line in packet.RepositoryLines)
            builder.Append(line).Append('\n');
        foreach (var section in packet.Sections)
        {
            builder.Append('\n').Append(section.Title).Append('\n');
            foreach (var entry in section.Entries)
            {
                builder.Append(entry.Line).Append('\n');
                if (entry.Excerpt is { } excerpt)
                    builder.Append(ExcerptBlock(entry.Id, excerpt)).Append('\n');
            }
        }

        builder.Append(CoverageText(packet.Coverage));
        return builder.ToString();
    }

    /// <summary>The coverage lines that close every packet: counts, then the limitations in words.</summary>
    public static string CoverageText(PullRequestEvidenceCoverage coverage)
    {
        var builder = new StringBuilder("coverage: ")
            .Append(coverage.Repositories).Append(coverage.Repositories == 1 ? " repository, " : " repositories, ")
            .Append(coverage.Commits).Append(coverage.CommitsExact ? string.Empty : " or more").Append(coverage.Commits == 1 ? " commit" : " commits")
            .Append(" (").Append(coverage.CommitsShown).Append(" in history");
        if (coverage.MergeCommits > 0)
            builder.Append(", ").Append(coverage.MergeCommits).Append(coverage.MergeCommits == 1 ? " merge" : " merges");
        if (coverage.DependencyCommits > 0)
            builder.Append(", ").Append(coverage.DependencyCommits).Append(" dependency update ")
                .Append(coverage.DependencyCommits == 1 ? "commit" : "commits").Append(" (").Append(DependencyUpdateCommits.SubjectPrefix).Append(") left out");
        builder.Append("), ")
            .Append(coverage.Files).Append(coverage.FilesExact ? string.Empty : " or more").Append(coverage.Files == 1 ? " changed file, " : " changed files, ")
            .Append(coverage.UnitsShown).Append(" of ").Append(coverage.Units).Append(" facts shown, ")
            .Append(coverage.ExcerptsShown).Append(coverage.ExcerptsShown == 1 ? " excerpt" : " excerpts")
            .Append(coverage.IsPartial ? "; evidence is partial, describe what is shown and do not claim completeness" : string.Empty)
            .Append('\n');
        if (coverage.Limitations.Count > 0)
            builder.Append("limitations: ").Append(Clip(string.Join("; ", coverage.Limitations), MaxLimitationBytes)).Append('\n');
        return builder.ToString();
    }

    internal static string ExcerptBlock(string id, string excerpt) =>
        $"### {id} excerpt\n```diff\n{excerpt}{(excerpt.EndsWith('\n') ? string.Empty : "\n")}```";

    /// <summary>The bytes one rendered string costs in a projection.</summary>
    public static int Cost(string text, EvidenceProjection projection) => projection == EvidenceProjection.Cli
        ? Encoding.UTF8.GetByteCount(text)
        : Encoding.UTF8.GetByteCount(Encoder.Encode(text)) + 3;

    private static int LineCost(string line, EvidenceProjection projection) =>
        Cost(line, projection) + (projection == EvidenceProjection.Cli ? 1 : 0);

    private static int SectionCost(string title, EvidenceProjection projection) =>
        projection == EvidenceProjection.Cli ? Encoding.UTF8.GetByteCount(title) + 2 : Cost(title, projection) + 40;

    private static int ExcerptCost(string id, string excerpt, EvidenceProjection projection) => projection == EvidenceProjection.Cli
        ? Encoding.UTF8.GetByteCount(ExcerptBlock(id, excerpt)) + 1
        : Cost(excerpt, projection) + Cost(id, projection) + 20;

    public static string Line(EvidenceUnit unit, IReadOnlyDictionary<int, int> aliasById) =>
        $"- {unit.Id} {unit.Statement} [{PullRequestEvidenceAggregator.Aliases(unit.Members.Select(id => aliasById[id]))}]";

    public static Dictionary<int, int> AliasById(PullRequestEvidenceIndex index) =>
        index.Repositories.ToDictionary(r => r.RepositoryId, r => AliasNumber(r.Alias));

    internal static Dictionary<int, List<EvidenceUnit>> UnitsByRepository(PullRequestEvidenceIndex index)
    {
        var map = new Dictionary<int, List<EvidenceUnit>>();
        foreach (var unit in index.Units)
        {
            foreach (var member in unit.Members)
            {
                if (!map.TryGetValue(member, out var list))
                    map[member] = list = [];
                list.Add(unit);
            }
        }

        return map;
    }

    internal static int AliasNumber(string alias) => int.Parse(alias.AsSpan(1), CultureInfo.InvariantCulture);

    internal static string SectionOf(EvidenceUnitKind kind) => kind switch
    {
        EvidenceUnitKind.DependencyDelta or EvidenceUnitKind.TestChange => FactsTitle,
        EvidenceUnitKind.RiskCandidate => CandidatesTitle,
        EvidenceUnitKind.CommitIntent => HistoryTitle,
        _ => ChangesTitle,
    };

    private static void RoundRobin(PackState state)
    {
        var queues = state.Index.Units
            .Where(u => u.Tier != EvidenceTier.Critical || state.IsSelected(u.Id))
            .GroupBy(u => string.Join(",", u.Members))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new Queue(g.Key, g
                .SelectMany(u => Items(u, state))
                .OrderBy(i => i.Unit.Tier).ThenBy(i => i.IsExcerpt).ThenByDescending(i => i.Density).ThenBy(i => i.Unit.Id, StringComparer.Ordinal)
                .ToList(),
                Math.Min(4, 1 + Math.Log2(1 + g.Count(u => u.Tier <= EvidenceTier.Substantive))) + 0.5 * Math.Log2(g.First().Members.Count)))
            .Where(q => q.Items.Count > 0)
            .ToList();

        var rounds = 0;
        while (queues.Any(q => q.Position < q.Items.Count) && rounds++ < MaxRounds)
        {
            foreach (var queue in queues)
            {
                if (queue.Position >= queue.Items.Count)
                    continue;
                var head = queue.Items[queue.Position];
                queue.Deficit += Quantum * TierCredit(head.Unit.Tier) * queue.Weight + Quantum * 0.5 * queue.Waited;
                var took = false;
                while (queue.Position < queue.Items.Count)
                {
                    var item = queue.Items[queue.Position];
                    if (state.IsDecided(item.Unit.Id) && !item.IsExcerpt)
                    {
                        queue.Position++;
                        continue;
                    }

                    if (item.IsExcerpt && !state.IsSelected(item.Unit.Id))
                    {
                        queue.Position++;
                        continue;
                    }

                    var cost = item.IsExcerpt ? state.ExcerptCost(item.Unit) : state.LineCost(item.Unit);
                    if (cost > state.Remaining)
                    {
                        // It can never fit: an excerpt may still fit shorter; anything else is named as omitted.
                        if (!(item.IsExcerpt && state.TrySelectExcerpt(item.Unit, trimToFit: true)))
                        {
                            if (item.IsExcerpt)
                                state.OmitExcerpt(item.Unit);
                            else
                                state.Omit(item.Unit);
                        }
                        else
                            took = true;

                        queue.Position++;
                        continue;
                    }

                    if (cost > queue.Deficit)
                        break;

                    if (item.IsExcerpt)
                        state.TrySelectExcerpt(item.Unit, trimToFit: false);
                    else
                        state.TrySelectLine(item.Unit);
                    queue.Deficit -= cost;
                    queue.Position++;
                    took = true;
                }

                queue.Waited = took ? 0 : queue.Waited + 1;
                if (queue.Position >= queue.Items.Count)
                    queue.Deficit = 0;
            }
        }
    }

    private static IEnumerable<Item> Items(EvidenceUnit unit, PackState state)
    {
        if (!state.IsDecided(unit.Id))
            yield return new Item(unit, false, unit.Value / Math.Max(1, state.LineCost(unit)));
        if (unit.Excerpt is not null && unit.Tier <= EvidenceTier.Intent)
            yield return new Item(unit, true, unit.Value * 0.6 / Math.Max(1, state.ExcerptCost(unit)));
    }

    private static double TierCredit(EvidenceTier tier) => tier switch
    {
        EvidenceTier.Critical => 4,
        EvidenceTier.Substantive => 2,
        EvidenceTier.Intent => 1.5,
        _ => 1,
    };

    private static PullRequestEvidenceCoverage BuildCoverage(PullRequestEvidenceIndex index, PackState state, bool requiresHierarchy, bool scopeCut)
    {
        var shown = state.SelectedLines;
        var excerpts = state.SelectedExcerpts;
        var limitations = new List<string>();
        var failedHistory = index.Repositories.Where(r => r.HistoryStatus == GitEvidenceReadStatus.Failed).ToList();
        if (failedHistory.Count > 0)
            limitations.Add($"history of {Aliases(failedHistory)} could not be read");
        var partialHistory = index.Repositories.Where(r => r.HistoryStatus == GitEvidenceReadStatus.Truncated).ToList();
        if (partialHistory.Count > 0)
            limitations.Add($"history of {Aliases(partialHistory)} was read in part");
        var cutInventory = index.Repositories.Where(r => !r.FilesExact).ToList();
        if (cutInventory.Count > 0)
            limitations.Add($"file list of {Aliases(cutInventory)} was cut; counts are lower bounds");
        if (index.CommitsNotListed > 0)
            limitations.Add($"{index.CommitsNotListed} commits only counted");
        var omittedLines = state.OmittedLines.Count;
        if (omittedLines > 0)
            limitations.Add($"{omittedLines} facts not shown for space");
        if (scopeCut)
            limitations.Add("not every repository line fits");
        if (index.Units.Any(u => u.Kind == EvidenceUnitKind.RiskCandidate))
            limitations.Add("candidates come from paths and are unverified");
        if (index.Units.Any(u => u.Kind == EvidenceUnitKind.TestChange))
            limitations.Add("test results are not part of the evidence");
        if (index.Units.Any(u => u.Limitations.Contains("contents not compared")))
            limitations.Add("some changes with the same path and size were not compared");

        // Partial: a fact that matters is missing, a substantive change was described without its patch, or counts are
        // not exact. A long file list alone is not partial; the totals say how many files changed.
        var substantiveWithoutDetail = shown.Any(u => u.Tier <= EvidenceTier.Substantive && u.Kind == EvidenceUnitKind.NetChange
                                                      && (u.Excerpt is null || u.ExcerptPartial || !excerpts.Contains(u)));
        var isPartial = omittedLines > 0 || scopeCut || substantiveWithoutDetail || failedHistory.Count > 0 || partialHistory.Count > 0
                        || cutInventory.Count > 0 || index.CommitsNotListed > 0 || state.OmittedExcerpts.Count > 0;
        return new PullRequestEvidenceCoverage(
            index.Repositories.Count,
            index.TotalCommits,
            index.CommitsExact,
            index.CommitsListed,
            shown.Count(u => u.Kind == EvidenceUnitKind.CommitIntent),
            index.MergeCommits,
            index.DependencyCommitsLeftOut,
            index.TotalFiles,
            index.FilesExact,
            index.Units.Count,
            shown.Count,
            excerpts.Count,
            index.Units.Sum(u => Math.Max(0, u.Members.Count - 1)),
            index.Units.Count(u => u.Tier == EvidenceTier.Critical),
            shown.Count(u => u.Tier == EvidenceTier.Critical),
            index.RedactedLines,
            isPartial,
            requiresHierarchy,
            limitations);

        string Aliases(IEnumerable<EvidenceRepository> repositories) =>
            PullRequestEvidenceAggregator.Aliases(repositories.Select(r => AliasNumber(r.Alias)));
    }

    private static string Clip(string text, int maxBytes) =>
        Encoding.UTF8.GetByteCount(text) <= maxBytes ? text : UnifiedDiffSplitter.Trim(text + "\n", maxBytes - 4, out _).TrimEnd('\n') + " ...";

    private sealed record Item(EvidenceUnit Unit, bool IsExcerpt, double Density);

    private sealed class Queue(string key, List<Item> items, double weight)
    {
        public string Key { get; } = key;
        public List<Item> Items { get; } = items;
        public double Weight { get; } = weight;
        public int Position { get; set; }
        public double Deficit { get; set; }
        public int Waited { get; set; }
    }

    /// <summary>The cost ledger and the choice so far.</summary>
    private sealed class PackState(PullRequestEvidenceIndex index, EvidenceProjection projection, int limit, int used)
    {
        private readonly Dictionary<string, EvidenceUnit> _lines = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _excerpts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _omitted = new(StringComparer.Ordinal);
        private readonly HashSet<string> _omittedExcerpts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sections = new(StringComparer.Ordinal);
        private readonly HashSet<int> _covered = [];
        private readonly Dictionary<string, string> _lineText = new(StringComparer.Ordinal);
        private readonly Dictionary<int, int> _aliasById = AliasById(index);

        public PullRequestEvidenceIndex Index { get; } = index;
        public int Used { get; private set; } = used;
        public int Remaining => limit - Used;

        public IReadOnlyList<EvidenceUnit> SelectedLines => [.. _lines.Values];
        public HashSet<EvidenceUnit> SelectedExcerpts => _excerpts.Keys.Select(id => _lines[id]).ToHashSet();
        public IReadOnlyList<EvidenceUnit> OmittedLines => [.. Index.Units.Where(u => _omitted.Contains(u.Id))];
        public IReadOnlyList<EvidenceUnit> OmittedExcerpts => [.. Index.Units.Where(u => _omittedExcerpts.Contains(u.Id))];

        public bool IsSelected(string id) => _lines.ContainsKey(id);
        public bool IsDecided(string id) => _lines.ContainsKey(id) || _omitted.Contains(id);
        public bool Covers(int repositoryId) => _covered.Contains(repositoryId);

        private string Text(EvidenceUnit unit)
        {
            if (!_lineText.TryGetValue(unit.Id, out var text))
                _lineText[unit.Id] = text = Line(unit, _aliasById);
            return text;
        }

        private int SectionHeader(EvidenceUnit unit) =>
            _sections.Contains(SectionOf(unit.Kind)) ? 0 : SectionCost(SectionOf(unit.Kind), projection);

        public int LineCost(EvidenceUnit unit) => PullRequestEvidencePacker.LineCost(Text(unit), projection) + SectionHeader(unit);

        public int ExcerptCost(EvidenceUnit unit) => unit.Excerpt is null ? int.MaxValue : PullRequestEvidencePacker.ExcerptCost(unit.Id, unit.Excerpt, projection);

        public bool TrySelectLine(EvidenceUnit unit)
        {
            if (IsDecided(unit.Id))
                return IsSelected(unit.Id);
            var cost = LineCost(unit);
            if (cost > Remaining)
                return false;
            Used += cost;
            _sections.Add(SectionOf(unit.Kind));
            _lines[unit.Id] = unit;
            foreach (var member in unit.Members)
                _covered.Add(member);
            return true;
        }

        public bool TrySelectExcerpt(EvidenceUnit unit, bool trimToFit)
        {
            if (unit.Excerpt is null || !IsSelected(unit.Id) || _excerpts.ContainsKey(unit.Id))
                return false;
            var text = unit.Excerpt;
            var cost = PullRequestEvidencePacker.ExcerptCost(unit.Id, text, projection);
            if (cost > Remaining)
            {
                if (!trimToFit)
                    return false;
                var overhead = PullRequestEvidencePacker.ExcerptCost(unit.Id, string.Empty, projection);
                // JSON escaping can make a byte cost more than one: trim with a margin for it.
                var room = (Remaining - overhead) * (projection == EvidenceProjection.Cli ? 1 : 2) / (projection == EvidenceProjection.Cli ? 1 : 3);
                if (room < MinExcerptBytes)
                    return false;
                text = UnifiedDiffSplitter.Trim(text, room, out _);
                cost = PullRequestEvidencePacker.ExcerptCost(unit.Id, text, projection);
                if (text.Length == 0 || cost > Remaining)
                    return false;
            }

            Used += cost;
            _excerpts[unit.Id] = text;
            return true;
        }

        public void Omit(EvidenceUnit unit)
        {
            if (!IsSelected(unit.Id))
                _omitted.Add(unit.Id);
        }

        public void OmitExcerpt(EvidenceUnit unit) => _omittedExcerpts.Add(unit.Id);

        public IReadOnlyList<EvidencePacketSection> Sections()
        {
            var sections = new List<EvidencePacketSection>();
            foreach (var title in new[] { FactsTitle, CandidatesTitle, HistoryTitle, ChangesTitle })
            {
                var entries = _lines.Values
                    .Where(u => SectionOf(u.Kind) == title)
                    .OrderBy(u => u.Kind)
                    .ThenBy(u => u.Order)
                    .ThenBy(u => u.Id, StringComparer.Ordinal)
                    .Select(u => new EvidencePacketEntry(u.Id, Text(u), _excerpts.GetValueOrDefault(u.Id)))
                    .ToList();
                if (entries.Count > 0)
                    sections.Add(new EvidencePacketSection(title, entries));
            }

            return sections;
        }
    }

    /// <summary>The packet as the compact JSON object of an agent overview: the same lines, each a string.</summary>
    public static object ToAgentPayload(EvidencePacket packet) => new
    {
        scope = packet.Header.TrimEnd('\n').Split('\n'),
        repositories = packet.RepositoryLines,
        sections = packet.Sections.Select(s => new
        {
            title = s.Title.TrimStart('#', ' '),
            lines = s.Entries.Select(e => e.Line.StartsWith("- ", StringComparison.Ordinal) ? e.Line[2..] : e.Line),
            excerpts = s.Entries.Where(e => e.Excerpt is not null).Select(e => new { id = e.Id, diff = e.Excerpt }),
        }),
        coverage = CoverageText(packet.Coverage).TrimEnd('\n').Split('\n'),
    };

    /// <summary>Serialized size of <see cref="ToAgentPayload"/>, as an MCP result writes it.</summary>
    public static int AgentPayloadBytes(EvidencePacket packet) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(ToAgentPayload(packet), new JsonSerializerOptions { Encoder = Encoder }));
}
