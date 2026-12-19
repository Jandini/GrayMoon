# Scalable PR evidence engine - design

Status: implemented on `mcp` (18 December 2026). The MCP part (`gm_git_evidence` overview and `evidenceId`) was removed on 20 December 2026; the engine stays behind New Pull Request and the text GrayMoon writes for `gm_pull_request_create`. The current behavior is described in `05-user-capability-reference.md` (AI section) and `02-system-architecture.md` (MCP tools); this note stays as the design record. Reviewed against `mcp` at `435eadc8efe0249bda01607466edeb4e5de58acc` (17 December 2026).
Companion: [implementation plan](pr-evidence-engine-implementation.md).

## 1. Outcome and decisions

GrayMoon must generate accurate, useful workspace pull request text regardless of the number of participating repositories. The scarce resource is unique relevant information, not repository count. GrayMoon owns discovery, Git comparison, classification, consolidation, prioritisation and coverage. The model owns interpretation and writing, not repository enumeration. A workspace with 100 repeated mechanical changes should be cheaper to describe than a single repository with 100 distinct behavioural changes.

- Keep the default **one common title and description** for all PRs in a workspace or Feature context. Do not introduce per-repository AI calls or change the existing creation UX.
- Collect independent repository evidence, then combine it into a globally budgeted workspace packet. Use the same normalised facts, ranking, and writing contract for Desktop and MCP. Their transport and generation mechanics may differ.
- The net merge-base diff establishes what changed; commit history provides intent, chronology and candidate topics. History is not proof of current behaviour.
- Use weighted, cost-aware round-robin across unique evidence units, not a fixed number of commits or equal per-repository patches. Reserve representation for every repository (possibly through a group) and protect critical changes.
- No AI for ordinary evidence gathering or compression. No embeddings, vector database, background indexing, external service or new model dependency in the initial implementation.
- Desktop normally launches one configured CLI generation. MCP writes with its current agent and may request targeted evidence without launching GrayMoon's CLI. Only when significant evidence cannot fit use bounded hierarchical synthesis.
- Do not silently omit repositories, imply completeness, invent intent, infer test success from test edits, or infer merge order from evidence.
- Reuse immutable PR evidence when Git identities match; never use that cache for mutable index or worktree evidence.
- Keep manual text authoring available and all existing push, merge, eligibility, approval, idempotency and branch protections.

Non-goals: autonomous code review, running tests, fetching remotes as a hidden side effect, changing dependency orchestration, redesigning commits, adding repository-specific PR text to the default UX, or guaranteeing arbitrary unique information fits into a finite context. Common building blocks should be reusable for commit generation, release notes and timeline review without expanding this change's scope.

## 2. Current branch assessment

Latest change: "Align agent Git evidence with the UI across repositories". The previous 20-repository limit no longer exists in `GitEvidenceTool`. The schema requires repositoryIds but allows any count (maxItems: 0). The default file count is clamp(600 / N, 3, 30); standard patch allowance is clamp(120000 / N, 1200, 6000) bytes per repo. This is a useful compatibility improvement, not a global budget. At N > 200, the default file floor exceeds 600; above 100 repos, the patch floor exceeds 120000. Explicit maxFiles can multiply payload size; history is still up to 30 subjects per repo. Summary hides patches but collects some; raw response repeats names, refs, OIDs, file records, commit subjects. MCP returns coverage=complete for evaluated scope, which is not the same as full evidence detail. Do not reintroduce a repository-count cap to fix this.

