# AI permissions in Settings: what each choice means, and why there are so many

Date: 2026-12-27. Status: the owner decided on the same day and the result is built in this Feature (section 7), not merged. Sections 1 to 6 describe the Settings **before** the change, read from the code at `efb93cf7`; not tried on screen. Statements about how people use the choices are judgment: no usage data was looked at.

## Summary

- Settings, AI agents has **two lists per client**: six permissions, and up to three choices for "With your approval, in one Feature at a time". Together they give **13 different settings per client**, for three clients.
- Behind them are only **five abilities**: read, change local state, commit, push, ask to merge or remove. The lists are hard to read because they mix two questions: *what* may the agent do, and *does it have to ask me first*.
- The second list was added on 2026-12-23 for a good reason (commit and push used to be all or nothing, everywhere and permanently). The third permission was added only to make the second list work with merge. Nothing was removed at that time.
- The setup decided for agent work needs **both** lists set together, and the page does not say so. It is also not the default.
- Two texts leave out something the client may do: delete remote branches (section 5).
- **Decided and built:** one list with three choices, and commits in a Feature without a question (section 7). My first proposal had four choices and left the checks as they were; it did not cover frequent unattended commits, which the owner wants.

## 1. What these permissions control

They control GrayMoon's own tools (`gm_...`) and nothing else. This is the most important thing the page does not say:

- An agent edits files, and can run `git commit` or `git push`, with its own shell. GrayMoon's permissions do not stop that. "Read only" means GrayMoon changes nothing for the agent, not that the agent cannot change anything. Stopping raw git takes the client's own deny rules and branch protection on GitHub.
- A permission belongs to a client (Claude Code, Codex, Grok Build (Cursor)) and applies in **every** Workspace that is open to agents. It is not set per Workspace.

Two switches come before the lists: **Let AI agents connect to GrayMoon** (Settings, all clients) and **Let AI agents use GrayMoon in this Workspace** (Edit Workspace). Both must be on.

### The five abilities

| Ability (name an agent sees) | What it opens | Asks a person? |
|---|---|---|
| Read (`read`) | Status, changed files, dependency levels, CI results, following operations | No |
| Local changes (`local_changes`) | Refresh, pull, create a Feature, prepare branches, return to the default branch when no commit can be lost | No |
| Commit (`commit`) | Commit changes, commit dependency updates | No |
| Push (`push`) | Push, Update and Push, open pull requests | No |
| Ask to merge or remove (`ask_to_merge_or_remove`) | Request a merge, a wrap-up, the removal of a finished Feature, or a return to default that could lose commits | **Always, every time** |

The last one is different in kind. The first four are rights to *act*. The fifth is only a right to *ask*.

## 2. First list: Permissions

It applies everywhere, all the time, with no question asked except for merge and remove.

| # | Label | Read | Local | Commit | Push | Ask to merge | Tools listed |
|---|---|---|---|---|---|---|---|
| 1 | Read only | x | | | | | 3 |
| 2 | Change local files (default) | x | x | | | | 7 |
| 3 | Change local files, and ask to merge or remove | x | x | | | x | 8 |
| 4 | Change and commit | x | x | x | | | 9 |
| 5 | Commit and push | x | x | x | x | | 10 |
| 6 | Commit, push and ask to merge | x | x | x | x | x | 11 |

Tool counts are with "Nothing more" in the second list.

### 1. Read only

- **Text on the page:** "Reads Workspaces, repositories, changes, documents and pull requests; changes nothing."
- **Means:** the agent can ask GrayMoon for state and CI results.
- **Practical use:** questions ("what changed?", "why is CI red?"), reviews, a client you do not trust yet.
- **Needed?** Yes. It is the clear lowest step.
- **Wording:** suggests the agent itself is read only. It is not (section 1).

### 2. Change local files (default)

