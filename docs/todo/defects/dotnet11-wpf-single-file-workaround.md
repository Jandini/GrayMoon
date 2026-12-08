# .NET 11: WPF files kept out of the single-file Desktop exe (workaround to remove later)

Status: the workaround is in `GrayMoon.Desktop` in two parts. Part 1 (pull request 300) is merged and was released as `0.4.1-main.2`, which still did not start. Part 2 was written on 2026-12-08 and is not yet committed or released. Both stay until .NET is fixed.

**Look at the upstream state from time to time** (see "How to monitor"): about once a month, when a .NET 11 servicing release comes out.

- https://github.com/dotnet/wpf/issues/11842 - the issue. Open on 2026-12-08, no milestone.
- https://github.com/dotnet/runtime/pull/138705 - the fix in the bundler ("Treat mixed-mode assemblies as native binaries in single-file bundles"). Open on 2026-12-08.
- https://github.com/dotnet/sdk/pull/57436 - the SDK part the runtime fix needs. Open on 2026-12-08.

## What happened

Since .NET 11 `DirectWriteForwarder.dll` and `System.Printing.dll` are mixed-mode (C++/CLI) assemblies that start through `ijwhost.dll`. Windows has to load a mixed-mode assembly as a file from disk, and it looks for the native libraries that file imports next to it. The runtime pack still lists both as plain managed files (`data/RuntimeList.xml` in `microsoft.windowsdesktop.app.runtime.win-x64` 11.0.0: `Type="Managed"`, no `DropFromSingleFile`), so a `PublishSingleFile` publish packs them into the exe.

Two releases failed, each at the same place (`System.Windows.Application` type initializer, no window, no tray icon, no Desktop log line; the exception is in the Application event log, source `.NET Runtime`):

| Release | Exception for `DirectWriteForwarder.dll` | Why |
|---|---|---|
| `0.4.1-main.1` | `BadImageFormatException` | The assembly was inside the exe. |
| `0.4.1-main.2` (part 1) | `FileNotFoundException` | The assembly and `ijwhost.dll` were next to the exe, but it also imports `vcruntime140_cor3.dll`. The publish set `IncludeNativeLibrariesForSelfExtract`, so that library was unpacked to `%TEMP%\.net\GrayMoon.Desktop\<id>`, where Windows does not look. |

Imports, read from the files of 11.0.0: `DirectWriteForwarder.dll` needs `ijwhost.dll` and `vcruntime140_cor3.dll`; `System.Printing.dll` needs those two and `PresentationNative_cor3.dll`.

The App and the Worker are not WPF and are not affected.

## The workaround (remove when .NET is fixed)

All in `GrayMoon.Desktop`:

| Where | What | When .NET is fixed |
|---|---|---|
| `src/GrayMoon.Desktop/GrayMoon.Desktop.csproj` | Part 1. Target `KeepMixedModeAssembliesOutOfSingleFile`: marks `DirectWriteForwarder.dll`, `System.Printing.dll` and `ijwhost.dll` as `ExcludeFromSingleFile`. | Delete the target and its comment. |
| `build/Publish-GrayMoonBundle.ps1` | Part 2. The Desktop publish no longer passes `IncludeNativeLibrariesForSelfExtract=true`, so every native library of Desktop is a file next to `GrayMoon.Desktop.exe` (`ijwhost.dll`, `vcruntime140_cor3.dll`, `PresentationNative_cor3.dll`, `wpfgfx_cor3.dll`, `PenImc_cor3.dll`, `D3DCompiler_47_cor3.dll`, `WebView2Loader.dll`). The App publish keeps the property. | Optional. Loose native libraries are fine for a Velopack install. Put the property back only if a single exe matters again, and then delete the comment above the publish call. |
| `build/Validate-Bundle.ps1` | The two assemblies, `ijwhost.dll`, `vcruntime140_cor3.dll` and `PresentationNative_cor3.dll` are in `$RequiredFiles`. | Delete the entries of files that are no longer in the bundle, with their comments. The validation fails if they stay. |
| `docs/architecture/03-build-bundle-updates-and-distribution.md` | Two lines in the bundle layout and the sentences about the target and the property in the paragraph below it. | Bring them in line with what the bundle then holds. Keep the sentence about `Test-DesktopStartup.ps1`. |