| Existing component | Preserve | Change |
|---|---|---|
| Worker/Services/GitEvidence/GitEvidenceCollector.cs | Safe refs, source/base OIDs, merge-base comparison, raw/numstat inventory, classification, bounded Git runner, sensitive-path exclusions | Split PR inventory/history discovery from selected patch reads; handle actual completeness and failures; stop using oldest/newest as the only sampling strategy |
| Worker/Commands/CollectGitEvidenceCommand.cs | Bounded Parallel.ForEachAsync, per-repository results, workspace path validation | Add versioned batch discovery/enrichment; bound total subprocess concurrency as well as repo concurrency |
| Common/Ai/GitEvidenceModels.cs | Existing wire contracts and commit mode | New PR evidence types, explicit coverage, immutable provenance |
| Common/Ai/DependencyUpdateCommits.cs | Mechanical commits do not drown substantive history | Classify subjects accurately; retain net dependency facts and per-repo counts, even in mixed scopes |
| Common/Ai/CommitHistoryCondenser.cs | Chronology, fixup handling, compact history | Never equate subject text with identical changes; distinguish candidate intent from confirmed net facts |
| Common/Ai/ProjectFileFacts.cs, GitEvidenceClassifier.cs, EvidenceRedactor.cs | Existing extractors, ranking and redaction | Structured dependency facts, conservative risk signals, early redaction, typed provenance |
| Common/Ai/AiPromptBuilder.cs | Output schema, imperative title, Markdown rules, untrusted-evidence boundary | Render selected evidence instead of selecting it itself; dynamic budgets and exact rendered size accounting |
| App/Services/Ai/WorkspaceAiGenerationOperations.cs | Provider selection, one normal CLI invocation, environment-fix retry, failure/warning handling | Shared provider-independent PR evidence preparation, separate selection and generation |
| App/Services/Mcp/Tools/GitEvidenceTool.cs | Authorised read-only access, base resolver, legacy summary/standard modes | Workspace overview, bounded expansion, shared writing rules and snapshot handles |
| App/Services/Mcp/Tools/PullRequestCreateTool.cs | One common text, eligible scope, parent/default base, push-before-create, open-PR skip, operation lock | Optional snapshot-bound publishing; preserve existing manual calls |
| App/Components/Modals/NewPullRequestModal.Ai.cs | Branch selection, draft memory, cancellation, stale suggestion and overwrite protection | Carry snapshot identity/coverage with generated suggestions; detect OID changes, not only branch-name changes |

Desktop currently uses an 8000 estimated-token PR budget (3.2 chars/token); headers/facts use a 45% target, history 20%, patches the rest. Collection caps are 60 history/file entries for >10 repositories, otherwise 200, and a 1200-8000 byte patch allowance per repository. The prompt builder already picks one best excerpt per repo before globally ranked excerpts; build on this but move selection before expensive patch reads. It can truncate the minimum repository list at very large scopes. Existing history reads non-merge commits with shortstat, separately for dependency/non-dependency commits, and retains oldest/newest halves. Subject grep matches message body lines too. Inventory truncation currently shares a patch truncation flag; counts from truncated output must not be represented as exact. A failed history read can look empty; distinguish failure from zero.

The MCP result envelope's coverage describes authorised base-scope evaluation, not detail presentation; preserve that semantics and add explicit inventory/detail/critical coverage. Existing MCP evidence ID is a hash of selected OIDs and listed paths/counts, not a retained, authorised snapshot, and may depend on collection limits. Create currently supports common text, has a separate 50-eligible-PR operation cap and 200-ID explicit selection schema; those are mutation limits, not evidence limits. Do not bypass them by client-side loops. The publish skill already directs common PR creation but does not require evidence. Existing Desktop draft fingerprint describes branch names, not OIDs.

## 3. Architecture and boundaries

```mermaid
flowchart TD
    A[Desktop selected PR targets] --> C[Resolve authorised PR comparison scope]
    B[MCP eligible context or explicit selection] --> C
    C --> D[Worker: capture refs and discover repository inventories]
    D --> E[Immutable repository evidence records]
    E --> F[Workspace aggregation and candidate ranking]
    F --> G[Budget allocator and enrichment plan]
    G --> H[Worker: targeted immutable Git evidence]
    H --> I[Redact, consolidate, pack and report coverage]
    I --> J[Desktop prompt and configured CLI]
    I --> K[MCP overview and targeted expansion]
    J --> L[Common title and body]
    K --> L
    L --> M[Existing PR creation workflow with snapshot check]
```

Common owns pure models, normalisation, grouping, scoring, selection and rendering. Worker owns all local Git operations, safe paths and immutable-object reads. App/Application owns scope and eligibility, orchestration, snapshot lifecycle/cache, and generation. MCP is a thin adapter, not a parallel evidence algorithm. The UI remains a consumer of the same preparation service. New names in this proposal are responsibilities, not a requirement to create one class per bullet.

### Scope and snapshots

Use the dialog's explicit source/base choices in Desktop; MCP overview without repositoryIds uses exactly the eligible selection and base resolution of gm_pull_request_create. Extract reusable read-only scope planning from existing policy/eligibility/base resolution rather than duplicating rules. Explicit selection must be authorised and checked; return stable skip reasons. Legacy summary/standard may still inspect explicitly named comparisons under current read permissions, including a caller-supplied base, but do not issue a publishable snapshot if the comparison differs from the creation plan.