- **Text on the page:** "Reads, and changes files on this computer: refresh, pull, Features, new branches. Never commits or pushes your changes. Creating a Feature can publish the name of its parent branch on GitHub."
- **Means:** the agent can prepare a place to work. You commit and push yourself.
- **Practical use:** the agent creates a Feature and writes code; you review it on the Changes page and commit.
- **Needed?** Yes, as "I do all commits myself".
- **Wording:** the label is misleading. The agent does not need this to change files. It really means *manage branches, Features and pulls*. The text also leaves out the remote delete (section 5).

### 3. Change local files, and ask to merge or remove

- **Text on the page:** "Reads, changes files on this computer, and asks to merge a pull request or to delete branches that may hold commits; each waits for your approval on the Agents page. Merging a whole Workspace or Feature needs commit and push too, at least with your approval."
- **Means:** number 2, plus the right to request a merge or a removal.
- **Practical use:** it is half of the setup decided for agent work on 2026-12-23. The other half is "Commit and push" in the second list.
- **On its own** ("Nothing more" in the second list) it is a partial state: the agent can request the merge of one pull request, the removal of a finished Feature and a risky return to default. The merge of a whole Workspace or Feature is refused, because that run also commits and pushes.
- **Needed?** As a right, yes. As a separate item in a list, no: it exists because of how the second list works, and only makes sense together with it.
- **Wording:** the longest label. The last sentence describes a dependency on the other list without naming it.

### 4. Change and commit

- **Text on the page:** "Reads, changes files on this computer and commits, including dependency updates. Never pushes your commits. Creating a Feature can publish the name of its parent branch on GitHub."
- **Means:** commits anywhere without asking, never pushes.
- **Practical use:** the agent saves its work in steps; you look at the commits before they leave the computer.
- **Needed?** Weak. It is a real way to work, but a commit that is not pushed can be undone, so the risk it separates is small. The second list covers "commit" too, one Feature at a time.
- **Gap:** this client cannot ask to merge. No choice combines commit without push and ask to merge.

### 5. Commit and push

- **Text on the page:** "Reads, changes files, commits, pushes, runs Update and Push and opens pull requests."
- **Means:** publishes work in every open Workspace, main checkouts included, without asking.
- **Practical use:** an agent that delivers up to the pull request, while you merge by hand.
- **Needed?** Weak next to number 6. The only difference is that this client may not *ask* to merge, and a merge never runs without your approval anyway. Leaving it out saves you a request card, not a risk.
- **Wording:** does not say "without asking you", which is the main thing to know here. See section 5 for default branches.

### 6. Commit, push and ask to merge

- **Text on the page:** "Everything above, and asks to merge pull requests or wrap up a Workspace or Feature; each waits for your approval on the Agents page."
- **Means:** the full set. Only merge and removal wait for you.
- **Practical use:** a trusted agent that takes work from start to finish.
- **Needed?** Yes. It is the clear highest step.
- **Wording:** "Everything above" depends on the order of a list that is closed when the text is read. "Each" can also be read as if pushes wait for approval. They do not.

### "Custom"

Shown only when the stored permission matches none of the six. No choice in today's Settings creates it. It is a safety net for a stored value, not something to pick.

## 3. Second list: With your approval, in one Feature at a time

It says what the client may **ask for** on top of the first list. Choosing something here allows nothing by itself:

1. The agent asks (`gm_authorization`), only in a Feature, never in the main checkouts.
2. A request appears on the Agents page. It waits 30 minutes.
3. You approve for 1 hour to 7 days (8 hours unless you or the agent chose otherwise), or deny.
4. Until it ends, the agent commits (and pushes) in that one Feature without further questions. You can revoke it.

| Choice | Means | Practical use | Needed? |
|---|---|---|---|
| Nothing more (default) | The first list is the limit | You never want such requests | Yes |
| Commit | May ask to commit in one Feature | You review commits before you push them yourself | Weak, for the same reason as number 4 |
| Commit and push | May ask to commit, push and open pull requests in one Feature | You approve once per Feature, the agent then delivers a pull request | **Yes. This is the most useful choice on the page** |

