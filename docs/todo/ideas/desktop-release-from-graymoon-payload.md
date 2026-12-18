# Fast Desktop releases: build the App and Worker once on GrayMoon's CI, in parallel

Status: design, nothing built. First written 2026-12-18, revised the same day after a check against the workflows, the scripts and the run logs. Times marked "estimate" are not measured yet; step 0 of the plan measures them.

## Goal

**Make a Desktop release fast.** Today a branch release takes about 18 to 20 minutes from click to finished run. The target is about 10.

Lower billing is a side effect, not the reason. GrayMoon is public, so its standard runners are free. Desktop is private, so its runners are billed.

## Where the time goes

Five successful `Release` runs from branch `mcp`, 17 and 18 December 2026, all unsigned channel builds:

| Run | Whole run | Wait for Test | Windows job | Publish bundle | App publish | Worker publish |
|---|---|---|---|---|---|---|
| [50316327195](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50316327195) | 19.6 min | 3.6 min | 15.6 min | 10.3 min | 8.7 min | 1.6 min |
| [50179199720](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50179199720) | 13.6 min | 2.6 min | 10.6 min | 6.9 min | 5.8 min | 1.1 min |
| [50169366471](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50169366471) | 18.8 min | 3.6 min | 15.0 min | 10.8 min | | |
| [50143929523](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50143929523) | 18.7 min | 3.6 min | 15.0 min | 10.0 min | | |
| [50133582537](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50133582537) | 17.8 min | 3.6 min | 13.8 min | 9.7 min | | |

Three things make it slow:

1. **Everything runs in one line.** Wait for Test, then test Desktop, then publish, then pack. Nothing in the Windows job needs the Test result before the package is made.
2. **The App publish is the largest step**, and it runs on the small private runner (2 CPU, 8 GB), beside the Desktop publish. The public runner has 4 CPU and 16 GB.
3. **The same Worker is built again.** GrayMoon's `worker-aot` job has already published and smoke-tested a Worker for that commit, and throws it away.

The rest of the Windows job (everything except "Publish bundle") takes 3.8 to 5.3 minutes.

## Design

```text
GrayMoon (public, free)                  GrayMoon.Desktop (private, billed)

test.yml, on push / tag / dispatch       release.yml
  test              (as today)             resolve   pick commit and ref, wait for Test
  libgit2-aot       (as today)             desktop   test and publish GrayMoon.Desktop.exe
  worker-aot-linux  (as today)               (both start at once)
  worker-aot        + upload the Worker
  app-desktop       new: publish the App   package   needs resolve and desktop:
                                             download, verify, assemble, sign,
                                             pack, publish
```

### GrayMoon: two outputs from `test.yml`

- **`app-desktop`** (new job, `windows-latest`) publishes `GrayMoon.App` with the flags the bundle uses today: Release, `win-x64`, self-contained, single file, ReadyToRun, `IncludeNativeLibrariesForSelfExtract=true`, `SkipWorkerBundle=true`, no debug symbols.
- **`worker-aot`** (existing job) uploads `graymoon-worker-windows.zip`, made from the exe its smoke test has just passed. The Worker that ships is then the Worker that was tested. Its publish must use the bundle's flags (no debug symbols) and the same clean-up of PDB and Development files.
- Each output is one zip with a small `payload.json` beside it: commit, ref, version, SHA-256 of the zip.
- Each output gets a build attestation (`actions/attest-build-provenance`).
- Neither output is produced for a pull request. `worker-aot` still runs its smoke test there.
- Retention is 7 days.

These are jobs of `test.yml`, not a workflow of their own, for three reasons: they run beside the tests and not after them; Desktop's existing wait for Test covers them; and a successful Test run means tested code and a complete payload.

The push filter `branches: ["*"]` does not match a branch name with a slash. Change it to `"**"`, so `feature/foo` gets its run at push time and not when a release asks for it.

### Desktop: three jobs in `release.yml`