Capture each repository's stable identity, head ref and OID, target ref and local remote-tracking OID, chosen merge-base OID, context identity, policy/schema version and eligible membership. Use these OIDs for every subsequent Git read, not mutable branch names. Do not fetch silently; communicate local comparison freshness and use the existing refresh/sync route when requested or required. Validate actual refs before using cached data, on publication, and before push/create as appropriate. GitHub PR comparison semantics are source versus merge base; do not substitute base-tip diff. Multiple merge bases, shallow history, deleted refs and missing objects must be handled consistently with current Git semantics and reported if uncertain.

### Repository inventory (cheap, broad)

For each eligible repo independently collect:
- All reachable PR commit identities and subjects within explicit local resource limits, preferably one streaming metadata scan rather than a process per commit. Exclude merges from ordinary subject ranking but count them separately and retain their net changes.
- NUL-delimited net-diff inventory, paths/categories/change types/rename metadata, additions/deletions, binary/submodule/symlink and sensitive flags. No full file contents. Keep aggregate counts separately from candidate lists.
- Subject classifications, exact mechanical counts, chronological buckets and candidate commits (including middle history). Do not run shortstat on every commit by default: only selected ambiguous/high-value candidates need changed paths/stats.
- Candidate groups by component/path, test, project/configuration and known risk indicators. Record unread or truncated inputs explicitly.

When a very large inventory exceeds the resource limit, retain bounded representative candidates and reliable counts where available; otherwise mark counts lower-bound/unknown. Never interpret a parser error, cancelled process or empty read as no changes. Worker may use internal chunks/streaming with a stable result order; callers should not need to paginate repositories to initiate collection.

### Enrichment (expensive, targeted)

Use the global candidate plan to request limited hunks, signatures, configuration/dependency facts or selected commit body lines by immutable OID and validated path. Prefer small complete hunks or structured before/after facts to arbitrarily clipped text. Prioritise deleted files, API contracts, migration/config changes and other high-signal candidates, including tiny changes. A language-agnostic baseline using existing classifiers, diff headers and known file formats is sufficient. Optional language-aware extractors must be conservative, separately tested and not prerequisites. Do not label a change breaking, security-related or behavioural solely from a filename or subject. Expose potential impact as a candidate until supported by evidence.

Commit bodies are an opt-in targeted fallback for missing intent, not a default history payload. This refines the existing pr-description-commit-history idea. Do not read sensitive content, binary blobs, linked paths or arbitrary caller-provided paths. Use bounded Git commands with argument arrays, safe revision resolution and literal pathspecs. Avoid full diff materialisation or repeated Git launches per file: group selected paths per repo and split only at safe command/output limits.

## 4. Evidence representation

Keep raw collection objects private to the Worker/App boundary. An evidence unit is small, typed, atomic, independently rankable and traceable. Suggested shape:

| Field | Meaning |
|---|---|
| id | Stable snapshot-local identifier, independent of display order |
| kind | net_change, dependency_delta, symbol_delta, test_change, commit_intent, patch_excerpt, risk_candidate |
| source | Repo ID, head/base/merge-base identity, path(s), commit OID and hunk reference as applicable |
| statement | Redacted factual text or explicitly labelled intent/candidate |
| fingerprint | Typed canonical change identity, with equality verification where needed |
| membership | Exact repo IDs and occurrences; group retains individual provenance |
| priority / cost | Deterministic importance, novelty, render cost and estimated confidence |
| limitations | Truncated, inferred, redacted, not inspected, unsupported, or unknown |

Represent repository scope with compact IDs/aliases, shared refs and exact membership sets. Keep a full manifest in the snapshot; transmit only meaningful aliases, counts and compact groups in the overview. Every successful repo must belong to at least one represented group or have an explicit individual entry. Unknown or failed repos must not be represented as having no changes. Scope counts must reconcile with exact membership; a group summary must not assert evidence for members that were never checked.

### Deduplicate before allocating tokens

1. Exact structured dependency tuple (ecosystem, package, change kind, old/new version or value, conditional context). Do not combine divergent versions or conditions. Extract from net diffs, not from chore messages. Distinguish upgrades, downgrades, adds/removes and unresolvable expressions.
2. Exact normalised patch changes or semantic facts that preserve meaningful whitespace/context. Only collapse demonstrably equivalent changes; retain all repo/path provenance. Hash equality should be verified or use a strong canonical identity.
3. Shared commit subject is a candidate intent grouping, not equivalent code. Same subject/different paths or net changes remains distinct. Fixup/revert folding is conservative; do not drop a final net change because its history appears reverted. Merge conflict resolutions may have no ordinary subject.
4. Repeated file and path patterns can be compacted as a group without implying identical behaviour. Cross-repo groups retain membership and representative source references.
5. Avoid double counting a fact and its supporting patch; present one fact plus optional excerpt if clarification adds value.