Wording problems:

- The label is not a complete sentence and has no verb. "With your approval, in one Feature at a time: Nothing more" is hard to read.
- "Nothing more" depends on the first list to mean anything.
- "Approval" means two things: this one covers a *period* of work; the approval of a merge covers *one run*. The page uses the same word for both.

## 4. How the lists combine

The second list changes with the first, and disappears for numbers 5 and 6:

| Permission | Nothing more | Commit | Commit and push |
|---|---|---|---|
| 1. Read only | Clear | Odd | Odd |
| 2. Change local files | Clear (default) | Rare | Useful, but a merge can never be requested |
| 3. ...and ask to merge or remove | Partial: no whole merge | Partial: no whole merge | **The setup decided for agent work** |
| 4. Change and commit | Rare | not offered | Rare |
| 5. Commit and push | Clear | list hidden | list hidden |
| 6. Commit, push and ask to merge | Clear | list hidden | list hidden |

That is 3 + 3 + 3 + 2 + 1 + 1 = 13 settings. In my judgment four or five of them match a way people work.

"Odd" for Read only: the client may ask to commit in a Feature, but may not create the Feature, and may not have GrayMoon stage its changes. The page offers a choice that mostly leads to refusals.

## 5. Where the text and the behavior differ

1. **A client with "Change local files" can delete branches on GitHub without asking.** `gm_return_to_default` needs only the local ability and deletes the remote branch by default, when it found no commit that could be lost. The code calls this a decision of 2026-12-17 and a test holds it (`Safe_repositories_return_without_approval_and_a_risky_one_is_left_untouched`). The behavior is deliberate; the texts of numbers 2 and 4 name the published parent branch but not this delete.
2. **Number 3 leaves out the note about the published parent branch** that numbers 2 and 4 have. It can create a Feature in the same way.
3. **The guard for default branches is a question to the agent, not a block.** Commits and dependency updates on a default branch are refused until the agent passes `allowDefaultBranch: true`, which it should do only after you agreed. GrayMoon cannot check that you did. `gm_publish` in the mode `push` does not take that argument, and I found no such check in its code: commits that are already on a default branch are pushed without the question. Found by reading only; confirm with a test before acting on it.

## 6. Why it became complex

1. **Two questions in one list.** *What* may it do, and *must it ask*. "Ask to merge" is a right to ask, placed in a list of rights to act.
2. **The list grew by addition.**
   - 2026-12-21: five permissions, each including the one before. Easy to read as a ladder.
   - 2026-12-23: approval per Feature. The design review found that a client with small permissions plus this approval would lose the right to merge. The fix was a new, sixth permission in the middle of the list (number 3), so the list is no longer a ladder: number 4 does **not** include number 3.
   - The five earlier choices were kept unchanged for compatibility. The specification required it.
3. **The page shows the internal model.** A base and a ceiling are right for the checks in the code. A person has to combine them by hand to get one intention: "work alone, but ask me before anything leaves this computer".
4. **The recommended setup is not visible.** It needs number 3 *and* "Commit and push". Neither is the default, neither is marked, and neither text says the two belong together.
5. **Every exception went into the text.** The descriptions carry notes on parent branches, risky returns and whole merges, so the choices differ in small print instead of in one clear idea.
6. **Small risks have their own steps.** Commit without push, and push without asking to merge, are separate choices although they protect little.

The number of *abilities* is not the problem. Each of the five guards a different effect and should stay.

## 7. What was decided and built

### One list, three choices

| Choice | In a Feature | In the main checkouts | Merge or risky removal |
|---|---|---|---|
| **Look only** | Reads | Reads | Never |
| **Work in Features** (recommended) | Commits by itself. Asks once per Feature before it pushes | Pulls and prepares branches. Never commits or pushes | Asks every time |
| **Work everywhere on its own** | Commits, pushes and opens pull requests by itself | The same | Asks every time |