- **`resolve`** works as today and returns the Test run it accepted, so `package` downloads from exactly that run.
- **`desktop`** starts at once. It runs the release script checks, tests Desktop and publishes `GrayMoon.Desktop.exe`.
- **`package`** needs both. It checks out GrayMoon, downloads and verifies the payload, assembles and validates the bundle, then signs (stable), packs and publishes. Only this job enters the `production` environment.

Nothing is signed or published before GrayMoon's tests and Desktop's tests have passed. That gate does not change.

`build.yml` uses the same payload when it publishes a bundle (push to `main`, manual run). A Desktop pull request publishes no bundle, so it needs no payload.

### One publish script

The App and Worker publish commands move to one script in GrayMoon, for example `dev/Publish-DesktopPayload.ps1`. `test.yml` calls it, and so does `Publish-GrayMoonBundle.ps1` for a local build. The flags then exist once and cannot drift apart.

`Publish-GrayMoonBundle.ps1` gets a `-PayloadDir` parameter. Without it, the script builds from source: the developer path, as today. Both CI workflows always pass it.

## Expected result

| | Today | After (estimate) |
|---|---|---|
| GrayMoon side | Test, 2.6 to 3.6 min wait | Test and App in parallel, about 5 to 6 min |
| Desktop tests and publish | inside the Windows job | in parallel with the wait |
| Assemble, pack, publish | end of the Windows job | about 4 min |
| **Branch release** | **13.6 to 19.6 min, usually 18 to 20** | **about 9 to 10 min** |

- The release is as fast as its slowest side plus `package`. The App publish time on the 4 CPU runner is the number that decides it, and it is not measured yet.
- When the GrayMoon commit was pushed earlier, its payload is ready. The release then takes the `desktop` job plus `package`, an estimated 7 to 8 minutes.
- A stable release gains the same time. Signing comes on top, as today.

## Rules the implementation must keep

### Match the ref, not only the commit

One commit can have several Test runs, for a branch and for a tag. GitVersion can give them different versions: the branch run of a commit finishes before the release tag exists, so its App carries a prerelease version. Today Desktop compiles after the tag exists, so this cannot happen.

Desktop must therefore take the payload from the run for the ref it resolved: the tag for stable, the branch for a branch release. For stable, the payload version must equal the GrayMoon tag. The Test gate looks up runs by commit alone today, so it changes.

### Accept only GrayMoon's own builds

A pull request from a fork also runs inside `Jandini/GrayMoon` and can upload an artifact with any name. "The run is in our repository" proves nothing.

- Accept only a run of `test.yml` with event `push` or `workflow_dispatch`, and `Jandini/GrayMoon` as head repository.
- Download by run id, never by searching for an artifact name.
- Verify the attestation before the files are used:

```text
gh attestation verify <zip> --repo Jandini/GrayMoon
  --signer-workflow Jandini/GrayMoon/.github/workflows/test.yml
  --source-digest <sha> --source-ref <ref> --deny-self-hosted-runners
```

This matters most for stable, where Desktop puts its signature on files that another job built. The `ESIGNER_*` secrets stay in Desktop.

### App and Worker have one version

The App accepts only a Worker of its own version. `app-desktop` and `worker-aot` each calculate the version, so `package` compares both `payload.json` files and stops when version, commit or ref differ.

### No source fallback in CI

When a payload is missing or expired, CI never builds the App from source without saying so. A successful run without a usable payload counts as "no run": the gate starts Test once on that branch or tag and waits. When the ref is no longer at that commit, the release fails and says so. A tag does not move, so an old stable release can always be built again this way.

### Third-party notices need a restore

`Generate-ThirdPartyNotices.ps1` runs `nuget-license` on the App and Worker projects. The tool reads the restore output (`project.assets.json`) and fails without it; this was confirmed with a sample project. Today the publish restores them as a side effect. The script also continues after an error when there was any output, so the error text would be shipped as the notices.

