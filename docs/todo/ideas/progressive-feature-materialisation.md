# Progressive Feature materialisation

**Status:** Proposal. Not started. No code is changed by this note.
**Written:** 2026-12-28, from the work item "Progressive Feature Materialisation".
**Code read:** `main` at `fb3a057`. The work item names the `engineering` branch as the baseline. Check that branch before the design gate.
**Writing rule:** ASD-STE100 style, checked by hand. Diagrams first, text second.

## 1. Purpose

A Feature can hold a subset of the workspace repositories. A Feature can grow during its life. Only MCP exposes this. The desktop gets no new controls.

```mermaid
flowchart LR
    subgraph Today
        T1["Workspace: N repositories"] --> T2["Feature: all N repositories"]
    end
    subgraph Target
        G1["Workspace: N repositories"] --> G2["Feature: M repositories"]
        G2 -->|"gm_feature_add_repositories"| G3["Feature: M plus K repositories"]
    end
```

Scope rules:

- The workspace defines what is available.
- The Feature defines what is required.
- The change adds no new Feature type and no sparse entity.
- Feature name, context ID and directory do not change.

## 2. Model

The membership model already exists. Use it. Do not add a parallel one.

```mermaid
classDiagram
    class Workspace
    class WorkspaceRepository {
        Role
        RepositoryId
    }
    class WorkspaceFeatureContext
    class WorkspaceFeatureRepository {
        BaseCommitSha
        PinnedTag
        IsReferenceSnapshot
    }
    Workspace "1" --> "*" WorkspaceRepository : registers
    Workspace "1" --> "*" WorkspaceFeatureContext : has
    WorkspaceFeatureContext "1" --> "*" WorkspaceFeatureRepository : members
    WorkspaceFeatureRepository "*" --> "1" WorkspaceRepository : refers to
```

Rules for the model:

- A row in `WorkspaceFeatureRepositories` is a member.
- No row means the repository is absent. Absent is not an error.
- A Workspace-role repository is always a member of a scoped Feature.
- `RepositoryId` and `WorkspaceRepositoryId` are different keys. Use each one where it belongs.

## 3. Membership states

Each pair of Feature and repository has one state.

```mermaid
stateDiagram-v2
    [*] --> Absent
    Absent --> Admitting : add requested, intent stored
    Admitting --> Member : worktree made, state stored
    Admitting --> Interrupted : failure or restart
    Interrupted --> Admitting : retry reconciles disk and rows
    Member --> Member : repeated add is a no-op
    Absent --> Absent : not requested
```

Rules for the states:

- Absent is never repaired. It is never materialised by a normal operation.
- Interrupted keeps the successful work of other repositories.
- A retry checks the disk, the Git branch and the rows before it changes anything.

Open decision D1 decides where the admission intent is stored. See section 15.

## 4. MCP contracts

Both tools use the same admission service. Do not write two admission paths.

```mermaid
sequenceDiagram
    participant Agent
    participant MCP as GrayMoon MCP
    participant App as App services
    participant Worker
    participant CG as CodeGraph
    Agent->>MCP: gm_feature_create with repositoryIds
    MCP->>App: check access and capability
    App->>App: validate IDs and eligibility
    App->>App: admit each repository
    App->>Worker: create worktrees
    Worker-->>App: result per repository
    App-->>MCP: membership and per-repository outcomes
    MCP-->>Agent: actual membership
    App-)CG: explicit sync when needed, in background
```

Rules for the contracts:

- Omitting `repositoryIds` keeps the current full behaviour.
- An empty array is refused.
- Unknown IDs and IDs from another Workspace are refused before any change.
- Added repositories return the same outcome shape as today.
- The tools never change the desktop's selected context.
- There is no remove tool in this work.

## 5. Admission pipeline

This pipeline runs for each new repository. Create and add both use it.

```mermaid
flowchart TD
    A["Request with repository IDs"] --> B{"IDs valid and in this Workspace?"}
    B -- no --> R1["Refuse before any change"]
    B -- yes --> C{"Already a member?"}
    C -- yes --> N1["Success, no change"]
    C -- no --> D["Resolve parent branch, tag and HEAD"]
    D --> E["Compare stored state with the checkout"]
    E --> F{"Branch collision or worktree in use?"}
    F -- yes --> R2["Refuse this repository only"]
    F -- no --> G["Store admission intent"]
    G --> H["Worker creates worktree"]
    H -- failure --> R3["Keep intent for retry"]
    H -- success --> I["Store state and branch provenance"]
    I --> J["Seed projections for this member"]
    J --> K["Finalise monitoring, dependencies and version"]
    K --> S["Success"]
```

