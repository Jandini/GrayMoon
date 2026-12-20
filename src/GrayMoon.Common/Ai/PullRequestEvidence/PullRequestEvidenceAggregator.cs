using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GrayMoon.Common.Ai;

/// <summary>
/// Turns the per-repository evidence of one pull request comparison into one <see cref="PullRequestEvidenceIndex"/>:
/// typed units, deduplicated before any budget is spent. The net diff is the authority on what changed; commit subjects
/// are intent; path signals are candidates. Rules, in order:
/// <list type="number">
/// <item>A dependency change is one exact tuple (kind, package, old, new) shared by every project file that makes it.
/// Different versions are different facts.</item>
/// <item>A file change in several repositories is one unit only when their whole patches are equal
/// (<see cref="GitEvidenceFile.PatchHash"/>, computed before redaction). Without hashes the same path with the same size
/// is one "same path and size" unit that says the contents were not compared.</item>
/// <item>A shared commit subject is one intent line naming its repositories; it never makes their code equal.</item>
/// <item>A path signal (migration, deleted source file, pipeline, contract file, secrets file) becomes a candidate that
/// carries the file's change, so the fact is not counted twice.</item>
/// </list>
/// Nothing here mutates the input, calls a provider or reads a file. Every text placed in a unit is redacted and cannot
/// close the evidence block.
/// </summary>
public static partial class PullRequestEvidenceAggregator
{
    private const int MaxCandidateFilesPerRepository = 3;

