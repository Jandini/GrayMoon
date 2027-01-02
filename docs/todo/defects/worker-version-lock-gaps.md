# A Worker that is not the matching one can count as it

Status: open. Read from the code on 2027-01-02, not reproduced.

The App and the Worker are a matched pair (`docs/architecture/04-runtime-communication-and-concurrency.md`, section 18). `WorkerConnectionTracker.ComputeState` says `VersionMismatch` only when both versions are known and differ. Two cases get through:

1. **No version.** A Worker that is connected and has not sent `ReportSemVer`, or never does, counts as `Online`, and every command is sent to it.
2. **Two builds with one version number.** GitVersion counts commits, so builds of changes that are not committed, or of a checkout in another folder at the same commit, have the same number.

What it can do: a command with a field that the older Worker does not know runs without it. With `DiscardGitChanges` and `confirmedPaths` that Worker discards the whole folder or repository, also files that the person was not asked about. Released builds have one number each, so case 2 is one of development.

Until then: build the App and the Worker from the same folder.