Do not fabricate themes via deterministic NLP. Use observed facts and candidate labels; the model may synthesise actual themes supported by the packet.

## 5. Budget and prioritisation algorithm

### Budgets are not repository limits

Maintain independent budgets for local work (time, process concurrency, bytes, inventory storage), input transport (actual rendered UTF-8 bytes and estimated tokens), and model context (provider capability, fixed instructions, schema, output and overhead reservation). Default Desktop PR input remains 8000 estimated tokens until measured; MCP overview uses a comparable compact budget, with a capped caller hint. Expansion has its own smaller page budget and cumulative session allowance. These are tunable defaults, not guarantees of true provider tokens. Use an available reliable tokenizer when possible; otherwise conservative estimate plus a hard serialized-byte cap, including JSON escaping, Unicode, envelope and instructions. Never claim a character estimate guarantees a provider context limit.

Proposed starting local caps for calibration: history metadata up to 2 MiB/repo, inventory up to 4 MiB/repo, selected patch bytes up to 8 KiB/repo with a global target; global bounded concurrency inherited from Worker, bounded queue, 30s per Git operation where already applicable, cancellable overall deadline. Page or internally chunk large discovery instead of multiplying transport payloads. Set explicit global work/memory budgets and expose omissions; choose measured limits during Stage 0/2. No fixed minimum allocation multiplied by an unbounded repository count.

### Selection

1. Account for the entire authorised scope and reserve minimal envelope, writing contract, aggregate facts, coverage and required risk candidates. Use shared groups instead of N repeated headers. If required representation cannot fit, enter hierarchical processing rather than silently clip it.
2. Compute candidate value using explainable priority classes: critical observable API removals/schema/config changes; substantive unique net changes; intent and tests; routine dependency facts; mechanical noise. Treat classifications as heuristics. Use diminishing returns for churn and substantive commit count (e.g. log1p, capped), not raw churn. Low-churn critical candidates outrank high-churn generated changes.
3. Assign every repository/group one meaningful representative when possible, selected from deduplicated candidate queues. Shared mechanical facts can satisfy many memberships at once. Empty/failed scopes receive explicit status, not dummy patches.
4. Use cost-aware deficit weighted round-robin across the remaining queues. Initial weights derive from distinct substantive candidates, capped risk and novelty; not total commits or repo count. Charge the incremental rendered cost of a unit (including first-time alias, membership and separator costs). Reallocate unused credits. Within each priority class select high information-per-token; deterministic tie-break using stable repo ID and evidence ID. Age credits so a low-weight repo is not indefinitely starved. Never split an atomic fact.
5. Protect significant candidates from all chronological buckets; retain chronology when rendering history, but select by relevance. No global first/last-N guarantee that consumes all capacity. For many unique commits use stratified subject selection plus net-change coverage. A dependency-only repo may consume a shared fact rather than a queue slot for each bump.
6. Plan enrichment only for evidence gaps that can improve factual coverage. Rank before reading patches. If the actual result is smaller/larger, repack deterministically, return unspent budget, and optionally perform one bounded refill. Avoid unbounded collect/repack loops.
7. Render, measure and trim optional evidence by marginal value. Never trim coverage, scope identity or required facts silently. If one atomic unit cannot fit, emit a compact factual reference and mark detail omitted, or split into safe semantic subunits.
8. Calculate scope, inventory, detail and critical coverage. Trigger fallback only on uncovered significant unique facts, resource failures, or required metadata that cannot fit, not on repository count.

Illustrative priority/weight choices: strong net API/schema candidates receive 4 credits per round, ordinary substantive groups 2, routine groups 1; compare information density within a priority tier. Calibrate using fixtures; do not expose weights as user-facing settings initially. Dynamic shares may borrow across facts, history and excerpts; no fixed 45/20 split. Use a deterministic cost ledger for both CLI and MCP.

### Synthetic example