Why the line is between commit and push: a commit in a Feature stays on this computer, on the Feature's own branch, and can be undone. A push leaves the computer.

- The second list is gone. Its useful part (ask once per Feature) belongs to **Work in Features**; the person no longer combines two lists.
- It needed one new right, `commit_in_features`: commit, but only in a Feature. The other rights and the approvals did not change. No database change was needed.
- **Existing clients got the nearest choice.** At first they kept what they had and showed "Custom"; the owner decided on the same day that nobody needs that. Only reading stays Look only, committing and pushing everywhere is Work everywhere on its own, and the rest is Work in Features (strict step 40).
- **A new client starts with Work in Features.** Before, it started with "Change local files", which is no longer a choice. This is more than before: it may commit in Features and may ask for a push and a merge.
- The page now says that the list limits GrayMoon's tools, not the agent's own terminal, and names the branch delete on GitHub from section 5.

### Commits cheap enough to make often

One call, one message, every repository with changes.

| | Before | Now |
|---|---|---|
| Answer for 1 repository | about 130 tokens | at most 30 |
| Answer for 3 repositories | about 195 tokens | at most 45 |
| The tool's own description, paid once per session | about 540 tokens | at most 420 |

Tokens are estimated as characters divided by four. "Now" is the limit a test holds (`McpUnattendedCommitTests`), so it cannot grow back unnoticed. A result that is not a complete success still gives the full receipt.

- **It reads Git in the same call.** Before, it chose the repositories from stored state, so a file written a moment ago could be missed without a word. When Git cannot be read, it says so and does not claim there is nothing to commit.
- **Repositories commit at the same time**, up to 8 by default, as on the Changes page.
- **The answer comes when the commit is finished**, and after 15 seconds at the latest. Before, the limit was 5 seconds, and a longer commit cost a second call.
- A retry with the same key gets the first result. Before, a retry without a repository list found nothing left to commit.

### Rules for agents

In a Feature an agent commits after each finished step, through GrayMoon, in one call, without asking. The rules files, GrayMoon.Skills, the engineering plugin and the text the server sends to every agent say the same. Raw `git commit` stays blocked, also in one repository.

### What is given up

| Old setting | Now |
|---|---|
| Commit anywhere, never push | Work in Features: commits only in Features |
| Commit and push, without asking to merge | Work everywhere on its own: you can get merge requests; none runs without you |
| May ask for commit only | Not needed: a commit in a Feature needs no approval |
| Prepare branches, never commit | Not offered. Look only, or Work in Features |

## 8. Open points

1. **GrayMoon.Skills** has the new text and version 0.2.0, but GrayMoon still ships 0.1.0. The owner merges and tags it, then `dev/Sync-AgentPlugin.ps1 -Ref 0.2.0` brings it into GrayMoon. Until then the shipped skill still says to commit only when asked.
2. **Default branches on push** (section 5, point 3) is still found by reading only and was not changed.
3. The choice belongs to a client and not to a Workspace, as before.

## Sources

- Choices and texts: `src/GrayMoon.App/Services/Mcp/McpCapabilities.cs`, `Components/Pages/Settings.razor`, `Components/Pages/Settings.Mcp.cs`
- Checks: `Services/Mcp/McpEffectiveAccess.cs`, `McpGrantStore.cs`, `McpTool.cs`, and the tools in `Services/Mcp/Tools/`
- Approval per Feature: `Services/Operations/WorkAuthorizationStore.cs`
- Tools per permission: `src/GrayMoon.App.Tests/Mcp/McpCatalogExperimentTests.cs`
- Current behavior: `docs/architecture/02-system-architecture.md`, `docs/architecture/05-user-capability-reference.md`
- History and decisions (Workspace repository): `docs/engineering/work-items/work-authorization/spec.md`, `docs/engineering/work-items/engineering-infrastructure/` (`design.md`, `review.md`, `decisions.md`)