Rules for the pipeline:

- A refused repository does not stop the other repositories.
- A failed worktree keeps its intent. No successful repository is removed.
- The parent baseline is the one that is validated now. The default branch is never used in its place.
- Adding a repository never changes the base commit or provenance of existing members.

## 6. Membership guard

This guard protects every path lookup. It is the most important rule in the work item.

```mermaid
flowchart TD
    P["Operation needs a repository path"] --> M{"Member of this Feature?"}
    M -- yes --> U{"Worktree present and usable?"}
    U -- yes --> OK["Return the Feature path"]
    U -- no --> REP["Existing repair path, members only"]
    M -- no --> X["Structured error: not a Feature member"]
    X --> H["Hint: call gm_feature_add_repositories"]
    X --> NO["No change. No main checkout. No calculated path."]
```

The guard applies to these states. None of them is an error for an absent repository:

- missing worktree, failed repository, unsynchronised repository;
- repository that needs repair, empty repository, unknown Git status;
- repository eligible for change, repository that needs automatic admission.

Separate two functions in the code:

- **Destination calculation.** Used only when a worktree is created.
- **Resolution of an existing path.** Used by every other operation. It must refuse non-members.

## 7. Projection seeding

Today the seeding loads every workspace link. This was verified in the code.

- `SeedInitialFeatureProjectionsAsync` at `WorkspaceFeatureOperations.cs:2190` reads `WorkspaceRepositories` for the whole Workspace (line 2198).
- Existing rows are reconciled for structure only (lines 2232 to 2262). GitVersion, sync status and commit counts are kept.

```mermaid
flowchart LR
    ALL["All workspace links"] --> F{"Member of this Feature?"}
    F -- no --> SKIP["Skip completely"]
    F -- yes --> EX{"Row exists?"}
    EX -- yes --> REC["Reconcile structure only"]
    EX -- no --> INS["Insert the row"]
    REC --> DEP["Recompute dependencies for members"]
    INS --> DEP
```

Rules for seeding:

- Only members get Feature-scoped repository and project projections.
- Workspace-global generated packages keep their current meaning.
- A repeated seed is safe. A seed never overwrites newer state with stale workspace state.

## 8. Dependency scopes

Three scopes must stay apart. Each one has its own rule.

```mermaid
flowchart TD
    DG["Workspace dependency graph, cached"] --> MS["Modification scope: Feature members"]
    DG --> KS["Knowledge scope: other repositories"]
    DG --> IS["Potential impact: downstream consumers"]
    MS --> MAT["Materialised with worktrees"]
    KS --> META["Metadata and graph only, no worktree"]
    IS --> REP["Reported as evidence"]
    REP --> DEC["Agent decides whether to add"]
```

Rules for dependencies:

- A dependency relation alone never adds a worktree.
- The Feature graph and the workspace-wide impact are reported as two different results.
- An analysis is not called complete while members are missing from it. The report must say which repositories were not analysed.
- A required change outside the Feature returns evidence. It never edits the main checkout and never adds a member on its own.

## 9. CodeGraph synchronisation

The design uses CodeGraph's own watcher first. A GrayMoon watcher is not built. A full rebuild is not a fallback.

```mermaid
flowchart TD
    A["Repository admitted"] --> B["Git state stored"]
    B --> C{"CodeGraph enabled and index present?"}
    C -- no --> D["Git ready, index not built"]
    C -- yes --> E{"Daemon discovers the new directory?"}
    E -- yes --> F["CodeGraph indexes incrementally"]
    E -- no --> G["Explicit sync, one per Feature"]
    G --> H{"Another process holds the lock?"}
    H -- yes --> I["Join the running sync"]
    H -- no --> J["Run incremental sync"]
    F --> K["Report index state"]
    J --> K
    I --> K
    G -. "sync fails" .-> L["Index state failed. Admission stays successful."]
```

Rules for CodeGraph:

- Keep the full include list in `codegraph.json`. Do not rewrite it for membership.
- Git readiness and index readiness are reported apart.
- A failed sync never undoes a successful admission.
- Duplicate sync requests are merged.
- The current `CodeGraphCli` has init, watch, uninit and kill. It has no incremental sync yet. Add one only if the upstream check proves it is needed (see section 14).

Related open defect: `codegraph-index-build-writes-config-in-main-checkout`. It affects whether `codegraph.json` can change in the main checkout. Settle it before this work.

## 10. Concurrency and recovery

Two agents add the same repository at the same time. Only one membership row results.

