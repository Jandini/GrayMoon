# Publish the GrayMoon App and Worker on public CI, and let Desktop consume that payload

Status: analysis only, written 2026-12-18 from the workflows, `Publish-GrayMoonBundle.ps1`, GitHub billing docs, and the Desktop `Release` runs of 17 and 18 December 2026. Nothing is built.

## Question

GrayMoon is a public repository. GitHub Actions on standard runners is free there, including Windows. GrayMoon.Desktop is private, so its Windows jobs are billed. Desktop currently checks out the GrayMoon commit and publishes `GrayMoon.App` and the Windows Worker itself. Can GrayMoon publish those two outputs once, and can Desktop take them during Build and Release?

## Short answer

Yes. The billed Desktop Windows job spends most of its time publishing GrayMoon.App and the Native AOT Worker. Those two publishes can run on GrayMoon's free `windows-latest` runner. Desktop would still publish `GrayMoon.Desktop.exe`, assemble the bundle, sign on a stable release, pack with Velopack and publish to GrayMoon.Release.

The saving is real on every Desktop run that publishes a bundle: each `Release` run, and each `Build` run on a push to `main` or a manual run. A Desktop pull request already skips the bundle publish, so it would gain little.

## What GitHub bills

Standard GitHub-hosted runners are the default labels, including `windows-latest`, `ubuntu-latest` and `macos-latest`. Larger runners (more cores, GPU, a named runner group) are a separate product and are billed even in a public repository.

| Repository | Visibility | `windows-latest` | Minutes |
|---|---|---|---|
| `Jandini/GrayMoon` | Public | Standard Windows runner, 4 CPU / 16 GB | Free |
| `Jandini/GrayMoon.Desktop` | Private | Standard Windows runner, 2 CPU / 8 GB | Billed. A Windows minute costs $0.010, about twice a Linux minute. |

GrayMoon already uses free Windows runners: `test.yml` jobs `libgit2-aot` and `worker-aot`, and `docker-build.yml` job `worker-windows`. Those jobs publish a Worker for their own check and throw the Desktop-shaped App away, or keep only the Docker Worker zip for one day.

Artifact storage on a public repository is also outside the paid storage allowance. Downloading an artifact still needs a token with Actions read. The GitHub App Desktop already uses can be given that on GrayMoon; it already has Actions read to look up the Test run.

Sources: [GitHub Actions billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions), [standard runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners).

## What Desktop builds today

`GrayMoon.Desktop/.github/workflows/release.yml` and `build.yml` do this:

1. A Linux job resolves the GrayMoon commit and waits for GrayMoon's `Test` workflow. That wait is billed as private Linux time, and it starts no Windows job until Test has passed.
2. A Windows job checks out Desktop and that GrayMoon commit, tests `GrayMoon.Desktop.Tests`, then runs `Publish-GrayMoonBundle.ps1`.
3. That script publishes `GrayMoon.Desktop` in the background, publishes `GrayMoon.App` as a self-contained single-file ReadyToRun `win-x64` exe, then publishes the Worker as Native AOT and zips it. Desktop's publish and the App-then-Worker publish run side by side.
4. On `Release`, the job validates the bundle, signs on channel `stable`, packs with Velopack and uploads to `Jandini/GrayMoon.Release`.

Local `Publish-GrayMoonBundle.ps1` stays the developer path. This note is about CI only.

GrayMoon's own release does not produce the Desktop payload. The GitHub release of GrayMoon has no binary assets. `docker-build.yml` publishes a framework-dependent Linux App and a Windows Worker zip for the image. That App is not the self-contained Desktop `GrayMoon.App.exe`. The Docker Worker zip is close to the bundle zip, but the workflow runs on tags and manual dispatch, not on the sibling branch commit a Desktop branch release needs.

## Measured time on the current Release

Five successful `Release` runs from branch `mcp`, 17 and 18 December 2026. All were unsigned channel builds.

