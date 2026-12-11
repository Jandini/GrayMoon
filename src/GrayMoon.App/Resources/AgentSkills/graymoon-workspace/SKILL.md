---
name: graymoon-workspace
description: Find the right GrayMoon Workspace and context, read compact repository state, and keep Git work inside GrayMoon. Use when a task touches repositories GrayMoon manages or when .graymoon/context.json exists.
metadata:
  graymoon-bundle: "1"
---
# Working in a GrayMoon Workspace

GrayMoon manages a set of Git repositories as one Workspace. The special Workspace context is the main checkouts; each Feature is a set of worktrees with its own context id.

## Find where you are

1. Read `.graymoon/context.json` in the folder you work in. It names the `workspaceId` and `contextId`. Use them in every call.
2. Without it, call `gm_workspace_list`, then `gm_feature_list` with `workspaceId`. Pick by exact name; ask the user when two match.

## Read narrowly

- `gm_workspace_status` with `workspaceId` and `contextId` gives a compact summary. Ask for one repository with `gm_repository_details` instead of listing everything.
- To find a repository, call `gm_repository_search` with a narrow `query`. Never page through every repository to find one.
- A result line says `coverage=` and `state=`. `state=no_match` with complete coverage means it does not exist; incomplete coverage means "not found yet": follow `nextAction`.
- `gm_workspace_dependencies` gives levels and the impact of a change.

## Change only through GrayMoon

- Use GrayMoon tools for sync, pull, commit, push, branches and pull requests in these repositories. Do not run `git commit`, `git push`, `git pull` or `git checkout` yourself while GrayMoon is available: GrayMoon keeps versions, dependency order and its own state consistent.
- GrayMoon's refresh (`gm_workspace_refresh`) reads the repositories again; it is not `git pull`. `gm_workspace_pull` pulls and never pushes.
- Edit source files with your normal tools. Use CodeGraph, when present, to read code; GrayMoon does not read source for you.
- Never commit or push unless the user asked for it.

## When GrayMoon is not available

If the `gm_` tools are missing or refuse with a connection reason, tell the user and ask them to use GrayMoon itself. Do not fall back to raw Git for a protected operation.

## Approvals and holds

Ordinary operations your access allows need no extra confirmation in GrayMoon. Removing a Feature, merging a pull request and integration wait for a person on GrayMoon's AI Operations page. A result with `nextAction=ask_user` means a person decides: stop and ask. A hold placed by a person is final until they resume it; never work around it with another client or with Git.
