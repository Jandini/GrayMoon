# Test a change in dependent repositories before it is published

Status: idea, not built. Written 2026-12-20 from the review of how agents use GrayMoon.

## Problem

A change in a repository of a low dependency level can break the repositories above it. Today that is seen only after Update and Push: every level is committed, pushed, built by CI and published before the next level is built against it. A mistake costs a full cycle, leaves commits and published package versions behind, and is found by CI instead of on the computer where the change was made.

The agent transcripts from 2026-12-14 to 2026-12-20 hold about 170 commands in which an agent built packages into a local feed by hand to try a change in dependent repositories. Each time it worked out the dependency order, the versions and the feed itself. `git` cannot help there, and GrayMoon already knows the order, the package ids, and which project of which repository uses which package.

## Idea

One command, in the UI and as an MCP tool, that answers "do the repositories that depend on this change still build and pass their tests?" without a commit, a push or a published version:

1. Start from the repositories with local changes (uncommitted or not pushed), or from the named ones.
2. Take every repository that depends on them, directly or not, in dependency order (`GetDependencyGraphAsync`, the levels the push uses).
3. Pack the changed repositories into a feed folder that belongs to the context, under its `.graymoon/` folder.
4. Build, and optionally test, each dependent repository against that feed, and pack it too when others depend on it.
5. Report per repository: built, failed (with the same log excerpt as `gm_ci`, `CiLogExcerpt`), or not reached because a repository below it failed.

## Rules

- **The checkouts stay as they were.** No version file, project file or `nuget.config` of a repository is changed, so nothing has to be put back after a crash. The versions and the feed reach the build from outside.
- **A local version can never be taken for a published one.** It carries its own prerelease label, and the local packages never enter the user's global package cache: one left there would hide the published package later.
- **Per context.** Two Features test at the same time without sharing a feed, a cache or versions.
- **No fallback.** When a repository cannot be packed or redirected, it is reported as not tested. It is never built against the published package and called green.
- **The Worker runs it**, as argument lists, with a time limit and Abort that stops the whole process tree. It runs the repositories' own build code, as Restore does, so it needs the same trust and the MCP permission to change local files.
- It says what it proves: the build on this computer. CI still decides, and Update and Push is unchanged.

## To find out first

- How a build takes the local version without a changed file. Candidates are MSBuild properties on the command line, a targets file outside the repository (`CustomBeforeMicrosoftCommonTargets`, `DirectoryPackagesPropsPath`), and a throwaway worktree in which the files may be changed. Repositories set versions in `Directory.Packages.props`, in project files and in GrayMoon's version files, and one mechanism has to cover all three. The throwaway worktree covers them all but has to carry the uncommitted changes over.
- How `NUGET_PACKAGES` and an extra restore source behave with lock files and package source mapping.
- How long it takes for the largest Workspace (41 repositories), and whether a run can skip what did not change since the last one.

## Open decisions

1. Build only, or tests too, as the default.
2. All dependents, or only the next level, as the default.
3. Whether it becomes a step the UI offers before Update and Push, or stays a separate command.
4. Only the .NET Dependency profile first. Another package system would need its own seam, as CI has with `IWorkspaceCiProvider`.
