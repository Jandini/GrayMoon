# MCP "create workspace prs": what happened to the 31 Edx1 pull requests

**Priority: HIGH.** Written 2026-12-15. Since 2026-12-20 `gm_git_evidence` no longer exists: without a title and body the pinned AI provider writes the text, and otherwise the agent brings its own. Earlier status: dependency update commits are filtered (see "Built"); since 2026-12-18 `gm_pull_request_create` without a title and body has the pinned AI provider write the text as New Pull Request does, and an agent's own text comes from the `gm_git_evidence` overview; check what is left of "What needs to change" against that.

## Built (2026-12-15)

- **Dependency update commits leave the history.** Of the 386 Edx1 commits, most were `chore(deps)` commits that Update and Push writes in every repository. The Worker now reads them apart from the other commits (`git log --grep`, basic regular expression, no case), so they never use the per-repository history cap. `DependencyUpdateCommits.Apply` then decides once for the whole evidence: when any repository has another commit, every `chore(deps)` commit is left out and counted. The prompt's coverage line says "N dependency update commits (chore(deps)) left out", and `gm_git_evidence` returns `dependencyCommitsLeftOut`. When there is no other commit, the dependency commits are the history. This runs in `CollectEvidenceAsync`, so New Pull Request and `gm_git_evidence` get the same history. One known limit: a commit whose message *body* has a line that starts with `chore(deps)` also counts as a dependency update, because `git log --grep` matches every line of the message.
- **Repository limit.** New Pull Request has no limit on the number of repositories: `WorkspaceAiGenerationOperations.RunAsync` shares the budget, so more repositories means less room for each. The limit of 20 exists only in the MCP tool `gm_git_evidence` (`GitEvidenceTool.MaxRepositories`).

On 2026-12-15 at 03:12 (+05:30), the prompt "create workspace prs" in Claude Code opened 31 pull requests for the Edx1 Workspace (workspace 14, context 85, branch `meta-text` to `main`) through the GrayMoon MCP server. The pull requests were opened correctly. Their titles and descriptions are not usable.

This note is built from two sources:

- the GrayMoon Desktop log `%LocalAppData%\GrayMoon\Logs\desktop-20261215.log` (App 0.4.1-mcp.35)
- the Claude Code transcript of that session, `~/.claude/projects/C--Workspace-Edx1/258c72da-f43c-48b7-af95-a39da84da70a.jsonl`

## Expected

The person expected the same result as New Pull Request with the AI button in GrayMoon. GrayMoon collects the data, and the text is written the same way. The only difference is that the MCP client (the agent) writes the text instead of the configured AI CLI. The result is one title and one description, shared by every pull request.

## What happened

### Timeline

| Time | Source | Event |
|---|---|---|
| 03:03:20, 03:03:38 | log | Two AI runs from the UI (`CollectGitEvidence`, `GenerateAiText`). Both are **commit messages** from Git Changes (`AI generation. Kind=Commit Provider=codex`), not pull request text. |
| 03:04 | log | Desktop updated from 0.4.1-mcp.30 to 0.4.1-mcp.35. |
| 03:11:57 | log | MCP session starts (`claude-code 2.1.347`): `server/discover`, `tools/list`. |
| - | transcript | The agent loads 5 tools with ToolSearch: `gm_pull_request_create`, `gm_workspace_status`, `gm_workspace_list`, `gm_operation_status`, `gm_push_plan`. It does **not** load `gm_git_evidence`, and it does **not** load the `graymoon-publish` skill. |
| - | transcript | It reads `.graymoon/context.json` (workspace 14, context 85). |
| 03:12:14 | log + transcript | `gm_workspace_status` with no selection. The result is `no_match`, because nothing needs attention. |
| 03:12:15 | log + transcript | `gm_workspace_status` with `select: all`. The result has branch, head, sync, version and level for 31 repositories. It has no commit or change content. |
| - | transcript | The agent runs **one Bash loop of its own** over every `Edx1.*` folder: `git rev-list --count origin/main..HEAD` and `git log -1 --format=%s origin/main..HEAD`. GrayMoon does not log this. |
| 03:12:42 | log + transcript | `gm_pull_request_create` with 31 items, each with its own title and body. GrayMoon creates 31 pull requests in about 4 s. |
| 03:12:48 | log | `gm_operation_status` with `cursor: "20"`, refused `CursorStale`. The agent made up the cursor. |
| 03:12:49 | log | `gm_operation_status` with `limit: 50`, which lists all 31. |

The GrayMoon log has **no `CollectGitEvidence` between 03:11:57 and 03:12:42**, and no `gm_git_evidence` call in the whole session. GrayMoon gathered no data for the text.

### The only data the text came from

The agent's Bash loop printed one line per repository: how many commits are ahead of `origin/main`, and the subject of the **newest** commit.