```mermaid
sequenceDiagram
    participant A1 as Agent 1
    participant A2 as Agent 2
    participant Svc as Admission service
    participant DB as Database
    A1->>Svc: add repository 31
    A2->>Svc: add repository 31
    Svc->>DB: take existing operation lock
    Svc->>DB: first caller stores intent
    Note over Svc,DB: second caller waits for the lock
    Svc->>DB: store the member row once
    Svc-->>A1: added
    Svc-->>A2: already a member, no change
```

Recovery rules:

- A partly successful call keeps every success.
- No successful admission is rolled back because another repository failed.
- A restart resumes from the stored intent. It does not repeat finished steps.
- Structural changes make cached context revisions and operation plans stale.
- Repository addition and each of these must be tested against each other: Feature removal, dependency update, publish, merge, repair, effective-version resolution, hook notification and CodeGraph sync.

## 11. Work breakdown

Each step has a dependency. A step can start only after its parents are done.

```mermaid
flowchart LR
    W1["1. Membership guard"] --> W2["2. Extract admission service"]
    W2 --> W3["3. Create with repositoryIds"]
    W2 --> W4["4. Add repositories tool"]
    W1 --> W5["5. Scoped projection seeding"]
    W5 --> W3
    W3 --> W6["6. Dependency scopes"]
    W4 --> W7["7. CodeGraph sync"]
    W6 --> W8["8. Skills and documents"]
    W7 --> W8
    W8 --> W9["9. Critical review and measurement"]
```

Step 1 comes first. Without it, no scoped Feature can be used safely.

## 12. Verification plan

Every test must fail on the old code where the old code is wrong.

```mermaid
mindmap
  root((Tests))
    Creation
      Full creation unchanged
      Scoped membership is exact
      Workspace role included
      Invalid IDs refused before change
      Unrelated broken repository does not block
    Addition
      Repeat is a no-op
      Concurrent adds make one row
      Interrupted add recovers
      Changes are kept
    Isolation
      Non-member path refused
      Main checkout untouched
      Dependency bounds respected
    CodeGraph
      New directory discovered
      Failure keeps admission
      No tracked config change
```

Test environments:

- Windows and Linux, where available.
- Nested worktree layout, as GrayMoon uses it.
- Daemon running, and daemon stopped then started again.

## 13. Measurement plan

No result is claimed before it is measured. The table lists what to measure.

| Case | Workspace sizes | Measured values |
|---|---|---|
| Full Feature creation | 10, 30, 100 repositories | Time to usable worktrees, time to version, time to CodeGraph query |
| Scoped creation | 10, 30, 100 repositories | Same values, plus Git process count and Worker commands |
| One repository added | 10, 30, 100 repositories | Same values, plus database writes |
| Several repositories added | 10, 30, 100 repositories | Same values, plus watcher registrations |

Results are labelled "measured" or "estimated". Estimates are never shown as measurements.

## 14. Facts and checks

| Fact | Status | Evidence |
|---|---|---|
| `WorkspaceFeatureRepository` is the membership model | Verified | Model file and about 80 callers |
| Seeding loads all workspace links | Verified | `WorkspaceFeatureOperations.cs:2198` |
| Existing rows are reconciled for structure only | Verified | `WorkspaceFeatureOperations.cs:2232` to `2262` |
| `CodeGraphCli` has init, watch, uninit and kill | Verified | `CodeGraphCli.cs` |
| `CodeGraphCli` has an incremental sync | Not present | Not in the current class |
| `codegraph sync` semantics and the watcher on nested worktrees | To verify | Upstream source and a real test on the GrayMoon layout |
| Index build writes config in the main checkout | Open defect | Defect note |
| Work is on `engineering` | To verify | This note read `main` |

## 15. Open decisions

Each decision has a recommendation. The owner decides each one. They are decided one at a time.

1. **D1. Where the admission intent is stored.** Recommendation: reuse the existing operation record if it can hold one row per repository. This avoids a database migration.
2. **D2. Whether to add an explicit CodeGraph sync.** Recommendation: decide after the upstream test in section 14. Do not add a full rebuild.
3. **D3. Expected-base validation.** Recommendation: leave it out of the first version. Store the base commit and provenance, which already gives reproducibility.
4. **D4. Config written in the main checkout.** Recommendation: settle the open defect first, because this design depends on it.
5. **D5. Baseline branch.** Recommendation: confirm `engineering` and rebase this note on it before the design gate.

## 16. Design gate

Implementation starts only when:

- D1 to D5 are decided;
- the section 14 checks are done, with their results written here;
- the membership guard in section 6 has a failing test that shows the current gap.

Until then, no code is changed.