    [GeneratedRegex(@"(^|/)(migrations?|db/migrate)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MigrationFolder();

    [GeneratedRegex(@"(^|/)(abstractions|contracts|interfaces|public|api)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContractFolder();

    private static readonly HashSet<string> SchemaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sql", ".proto", ".graphql", ".gql", ".avsc", ".xsd", ".prisma",
    };

    public static PullRequestEvidenceIndex Build(IReadOnlyList<RepositoryGitEvidence> repositories)
    {
        var ordered = repositories
            .OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.RepositoryId)
            .ToList();
        var alias = new Dictionary<int, int>();
        for (var i = 0; i < ordered.Count; i++)
            alias[ordered[i].RepositoryId] = i + 1;

        var redacted = 0;
        string Clean(string text)
        {
            var clean = EvidenceRedactor.Redact(text, out var lines);
            redacted += lines;
            return AiPromptBuilder.Sanitize(clean);
        }

        var drafts = new List<Draft>();
        var riskPaths = new HashSet<(int, string)>();

        // Path signals first: a file that is a candidate is described by its candidate, not twice.
        foreach (var draft in BuildRiskCandidates(ordered, alias, Clean, riskPaths))
            drafts.Add(draft);

        var dependencyFacts = new Dictionary<int, HashSet<string>>();
        drafts.AddRange(BuildDependencyDeltas(ordered, alias, Clean, dependencyFacts));
        drafts.AddRange(BuildNetChanges(ordered, alias, Clean, riskPaths, dependencyFacts));
        if (BuildTestChange(ordered, alias) is { } tests)
            drafts.Add(tests);

        var (intents, listed, notListed, dependencyLeftOut, historyRedacted) = BuildCommitIntents(ordered, alias);
        redacted += historyRedacted;
        drafts.AddRange(intents);

        var units = AssignIds(drafts);
        var commitsExact = ordered.All(r => r.HistoryStatus == GitEvidenceReadStatus.Complete);
        return new PullRequestEvidenceIndex(
            ordered.Select(r => ToRepository(r, alias[r.RepositoryId], Clean)).ToList(),
            units,
            redacted,
            listed,
            notListed,
            commitsExact,
            ordered.Sum(r => r.MergeCommitCount),
            dependencyLeftOut);
    }

    /// <summary>Aliases as compact ranges: r1-r3, r7.</summary>
    public static string Aliases(IEnumerable<int> aliasNumbers)
    {
        var sorted = aliasNumbers.Distinct().Order().ToList();
        var parts = new List<string>();
        for (var i = 0; i < sorted.Count;)
        {
            var j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1)
                j++;
            parts.Add(j == i ? $"r{sorted[i]}" : j == i + 1 ? $"r{sorted[i]}, r{sorted[j]}" : $"r{sorted[i]}-r{sorted[j]}");
            i = j + 1;
        }

        return string.Join(", ", parts);
    }

    private static EvidenceRepository ToRepository(RepositoryGitEvidence r, int aliasNumber, Func<string, string> clean)
    {
        var categories = r.Files
            .GroupBy(f => f.Category)
            .Select(g => (g.Key, Count: g.Count()))
            .Concat(r.OmittedFilesByCategory.Select(p => (p.Key, Count: p.Value)))
            .GroupBy(x => x.Key)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        return new EvidenceRepository(
            $"r{aliasNumber}",
            r.RepositoryId,
            clean(r.RepositoryName),
            r.HeadRef is null ? null : clean(r.HeadRef),
            r.BaseRef is null ? null : clean(r.BaseRef),
            r.HeadOid,
            r.BaseOid,
            r.MergeBaseOid,
            r.CommitCount,
            r.MergeCommitCount,
            r.DependencyCommits.Count + r.DependencyCommitsOmitted + r.DependencyCommitsLeftOut,
            r.TotalFiles,
            r.TotalAdded,
            r.TotalDeleted,
            r.InventoryStatus == GitEvidenceReadStatus.Complete,
            r.HistoryStatus,
            categories);
    }

    private static IEnumerable<Draft> BuildRiskCandidates(
        IReadOnlyList<RepositoryGitEvidence> repositories,
        IReadOnlyDictionary<int, int> alias,
        Func<string, string> clean,
        HashSet<(int, string)> riskPaths)
    {
        var signals = new List<(string Signal, RepositoryGitEvidence Repository, GitEvidenceFile File)>();
        foreach (var repository in repositories)
        {
            foreach (var file in repository.Files)
            {
                if (Signal(file) is { } signal)
                    signals.Add((signal, repository, file));
            }
        }

        // A signal on many files of one repository becomes one counted candidate; a few stay one per file, and the same
        // file with the same change in several repositories is one candidate naming them all.
        var perRepository = signals.GroupBy(s => (s.Signal, s.Repository.RepositoryId)).ToList();
        var single = new List<(string Signal, RepositoryGitEvidence Repository, GitEvidenceFile File)>();
        foreach (var group in perRepository)
        {
            var items = group.OrderBy(s => s.File.Path, StringComparer.Ordinal).ToList();
            if (items.Count <= MaxCandidateFilesPerRepository)
            {
                single.AddRange(items);
                continue;
            }

            var repository = items[0].Repository;
            var examples = string.Join(", ", items.Take(2).Select(s => clean(s.File.Path)));
            yield return new Draft(
                EvidenceUnitKind.RiskCandidate,
                EvidenceTier.Critical,
                $"candidate (unverified): {group.Key.Signal}: {items.Count} files, for example {examples}",
                [repository.RepositoryId],
                items.Select(s => new EvidenceSource(repository.RepositoryId, s.File.Path, s.File.OldPath)).ToList(),
                null,
                false,
                100,
                alias[repository.RepositoryId],
                ["path signal only"],
                group.Key.Signal);
        }

        foreach (var group in single.GroupBy(s => (s.Signal, s.File.Path, s.File.Change, s.File.Added, s.File.Deleted, s.File.PatchHash)))
        {
            var items = group.OrderBy(s => alias[s.Repository.RepositoryId]).ToList();
            var file = items[0].File;
            var representative = items.FirstOrDefault(s => s.File.Patch is not null && !s.File.IsSensitive).File;
            foreach (var item in items)
                riskPaths.Add((item.Repository.RepositoryId, item.File.Path));
            var sameContent = items.Count > 1 && file.PatchHash is null ? "; same path and size, contents not compared" : string.Empty;
            yield return new Draft(
                EvidenceUnitKind.RiskCandidate,
                EvidenceTier.Critical,
                $"candidate (unverified): {group.Key.Signal}: {clean(AiPromptBuilder.DescribeFile(file))}{sameContent}",
                items.Select(s => s.Repository.RepositoryId).ToList(),
                items.Select(s => new EvidenceSource(s.Repository.RepositoryId, s.File.Path, s.File.OldPath)).ToList(),
                representative?.Patch is { } patch ? clean(patch) : null,
                representative?.PatchTruncated == true,
                100 + GitEvidenceClassifier.Score(file),
                alias[items[0].Repository.RepositoryId],
                ["path signal only"],
                group.Key.Signal + "|" + file.Path);
        }
    }

    /// <summary>
    /// A conservative signal from the path and change kind alone. It names what to check, never what it means: a deleted
    /// source file is not called a breaking change.
    /// </summary>
    internal static string? Signal(GitEvidenceFile file)
    {
        var path = file.Path.Replace('\\', '/');
        var name = path[(path.LastIndexOf('/') + 1)..];
        var extension = Path.GetExtension(name);
        if (file.IsSensitive)
            return "file that may hold secrets changed (content not read)";
        if (file.IsSubmodule)
            return "submodule moved";
        if (MigrationFolder().IsMatch(path) || name.Contains("migration", StringComparison.OrdinalIgnoreCase))
            return file.Change == GitEvidenceChange.Added ? "database migration added" : "database migration changed";
        if (SchemaExtensions.Contains(extension) || name.Contains("openapi", StringComparison.OrdinalIgnoreCase)
            || name.Contains("swagger", StringComparison.OrdinalIgnoreCase))
            return "schema or contract file changed";
        if (file.Category == GitEvidenceFileCategory.Source && file.Change is GitEvidenceChange.Deleted)
            return "source file deleted";
        if (file.Category == GitEvidenceFileCategory.Source && file.Change is GitEvidenceChange.Renamed && ContractFolder().IsMatch(path))
            return "contract or interface file moved";
        if (file.Category == GitEvidenceFileCategory.Ci)
            return "build or release pipeline changed";
        return null;
    }

    private static IEnumerable<Draft> BuildDependencyDeltas(
        IReadOnlyList<RepositoryGitEvidence> repositories,
        IReadOnlyDictionary<int, int> alias,
        Func<string, string> clean,
        Dictionary<int, HashSet<string>> explainedPaths)
    {
        var facts = new List<(RepositoryGitEvidence Repository, string Path, ProjectReferenceChange Change)>();
        foreach (var repository in repositories)
        {
            foreach (var file in repository.Files.Where(f => f.Category == GitEvidenceFileCategory.Project && f.Patch is not null && !f.IsSensitive))
            {
                var changes = ProjectFileFacts.Extract(file.Patch);
                if (changes.Count == 0)
                    continue;
                // A whole, read patch whose every changed line is a recognized reference says nothing more than its facts.
                if (!file.PatchTruncated && ExplainedByFacts(file.Patch!))
                {
                    if (!explainedPaths.TryGetValue(repository.RepositoryId, out var paths))
                        explainedPaths[repository.RepositoryId] = paths = new HashSet<string>(StringComparer.Ordinal);
                    paths.Add(file.Path);
                }

                facts.AddRange(changes.Select(c => (repository, file.Path, c)));
            }
        }

        foreach (var group in facts.GroupBy(f => f.Change))
        {
            var members = group.Select(f => f.Repository.RepositoryId).Distinct().OrderBy(id => alias[id]).ToList();
            var files = group.Select(f => (f.Repository.RepositoryId, f.Path)).Distinct().Count();
            var direction = Direction(group.Key);
            yield return new Draft(
                EvidenceUnitKind.DependencyDelta,
                EvidenceTier.Routine,
                $"{clean(group.Key.Describe())}{direction} in {files} {(files == 1 ? "project file" : "project files")}",
                members,
                group.Select(f => new EvidenceSource(f.Repository.RepositoryId, f.Path)).Distinct().ToList(),
                null,
                false,
                6 + Math.Log2(1 + members.Count),
                alias[members[0]],
                [],
                $"{group.Key.Kind}|{group.Key.Name}|{group.Key.OldVersion}|{group.Key.NewVersion}");
        }
    }

    private static bool ExplainedByFacts(string patch)
    {
        foreach (var line in patch.Split('\n'))
        {
            if (line.Length == 0 || line[0] is not ('+' or '-'))
                continue;
            var body = line[1..].Trim();
            if (body.Length == 0)
                continue;
            if (ProjectFileFacts.Extract(line).Count == 0
                && !body.StartsWith("<PackageReference", StringComparison.Ordinal)
                && !body.StartsWith("<PackageVersion", StringComparison.Ordinal)
                && !body.StartsWith("<ProjectReference", StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>" (upgrade)" or " (downgrade)" when both versions are plain numbers; otherwise nothing is claimed.</summary>
    internal static string Direction(ProjectReferenceChange change)
    {
        if (change.OldVersion is null || change.NewVersion is null || !TryParseVersion(change.OldVersion, out var from) || !TryParseVersion(change.NewVersion, out var to))
            return string.Empty;
        var compared = from.CompareTo(to);
        return compared < 0 ? " (upgrade)" : compared > 0 ? " (downgrade)" : string.Empty;
    }

    private static bool TryParseVersion(string text, out Version version)
    {
        version = new Version();
        var core = text.Split('-', '+')[0];
        if (core.Length == 0 || core.Any(c => !char.IsAsciiDigit(c) && c != '.') || core.Split('.').Length is < 2 or > 4)
            return false;
        if (text.Contains('-', StringComparison.Ordinal))
            return false;
        return Version.TryParse(core, out version!);
    }

    private static IEnumerable<Draft> BuildNetChanges(
        IReadOnlyList<RepositoryGitEvidence> repositories,
        IReadOnlyDictionary<int, int> alias,
        Func<string, string> clean,
        HashSet<(int, string)> riskPaths,
        IReadOnlyDictionary<int, HashSet<string>> explainedPaths)
    {
        var candidates = new List<(RepositoryGitEvidence Repository, GitEvidenceFile File)>();
        foreach (var repository in repositories)
        {
            foreach (var file in repository.Files)
            {
                if (riskPaths.Contains((repository.RepositoryId, file.Path)))
                    continue;
                if (explainedPaths.TryGetValue(repository.RepositoryId, out var explained) && explained.Contains(file.Path))
                    continue;
                // Lock files, generated output and assets are counted per repository, never described.
                if (GitEvidenceClassifier.Weight(file.Category) == 0)
                    continue;
                candidates.Add((repository, file));
            }
        }

        // Equal whole patches are one change; without patch identities, the same path and size is one change whose
        // contents were not compared. Anything else stays apart, with its own repository.
        foreach (var group in candidates.GroupBy(c => c.File.PatchHash is { } hash
                     ? $"h|{c.File.Change}|{hash}"
                     : $"s|{c.File.Path}|{c.File.OldPath}|{c.File.Change}|{c.File.Added}|{c.File.Deleted}|{c.File.IsBinary}"))
        {
            var items = group.OrderBy(c => alias[c.Repository.RepositoryId]).ThenBy(c => c.File.Path, StringComparer.Ordinal).ToList();
            var first = items[0].File;
            var members = items.Select(c => c.Repository.RepositoryId).Distinct().ToList();
            var representative = items.FirstOrDefault(c => c.File.Patch is not null && !c.File.IsSensitive).File;
            var tier = first.Category switch
            {
                GitEvidenceFileCategory.Source or GitEvidenceFileCategory.Ci or GitEvidenceFileCategory.Config => EvidenceTier.Substantive,
                GitEvidenceFileCategory.Test => EvidenceTier.Intent,
                _ => EvidenceTier.Routine,
            };
            var statement = new StringBuilder(clean(AiPromptBuilder.DescribeFile(first)));
            var otherPaths = items.Select(c => c.File.Path).Distinct(StringComparer.Ordinal).Count() - 1;
            if (otherPaths > 0)
                statement.Append(" and ").Append(otherPaths).Append(otherPaths == 1 ? " other path" : " other paths");
            List<string> limitations = [];
            if (members.Count > 1 || items.Count > 1)
            {
                if (first.PatchHash is null)
                {
                    statement.Append("; same path and size, contents not compared");
                    limitations.Add("contents not compared");
                }
                else
                {
                    statement.Append("; identical change");
                }
            }

            var score = GitEvidenceClassifier.Score(first);
            yield return new Draft(
                EvidenceUnitKind.NetChange,
                tier,
                statement.ToString(),
                members,
                items.Select(c => new EvidenceSource(c.Repository.RepositoryId, c.File.Path, c.File.OldPath)).ToList(),
                representative?.Patch is { } patch ? clean(patch) : null,
                representative?.PatchTruncated == true,
                (score == 0 ? 0.5 : score) * (1 + 0.25 * Math.Log2(members.Count)),
                alias[members[0]] * 1_000_000L + Math.Min(999_999, items[0].Repository.Files.IndexOf(items[0].File)),
                limitations,
                group.Key);
        }
    }

    private static Draft? BuildTestChange(IReadOnlyList<RepositoryGitEvidence> repositories, IReadOnlyDictionary<int, int> alias)
    {
        var withTests = repositories
            .Select(r => (Repository: r, Files: r.Files.Count(f => f.Category == GitEvidenceFileCategory.Test)
                                                + r.OmittedFilesByCategory.GetValueOrDefault(GitEvidenceFileCategory.Test)))
            .Where(x => x.Files > 0)
            .ToList();
        if (withTests.Count == 0)
            return null;

        var files = withTests.Sum(x => x.Files);
        return new Draft(
            EvidenceUnitKind.TestChange,
            EvidenceTier.Intent,
            $"test files edited: {files} {(files == 1 ? "file" : "files")}; whether tests were run or pass is not part of the evidence",
            withTests.Select(x => x.Repository.RepositoryId).OrderBy(id => alias[id]).ToList(),
            withTests.Select(x => new EvidenceSource(x.Repository.RepositoryId, null)).ToList(),
            null,
            false,
            5,
            0,
            ["test results unknown"],
            "tests");
    }

    private static (List<Draft> Units, int Listed, int NotListed, int DependencyLeftOut, int RedactedLines) BuildCommitIntents(
        IReadOnlyList<RepositoryGitEvidence> repositories,
        IReadOnlyDictionary<int, int> alias)
    {
        // Dependency updates describe nothing the net diff does not show better. They are the history only when there
        // is no other commit at all. The input is never changed: the condenser reads copies.
        var hasOtherCommits = repositories.Any(r => r.Commits.Count + r.CommitsOmitted > 0);
        var views = repositories.Select(r => new RepositoryGitEvidence
        {
            RepositoryId = r.RepositoryId,
            RepositoryName = r.RepositoryName,
            Commits = hasOtherCommits ? r.Commits : r.DependencyCommits,
            CommitsOmitted = hasOtherCommits ? r.CommitsOmitted : r.DependencyCommitsOmitted,
        }).ToList();
        var dependencyLeftOut = hasOtherCommits
            ? repositories.Sum(r => r.DependencyCommits.Count + r.DependencyCommitsOmitted + r.DependencyCommitsLeftOut)
            : 0;

        var history = CommitHistoryCondenser.Condense(views);
        var idByName = repositories
            .GroupBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().RepositoryId, StringComparer.OrdinalIgnoreCase);
        var statsUnknown = repositories
            .SelectMany(r => (hasOtherCommits ? r.Commits : r.DependencyCommits).Where(c => c.StatsUnknown).Select(c => (r.RepositoryName, c.Subject)))
            .ToHashSet();

        var units = new List<Draft>();
        for (var i = 0; i < history.Entries.Count; i++)
        {
            var entry = history.Entries[i];
            var members = entry.Repositories.Select(n => idByName[n]).Distinct().OrderBy(id => alias[id]).ToList();
            var unknownSize = entry.Repositories.Any(n => statsUnknown.Contains((n, entry.Subject)));
            var size = unknownSize ? " (size unknown)"
                : entry.FilesChanged == 0 && entry.Churn == 0 ? " (no file changes)"
                : $" (+{entry.Added} -{entry.Deleted}, {entry.FilesChanged} {(entry.FilesChanged == 1 ? "file" : "files")})";
            var subject = AiPromptBuilder.Sanitize(AiPromptBuilder.Clip(entry.Subject, 120));
            units.Add(new Draft(
                EvidenceUnitKind.CommitIntent,
                entry.IsLowSignal ? EvidenceTier.Routine : EvidenceTier.Intent,
                subject + size,
                members,
                members.Select(id => new EvidenceSource(id, null)).ToList(),
                null,
                false,
                // The first and the last line anchor the chronology: they outrank equal lines in the middle.
                CommitCandidateSelector.Signal(entry.Subject) * (1 + Math.Log2(1 + Math.Min(entry.Churn, 400)) / 4)
                * (i == 0 || i == history.Entries.Count - 1 ? 1.5 : 1),
                i,
                [],
                string.Create(CultureInfo.InvariantCulture, $"{i:D6}")));
        }

        // The condenser redacted the subjects and counted the lines it changed.
        return (units, history.Entries.Count, history.NotRead, dependencyLeftOut, history.RedactedLines);
    }

    /// <summary>
    /// Stable ids: per kind, numbered in the order of a canonical key (first member's alias, then the unit's own key), so
    /// the same evidence gets the same ids whatever order it arrived in. Ids are short on purpose: they are repeated in
    /// every packet.
    /// </summary>
    private static List<EvidenceUnit> AssignIds(List<Draft> drafts)
    {
        var units = new List<EvidenceUnit>(drafts.Count);
        foreach (var kind in Enum.GetValues<EvidenceUnitKind>())
        {
            var prefix = kind switch
            {
                EvidenceUnitKind.DependencyDelta => "d",
                EvidenceUnitKind.RiskCandidate => "k",
                EvidenceUnitKind.TestChange => "t",
                EvidenceUnitKind.CommitIntent => "c",
                _ => "n",
            };
            var number = 0;
            foreach (var draft in drafts.Where(d => d.Kind == kind).OrderBy(d => d.Order).ThenBy(d => d.Key, StringComparer.Ordinal))
            {
                number++;
                units.Add(new EvidenceUnit(
                    prefix + number.ToString(CultureInfo.InvariantCulture),
                    draft.Kind,
                    draft.Tier,
                    draft.Statement,
                    draft.Members,
                    draft.Sources,
                    draft.Excerpt,
                    draft.ExcerptPartial,
                    Math.Round(draft.Value, 6),
                    draft.Order,
                    draft.Limitations));
            }
        }

        return units;
    }

    private sealed record Draft(
        EvidenceUnitKind Kind,
        EvidenceTier Tier,
        string Statement,
        IReadOnlyList<int> Members,
        IReadOnlyList<EvidenceSource> Sources,
        string? Excerpt,
        bool ExcerptPartial,
        double Value,
        long Order,
        IReadOnlyList<string> Limitations,
        string Key);
}