```
Edx1.Artifact 7 chore(deps): update package versions
Edx1.Cli 38 chore(deps): update package versions
Edx1.Compression 3 chore(deps): update package versions
Edx1.Cryptography 3 Expand text decoding and update test conventions
Edx1.Disk 2 chore(deps): update package versions
Edx1.Expander 40 chore(deps): update package versions
Edx1.File.Archive 4 chore(deps): update package versions
Edx1.File.Audio 2 chore(deps): update package versions
Edx1.File.Backup 12 chore(deps): update package versions
Edx1.File.Database 1 Expand text decoding and update test conventions
Edx1.File.Disk 11 chore(deps): update package versions
Edx1.File.Document 31 Update document milestone tracking and remove temporary dependency
Edx1.File.Email 29 chore(deps): update package versions
Edx1.File.Forensic 3 chore(deps): update package versions
Edx1.File.Mailbox 28 chore(deps): update package versions
Edx1.File.Picture 12 chore(deps): update package versions
Edx1.File.Video 12 chore(deps): update package versions
Edx1.FileSystem.Apple 3 chore(deps): update package versions
Edx1.FileSystem.Linux 2 chore(deps): update package versions
Edx1.FileSystem.Windows 4 Update unsupported code page test cases
Edx1.FileSystem 2 chore(deps): update package versions
Edx1.Finder 14 chore(deps): update package versions
Edx1.Format 19 Expand extraction controls and validation
Edx1.Hash 2 chore(deps): update package versions
Edx1.IO 1 Expand text decoding and update test conventions
Edx1.Lab 9 chore(deps): update package versions
Edx1.Mapi 14 Expand text extraction and decoding support
Edx1.Metadata 6 Expand text decoding and update test conventions
Edx1.MimeType 9 Expand document extraction and text encoding support
Edx1.Text 11 Expand document extraction and text encoding support
. 52 chore(deps): update versions (1)
```

The branches hold **386 commits**. The agent read **31 subjects**, and **21** of them are the dependency bump that Update and Push adds at the end of a branch. It read no files, no diffs and no earlier commits.

### How that became the text

- **Title:** "Text and metadata extraction (meta-text)". The agent made it up from the branch name and the few subjects that were not dependency bumps. It is not in the imperative mood, and it ends with the branch name in parentheses.
- **Body:** one body per repository, each made from that repository's single newest subject:
  - newest subject "Expand text decoding and update test conventions" gives "text decoding and test convention updates"
  - newest subject "chore(deps): ..." gives "package pin updates", or just "Part of the workspace-wide `meta-text` change." when nothing was left to say
  - Edx1.Workspace: "docs, tooling and version pins", with nothing behind it
- **Invented claims:** "Merge in publish order (IO first, Cli and the workspace last)" and "Merge last, after the sibling repositories." No data said this. The agent guessed it from the dependency levels in `gm_workspace_status`.
- The repositories with the most work (Expander 40 commits, Cli 38, Document 31, Email 29, Mailbox 28, the Workspace 52) got the emptiest bodies, because their newest commit was a dependency bump.

The agent also ignored the server instruction "never loop, chain or order repositories yourself": it looped `git` over 31 folders itself.

## What New Pull Request with AI would have done

The text the UI would have written cannot be reproduced now. It is not stored anywhere, and New Pull Request no longer offers these repositories because each one has an open pull request. What the UI does is fully fixed by code, though. For this Workspace context it is:

1. **Repositories.** `OpenPullRequestDialogCoreAsync` (`WorkspaceRepositories.PullRequests.cs`) offers the repositories that may get a pull request: on a branch that is not the default one, with commits ahead, and no open pull request. In the Workspace context the target is the default branch, `main`. All 31 had commits ahead, so the set would very likely have been the same 31.
2. **One click, one generation for all of them.** `NewPullRequestModal.GeneratePullRequestTextAsync` builds one `AiPullRequestScope` (each repository with its source and selected target) and calls `IWorkspaceAiGenerationOperations.GeneratePullRequestTextAsync`.
3. **Evidence, in one Worker request.** `WorkspaceAiGenerationOperations.RunAsync` sets limits from the number of repositories. For 31 repositories: up to 60 history commits each (so all 386 commits are read; the largest branch has 52), 60 listed files each, and 1,200 bytes of patch each. `CollectGitEvidence` compares each source branch with its target from the merge base.
4. **One prompt under one budget.** `AiPromptBuilder.BuildPullRequest`, at 8,000 tokens (about 25,600 characters):
   - a header for every repository: compare refs, commit count, totals and top files, so no repository is left out
   - dependency changes in project files collapsed across repositories ("X 1.2 -> 1.3 in 40 project files (25 repositories)")
   - the **condensed history** (`CommitHistoryCondenser`), oldest first. The same subject in several repositories becomes one line that names them. Fixups are folded and reverts dropped. When space runs out, low-signal commits such as the small `chore(deps)` bumps are dropped first. So the 386 commits become the feature work plus a few dependency lines, instead of 21 copies of "update package versions".
   - patch excerpts, the best one of every repository first, and identical changes shown once
   - a coverage line that says whether the evidence is partial