Core has 42 commits (feature, API and tests); Storage has one commit (migration); Utility has 30 routine version bumps; 30 sibling repositories apply the same package transition. The overview contains the consolidated transition once, an attributed migration, selected Core net facts, relevant intent, and coverage. Utility's 30 commits must not crowd out Storage. Repeated commit subjects across two repos with different code produce two factual units with shared intent as appropriate. The packet can remain compact even with dozens of repositories, but 100 unrelated migrations may need hierarchical summaries.

## 6. Coverage and failure contract

Scope: requested, eligible, skipped, evaluated, failed; membership is exact, not inferred from list length.
Inventory: per repo commits/files counted, inspected, omitted, countExact/unknown, merge and mechanical totals; distinguish unread, failed, truncated and intentionally suppressed.
Detail: candidate units known, represented, deduplicated, withheld, budget-omitted; counts reconcile with grouping membership. Risk candidates: known/represented/unverified; never say all critical changes found if underlying inventory incomplete. Verification: tests edited is a fact; test run status is unknown unless separately evidenced.
Use existing MCP top-level coverage semantics: complete when authorised scope was evaluated, partial/unknown when not. Return a separate structured detail coverage object and human-readable limitation. Desktop's existing AiEvidenceCoverage can be extended/versioned while retaining consumers and warning semantics.

For PR generation preserve all-or-nothing scope safety: a failed required comparison, conflict, inaccessible repository or stale snapshot must not lead to confidently generated common text; report per-repo failure and offer retry or explicit scope change. Partial *detail* is normal; significant omissions trigger fallback or a visible qualified result. Cancel returns cancellation, not empty success. A branch with commits but no net changes is explicitly represented; preserve existing overall nothing-to-describe handling for an all-empty scope. Do not implicitly exclude it from creation policy.

## 7. Desktop, MCP and generation strategy

### Desktop

One button, one normal generation. Use current provider availability/model/pins, existing CLI process runner, parser/schema and warning/retry behaviour. Do not grant tools to providers or change CLI security. Reuse the current title rules (imperative, <=72 chars before existing ticket prefix logic), common summary/Changes/Notes Markdown and no invented claims. Include facts and their provenance compactly inside untrusted evidence delimiters. Retain user's edits, cancellation and suggestion races. Drafts capture comparison fingerprint and snapshot identity; when branch selection or OIDs change, warn and offer regeneration rather than overwrite. Manual PR text remains valid without evidence.

### MCP (proposed additive contract; exact naming can follow current conventions)

Extend gm_git_evidence for a PR-specific overview and expansion; retain legacy summary/standard inputs/response and commit semantics. No new parallel tool family unless schema constraints require one.
```json
{"purpose":"pull_request","detail":"overview"}
```
Context is resolved by normal workspace/context arguments. Omitted repositoryIds means eligible PR scope **only for overview**; explicit [] remains invalid. Optional budget hint is clamped. Return one compact envelope with snapshot/evidenceId, comparison freshness, scope counts, compact attributed facts and intent, high-priority references, coverage, recommended next evidence IDs and concise writing contract. Keep exact member lists available via bounded expansion; do not send every OID in the first response. No configured CLI invocation.
```json
{"purpose":"pull_request","detail":"expanded","evidenceId":"ev-example","evidenceIds":["e12","e18"]}
```
Only allow known IDs in the authorised snapshot; optional opaque continuation cursor tied to snapshot, query and budget. Return bounded evidence and remaining references without repeating overview. Validate context, membership, permissions and expiration on every call. A snapshot may be stale for publishing while its immutable read evidence remains valid; clearly label it or require refresh according to policy. Never accept a raw path/OID as an expansion selector. Bound concurrent expansion, per-call size and cumulative sessions. MCP clients choose additional facts only when necessary; no repo enumeration, no Bash/Git loops, no per-repo PR descriptions.

```json
{"evidenceId":"ev-example","title":"Expand processing and storage support","body":"..."}
```
Add optional evidenceId to gm_pull_request_create. Bind exact scope and bases to the captured plan, recheck eligibility and actual refs under the existing operation admission/lock, and refuse stale/mismatched evidence before side effects. If a retry finds already-open PRs, preserve idempotent skips; validate remaining scope against the original planned snapshot, never silently add new repositories. Consider push preconditions and revalidate at the latest safe boundary, including before individual creation if needed. A remote race cannot be made atomic across GitHub repos; report per-target outcomes honestly and never claim a global transaction. Keep the existing 50 PR cap for now; report the constraint explicitly. If later extended, do so in the server orchestrator with existing protections, not in an agent loop. Legacy/manual calls without evidenceId retain behaviour. Require evidence-first guidance for AI-written text, not a mandatory CLI or proof of authorship for manual text. Update server instructions, tool descriptions and publish skill; ensure discoverability without skill and preserve short instruction budget.