| Run | Windows job | Publish bundle | App publish | Worker publish |
|---|---|---|---|---|
| [50316327195](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50316327195) | 15.6 min | 10.3 min | 8.7 min | 1.6 min |
| [50179199720](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50179199720) | 10.6 min | 6.9 min | 5.8 min | 1.1 min |
| [50169366471](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50169366471) | 15.0 min | 10.8 min | | |
| [50143929523](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50143929523) | 15.0 min | 10.0 min | | |
| [50133582537](https://github.com/Jandini/GrayMoon.Desktop/actions/runs/50133582537) | 13.8 min | 9.7 min | | |

On both runs whose logs were read, `Publish-GrayMoonBundle.ps1` printed "Waiting for the GrayMoon.Desktop publish" and the Desktop output was already complete. The publish step lasts as long as the App publish plus the Worker publish. Desktop's own publish finishes inside that window, and its log is buffered until the wait, so the exact Desktop publish length is not in the log.

The rest of the Windows job is setup, Desktop tests (about 1 to 2 minutes), validation, Velopack and upload. A stable tag adds signing and third-party notices; those stay on Desktop.

A December Desktop pull request spent 1.1 minutes on the Windows job, because `build.yml` skips "Publish bundle" for a pull request. The push to `main` after the merge publishes the bundle, and that publish is the same App and Worker work.

The five `mcp` Release runs above used about 70 billed Windows minutes in two days. Moving the App and Worker publish off those jobs would have removed most of the 7 to 11 minute publish step from each one. The remaining Windows time would be Desktop publish, tests, pack and upload.

## What can move

GrayMoon can add a Windows workflow that, for one commit:

- checks out that commit
- publishes `GrayMoon.App` with the same flags `Publish-GrayMoonBundle.ps1` uses today: Release, `win-x64`, self-contained, single file, ReadyToRun, `SkipWorkerBundle=true`
- publishes the Worker as Native AOT, strips PDB and Development files, and writes `graymoon-worker-windows.zip`
- uploads one artifact named for the commit, for example `graymoon-desktop-payload-<sha>`
- records the GrayMoon version and commit beside the files

Desktop's resolve job already waits for Test on that commit, and already starts Test when no run exists. It can do the same for this payload workflow: reuse a successful run, wait for one in progress, or start one. The Windows job then downloads the artifact, publishes Desktop, and assembles the bundle from the downloaded App folder and Worker zip.

The payload has to be built for the exact GrayMoon SHA Desktop resolved. A stable Desktop release bundles the tag of GrayMoon's latest release. A branch release requires the GrayMoon branch of the same name. The payload workflow therefore has to run for tags and for branches, including a manual start, the same way Test does.

Do not reuse the Worker exe from `worker-aot` or the zip from `docker-build.yml` as the Desktop payload without a separate check. Those publishes do not produce the self-contained App, and the Docker zip is kept for one day and only for a tag or a manual run. One payload workflow that writes both files for the SHA Desktop asked for is the smaller contract.

## What stays on Desktop

These steps need the private repository, the signing environment, or Velopack:

- publish `GrayMoon.Desktop.exe`
- Desktop tests
- assemble the bundle, write `build-manifest.json`, copy licences
- generate third-party notices (stable). That script reads the Desktop, App and Worker project files, so CI still needs the GrayMoon source checkout, or the payload must carry the notice inputs
- Authenticode signing of Desktop, App, Worker and Setup.exe
- Velopack pack and upload to GrayMoon.Release

Making GrayMoon.Desktop public would make its current Windows minutes free as well. That is a repository decision, not a pipeline change, and it is outside this note.

## Constraints

- **Same publish flags.** The App Desktop ships is a self-contained single-file ReadyToRun `win-x64` exe, with `wwwroot` beside it. A different publish is a different product. The payload workflow should call the same `dotnet publish` arguments as `Publish-GrayMoonBundle.ps1`.
- **App and Worker versions match.** The App accepts only a Worker of its own version. Both publishes must use the same GrayMoon version.
- **Pin the commit.** Desktop must download the artifact of the SHA the resolve job chose, from a workflow run in `Jandini/GrayMoon`, and refuse a payload whose recorded commit differs. A fork's pull request must not become a Desktop input.
- **Fallback.** A local bundle publish, and a CI re-run after the artifact has expired, still need the source publish. Keep `Publish-GrayMoonBundle.ps1` able to build the App and the Worker when no payload is supplied. Artifact retention on a public repository can be 1 to 90 days; a release re-run after expiry should rebuild or fail with a clear message.
- **Start only the commit Desktop needs.** Publishing the payload on every GrayMoon push is free, and it also spends the account's concurrent-job limit and fills artifact storage. Starting the payload from Desktop, the way Test is started today, builds only the commits a Desktop Build or Release actually bundles.
- **Public unsigned binaries.** The payload is the same App and Worker source that is already public. It is unsigned. Signing stays on the Desktop stable job, after download. Do not put `ESIGNER_*` secrets in GrayMoon.
- **Do not publish installers to GrayMoon.** Architecture already says the public installer lives in GrayMoon.Release. The payload is a CI input, not a GitHub release asset and not an updater feed.
- **Test gate stays.** A payload built before Test passed must not be bundled. Desktop already waits for Test before the Windows job; the download belongs after that gate.
- **Checks that read the workflow.** `Test-VelopackReleaseBoundary.ps1` and `Test-GrayMoonTestGate.ps1` encode the current release wiring. A payload download changes that wiring, so those checks change with it.

## What this does not save

- GrayMoon Test minutes. Those are already free.
- Desktop pull request minutes, which no longer publish the bundle.
- Signing, Velopack download of the previous package, and the upload to GrayMoon.Release.
- The Linux wait for Test on the private repository. That job is a few minutes and is billed at the Linux rate.

## Open decisions

1. Start the payload workflow only when Desktop asks, or also on every GrayMoon tag and branch push.
2. Keep a source-publish fallback in Desktop CI, or fail the release when the payload is missing.
3. How long to keep the artifact. One to seven days covers a release and a re-run the same week. A stable re-run months later needs either a longer retention or the source fallback.
4. Whether `build.yml` on `main` uses the same payload path as `release.yml`. The saving is the same publish step; using one path avoids two bundle layouts.