5. **Fixed writing rules** (`AiPromptBuilder.PullRequestSystemPrompt`): the title is one imperative line of at most 72 characters for the change as a whole. The description is a summary paragraph, then `## Changes` with bullets grouped by theme (naming a repository when a change belongs to it), then `## Notes` only for breaking changes, migrations or follow-up work the evidence shows. Nothing may be invented.
6. **The answer:** a strict JSON `{title, description}`. The branch's ticket id is put in front of the title (`PullRequestTitleHelper.PrefixWithTicket`; `meta-text` has none). The person can edit it, and then **the same title and body go to every pull request** (`WorkspaceRepositories.PullRequests.cs`, `Title = form.Title, Body = form.Body`).

## Why MCP did not do the same

| # | Gap | Where |
|---|---|---|
| 1 | Nothing tells the agent to collect evidence before it writes pull request text. The server instructions say nothing about the text. The `graymoon-publish` skill says "one title and body for all", but it does not name `gm_git_evidence`. The agent did not even load that skill. | `McpServerInstructions.cs`, `Resources/AgentSkills/graymoon-publish/SKILL.md` |
| 2 | `gm_pull_request_create` asks for a title (required) and a body per repository. "One text for all" is not a way to call it, so the agent wrote 31 texts. | `PullRequestCreateTool.cs` |
| 3 | Even when called, `gm_git_evidence` is not what the UI sends to the CLI. It returns raw JSON per repository: no condensed history, no collapsed dependency facts, no shared budget, no coverage line and **no writing rules**. Each agent then decides on its own what a good pull request text is. | `GitEvidenceTool.cs` |
| 4 | `gm_git_evidence` takes at most 20 repositories (`MaxRepositories = 20`). This Workspace has 31, so it would have been refused, or split into two partial views. Its limits are per repository (30 history commits, its own patch sizes) and differ from the UI's (60 commits for more than 10 repositories). | `GitEvidenceTool.cs` |
| 5 | MCP picks the repositories differently. The UI applies `OpenPullRequestDialogCoreAsync`. MCP takes the list from the agent and checks only branch, upstream and base. In a Feature, MCP uses the default branch while the UI uses the Feature's parent branch (`NewPullRequestTargetBranch.ResolveInitialBase`). | `PullRequestCreateTool.cs` |
| 6 | "Never loop repositories" is only an instruction. The agent can still run `git` across every folder and write from that. Only a tool that is clearly easier and better than doing it by hand prevents this. | server instructions |

Gaps 2, 4 and 5 are already listed in `docs/todo/ideas/mcp-workspace-level-tools.md` ("Changes needed" 1 to 6). Gaps 1 and 3 are not, and they are why the text was rubbish.

## What needs to change

The goal is "the UI's AI button, with the agent as the provider". So MCP has to give the agent **exactly what the UI gives the CLI**, and then take back **one** title and body.

1. **Step 1, one call returns the UI's prompt.** For `purpose: pull_request`, a new tool or a mode of `gm_git_evidence`:
   - selects the repositories with the UI's rules (gap 5)
   - collects evidence with the UI's limits (`RunAsync`)
   - returns the output of `AiPromptBuilder.BuildPullRequest`: the system prompt, the evidence block, the JSON schema and the coverage
   - also returns `planId`, `excluded`, `unpushed`, `uncommitted` and the ticket id
   - has no 20-repository limit, because the budget is shared, as in the UI

   The agent follows the system prompt. No CLI is started.
2. **Step 2, `gm_pull_request_create` with `planId` + one `title` + one `body`.** GrayMoon applies `PrefixWithTicket` as the UI does, and sends the same text to every repository of the plan. It refuses when the plan changed.
3. **Instructions and skill.** "Workspace PR" means these two calls in this order, with no status call, no repository list, no `git` loop and no per-repository text. Name the tools in the server instructions, because the skill may not be loaded (as here).
4. **Test.** One test proves that, for the same scope, step 1 returns the same prompt `GeneratePullRequestTextAsync` would send to the provider (same `PreparedAiPrompt`). Another proves that one create call opens every pull request of the plan with the same title and body.

The details of step 1 and step 2 (planId, excluded, unpushed, pushFirst) are already written in `docs/todo/ideas/mcp-workspace-level-tools.md`. The new part is item 1: return the **prompt**, not raw evidence.

## The 31 pull requests that are open

They were opened from the right branches against `main`, so only their text is wrong. GrayMoon has no tool to edit a pull request's title or body. Edit them on GitHub, or close them and open them again from New Pull Request once this is fixed.