Keep for good, also after the fix:

- `build/Test-DesktopStartup.ps1` and the step `Start the published Desktop` in `.github/workflows/build.yml` and `.github/workflows/release.yml`.

## How to monitor

Look when a .NET 11 servicing release comes out (normally monthly, on the second Tuesday), and before any change of the SDK version in `GrayMoon.Desktop/global.json`.

1. Are the issue and the two pull requests closed or merged, and in which version?

   ```bash
   gh issue view 11842 -R dotnet/wpf --json state,closedAt,milestone,title
   gh pr view 138705 -R dotnet/runtime --json state,mergedAt,milestone,title
   gh pr view 57436 -R dotnet/sdk --json state,mergedAt,milestone,title
   ```

   Merged is not enough. The fix has to be in a released .NET 11 SDK (it may come only with .NET 12), and CI (`dotnet-version: "11.0.x"`) has to pick up that SDK.

2. Does the released runtime pack mark the files? Download the newest 11.0.x package from nuget.org (`microsoft.windowsdesktop.app.runtime.win-x64`), open it as a zip, and read `data/RuntimeList.xml`. Fixed looks like one of these: the two assemblies carry `DropFromSingleFile="true"`, or they are no longer mixed-mode (then `ijwhost.dll` is gone from the list again). With the bundler fix instead, the list may stay as it is and the SDK leaves the files out by itself; then only step 2 of "How to remove" tells.

3. Read the release notes of that .NET 11 version for the WPF single-file fix.

Add a row to "Checks so far" each time.

## How to remove the workaround

Do not remove it on the strength of the issue state alone. The proof is a real publish that starts.

1. In `GrayMoon.Desktop`, on a branch: delete the target from the csproj and the entries of `DirectWriteForwarder.dll` and `System.Printing.dll` from `Validate-Bundle.ps1`. Leave the publish without `IncludeNativeLibrariesForSelfExtract`, and leave `Test-DesktopStartup.ps1` and its workflow steps.
2. Publish with `build\Publish-GrayMoonBundle.ps1` and look at `artifacts\bundle`.
   - The two assemblies are still next to the exe (the SDK now leaves them out itself), or they are in the exe and Desktop starts: .NET is fixed for our publish settings. Go on.
   - Desktop fails with one of the exceptions above: not fixed in that SDK. Close the branch, note the SDK version and date here, and keep the workaround.
3. Install the package of that branch on this or a clean machine and start it. Do not rely on the CI step alone (see "Open").
4. Update the architecture document as in the table, add a README entry only if users see a difference, and delete this note.
5. `System.Printing.dll` is loaded only when printing code runs, so a start does not cover it; nothing in Desktop prints today.

## Checks so far

| Date | .NET SDK / runtime pack | Result |
|---|---|---|
| 2026-12-08 | 11.0.100 / 11.0.0 | Broken. Issue open. Part 1 released as `0.4.1-main.2`: its `Build` and `Release` runs passed `Start the published Desktop`, the installed copy failed with `FileNotFoundException`. |
| 2026-12-08 | 11.0.100 / 11.0.0 | Part 2, local publish: the native libraries are next to the exe, and `DirectWriteForwarder.dll` and `System.Printing.dll` load from the publish folder in a separate process (`LoadLibraryEx`; with the files of `0.4.1-main.2` the same call fails with error 126). The published Desktop itself was not started. dotnet/wpf#11842, dotnet/runtime#138705 and dotnet/sdk#57436 are open. |

## Open

- Part 2 is proven only when an installed copy of the next `main` release starts. Record the result in the table above.
- `Test-DesktopStartup.ps1` passed for `0.4.1-main.2` ("still running after 20 seconds") although the same bundle does not start when installed. Why it passed on the runner is not known. "The process is still there" is not proof of a start; the check should wait for something only a started Desktop produces (the first Desktop log line or the readiness pipe of the App).
- `0.4.1-main.2` is the latest release on the `main` channel and does not start. An installed copy cannot update itself; it needs the next Setup run by hand. Whether to remove the releases `0.4.1-main.1` and `0.4.1-main.2` is the owner's decision.
