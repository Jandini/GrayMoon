# Creating a Feature index writes codegraph.json in the main Workspace checkout

Status: open, PLAUSIBLE, found 2026-12-23 while the documentation was compared with the code. Read in the code only; not confirmed as a defect.

## What the code does

`FeatureCodeGraphService.InitializeAsync` (`src/GrayMoon.App/Services/Features/FeatureCodeGraphService.cs`) calls `WriteConfigAsync` twice before it asks the Worker for the index: once for the special Workspace context (the main checkout) and once for the Feature. Each call runs `WorkspaceManifestService.WriteCodeGraphConfigAsync`, which writes `codegraph.json` into the Workspace repository of that context and does not look at any switch.

- **Create Feature**, when the dialog or `gm_feature_create` asks for an index, passes `honorDefinitionSwitch: false` (`WorkspaceFeatureOperations.InitializeCodeGraphAsync`). Both files are written even when the switch is off or absent. The index is asked for by default when the CodeGraph CLI is installed and the effective switch is not `false` (`ShouldIndexByDefaultAsync`).
- **Repair Feature** checks the effective switch (`IsCodeGraphEnabledAsync`), so a switch turned on only on this computer is enough.
- Without a Workspace repository nothing is written.

`codegraph.json` is a file for the team, so the main checkout can get an uncommitted change from creating a Feature.

## The statements that conflict

- The comment in `WorkspaceManifestService.SyncDefinitionToDiskAsync`: "codegraph.json is shared wiring: only the shared switch maintains it, never this computer's override." The comment on `FeatureCodeGraphService.HasWorkspaceConfigAsync` says the same: "only the team action writes it".
- The tests that pin the write: `CodeGraphWorkspaceTests.Feature_init_writes_both_configs_then_indexes_the_feature_root` and `Feature_init_runs_when_create_asked_even_if_the_switch_is_off`.

## Open question for the owner

Is the write into the main checkout wanted?