Two changes: `package` restores the two projects before this step (stable only), and the script fails when `nuget-license` reports an error for a project.

### GrayMoon is still checked out

`package` needs the GrayMoon source for every channel, not only for stable: the bundle script copies GrayMoon's licence files and writes its commit and `git describe` into `build-manifest.json`.

## Smaller wins in the same change

- **Diagnostic uploads.** `release-bundle-*` and `release-velopack-*` take 21 to 31 seconds and store about 1 GB for each release in the private repository (183 MB and 804 MB for 0.4.1-mcp.48). GitHub Free includes 500 MB of artifact storage. Upload them only when the job fails.
- **Docker.** `docker-build.yml` builds the Windows Worker once more. It could take the tag's Worker from the Test run. Separate follow-up.

## Plan

| Step | Where | Work | Done when |
|---|---|---|---|
| 0 | both | Measure on a test branch: App publish on the public runner, `GrayMoon.Desktop` publish alone on the private one | Both times are in this note. If the App publish takes more than 7 minutes, look at the publish itself before going on |
| 1 | GrayMoon | Shared publish script, `app-desktop`, Worker upload, attestations, push filter | A push to a branch and a tag each give a complete, verifiable payload |
| 2 | Desktop | Gate matches commit and ref, returns the run id, handles a missing payload; `-PayloadDir`; notices fix | A branch release is made from the payload, and its file list and versions match a source build |
| 3 | Desktop | Split `release.yml` into `resolve`, `desktop`, `package`; `build.yml` uses the payload; diagnostic uploads only on failure | Two branch releases in a row finish within the target |
| 4 | both | GrayMoon release, then a stable Desktop release | Signed stable release verified, updates from the previous version work |

Order matters: a tag made before step 1, such as `0.4.0`, has no payload and cannot get one. The first stable Desktop release after step 2 needs a newer GrayMoon release.

Checks and documents that change with it:

- `Test-GrayMoonTestGate.ps1`: new cases for another ref on the same commit, a pull request run, a fork run, and a successful run without a payload.
- `Test-VelopackReleaseBoundary.ps1`: it counts the publish flags in the bundle script and fixes the job and step layout of `release.yml`. New checks: the payload is verified before it is used, and nothing is published before both gates.
- `GrayMoon.Desktop/docs/architecture/03-build-bundle-updates-and-distribution.md`, sections 11 to 15, and the header comments of both Desktop workflows.

To check in step 1: whether the GitHub App needs the "Attestations: read" permission on GrayMoon.

## Cost

A Windows minute costs $0.010 and a Linux minute $0.006. Every job is rounded to whole minutes.

- The five runs above used 70 Windows minutes, 48 of them in "Publish bundle": about $0.48.
- October 2026 used about 547 Windows minutes in this repository, about $5.50. GitHub Free includes $12 of usage a month and Pro $18.
- After the change a release uses an estimated 8 to 9 Windows minutes instead of 11 to 16. The Linux wait gets a few minutes longer.
- Because `desktop` no longer waits for Test, a failed Test run costs about 4 Windows minutes ($0.04). That is the price of running in parallel.

The GitHub pages below say that standard runners are free for public repositories. They do not say it about artifact storage, so the 7 day retention also keeps that small.

Sources: [Actions billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions), [runner prices](https://docs.github.com/en/billing/reference/actions-runner-pricing), [runner sizes](https://docs.github.com/en/actions/reference/runners/github-hosted-runners).

## Considered and not chosen

- **A separate payload workflow, started by Desktop.** It needs a second gate, and it starts only when a release already waits.
- **Stable builds from source.** It avoids the ref and attestation rules, but stable stays slow and ships binaries from a different path than the branch releases that were tried before it.
- **A larger private runner.** Faster with little work, but billed at a higher rate, and it still builds one thing after the other.
- **Making GrayMoon.Desktop public.** Frees its minutes, but is a decision about the product, not the pipeline.