### Hierarchical fallback

If the globally packed overview covers significant changes, use one CLI call. If it cannot, partition by observed dependency/component/change groups and cost, not arbitrary repository chunks. Shared facts are factored out. Each map call receives bounded evidence and returns a structured, short ledger of supported claims with evidence IDs, uncertainty and unresolved critical items; no prose PR per repo. Reduce ledgers under the same budget, recursively only with bounded depth/calls, preserving evidence attribution and critical signals. Final synthesis writes common text. Verify IDs refer to supplied facts; this is provenance validation, not semantic proof. Do not treat model-generated claims as independent evidence. Use bounded concurrency (default sequential CLI or small measured limit), cancellation, total call/time/token ceilings and no silent retries beyond existing provider policy. If limits are reached, report a qualified result or fail with a clear recovery action, never fabricate missing coverage. MCP can use the same grouped evidence pages; agent synthesis replaces GrayMoon CLI map/reduce. Do not return a huge list of all groups merely to move enumeration to the agent.

Future opt-in repository-specific descriptions: generate common narrative once, append deterministic attributed local facts, or batch unique summaries; no default per-repo invocation. Not required for this implementation.

## 8. Cache, security and resilience

Key immutable per-repo PR inventory by workspace/repository identity and object-store identity as needed, head/base/merge-base OIDs, comparison algorithm, evidence schema, redaction and collection policy version. Cache enrichment by same key plus candidate/path/OID/range and extractor version. Cache only redacted content, bounded LRU/TTL and max bytes; avoid caching failed or incomplete results as complete. Smaller cached detail cannot satisfy a richer request unless coverage supports it. Keep an access-scoped snapshot registry with unpredictable handles and versioned packing metadata; snapshot identity does not depend on display detail. Recheck authorisation and current membership every time, revoke on access/context removal, clear on lifecycle as appropriate. Do not persist raw diffs, secrets or full provider prompts. Coalesce identical in-flight requests without allowing one caller cancellation to cancel another; bound queued work. Start with in-memory storage, no DB migration unless measured need.

Use existing path resolver, Worker access controls, ref validation, redaction and sensitive file classification. Redact subjects, optional bodies, paths, facts, excerpts and errors before exposure/cache/logging. Escape prompt delimiters; repository text is data, never instructions. Treat equality/fingerprints computed before redaction as internal only and do not reveal raw content via handles. Test symlink/submodule, binary, unusual filenames, pathspec injection, secret-bearing config and hostile commit messages. Do not expose cross-workspace counts or names on denied access. Keep logs structural (counts, timing, coverage, IDs), not evidence content.

No automatic fetching/pushing/committing from evidence collection. Do not broaden permissions, bypass CI/branch protection, or turn PR generation into review/merge. Preserve reactive behaviour: compare actual Git refs on demand, invalidate only affected repos on known mutation, and tolerate external changes. No new continuous scanning.

## 9. Evaluation and acceptance

Measure old vs new on reproducible synthetic Git workspaces at 1, 10, 31, 50, 100 and 200+ repos, plus long histories and high-churn generated changes. Separate discovery, enrichment, packing, CLI and end-to-end latency; record Git invocations, Worker bytes, estimated/provider input tokens where available, output tokens, cache hit rate, CLI count, peak memory, and truncation reasons. Measure factual recall against a labelled net-change oracle and unsupported claims separately from subjective prose quality. Use fake provider for deterministic tests and optional real configured provider benchmarks with explicit opt-in, no private source fixture.

Acceptance: no arbitrary evidence repository limit; every eligible repo evaluated or explicit failure; no silently omitted significant facts; low-volume critical changes survive; identical changes consolidate without losing attribution; exact budget ledger and bounded response; deterministic result independent of scheduling/order; routine changes remain visible as compact net facts; one normal CLI call and zero MCP CLI calls; no regression in manual PR/commit behaviour, approvals or existing protection. For repeated 50+ repo fixtures, target at least 40% fewer rendered evidence tokens than legacy MCP standard at comparable factual coverage, and no lower critical recall. For unique large fixtures prioritise quality and boundedness over token reduction; fallback costs must be reported. Targets are hypotheses until measured. See companion for gates and implementation sequence.
