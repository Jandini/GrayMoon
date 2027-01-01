# A parent version that GitVersion cannot calculate counts as "the Worker could not be asked"

Status: open, one decision needed. Confirmed in code and by tests 2027-01-01, not measured in a real Workspace. Written 2027-01-01. It existed before the work that found it (a failed clone stored as "error").

## What the code does now

`GetGitVersionAtBranchPoint` answers `success: false` with a payload when it has no version. The Worker then marks the whole response as failed and keeps the payload in it (`JobBackgroundService.GetCommandSuccessAndError`). `EffectiveVersionResolver.GetParentVersionAsync` tests `response.Success` first, so it never uses that payload and returns `ProbeFailed: true`, as for a lost connection.

- The stored reason is `ParentVersionProbeFailed`, with the text "the Worker could not be asked for the parent version". The Worker was asked, and it gave a reason.
- That reason is never reused, so each resolution asks again and can run GitVersion again, also when the answer cannot change for that commit.
- `ParentVersionUnavailable` is stored only when the Workspace does not use GitVersion, or for a successful answer with an empty version, and never for a failure of GitVersion itself.

The stop message of a read only snapshot is right: it carries the error text of the Worker.

## What the documents say

`docs/architecture/03-data-model-and-persistence.md` (the reasons of the effective version): `ParentVersionProbeFailed` is a Worker call that failed (no connection, a timeout, no answer) and is never reused; `ParentVersionUnavailable` is GitVersion answering without a version, and is reused for the same HEAD. `05-user-capability-reference.md` ("Read only snapshots") names `ParentVersionUnavailable` for the same case.

## Open question

May a failure be reused until HEAD or the evidence key changes?

- Yes, as document 03 says: GitVersion is not run again for nothing. But a failure that happened once (a locked file, a tool that was being installed, a git command that failed) then stays until HEAD changes, or until an operation start, which does not use the stored decision. `Fail` in `GetGitVersionAtBranchPointCommand` covers all of them: a folder that is not there, a failed `for-each-ref` or `merge-base`, a GitVersion error, a Workspace without versions, and a version of another branch.
- No, as the code does: then documents 03 and 05 are wrong, and the reason still needs a text that does not blame the connection.
- Between the two: only an answer that cannot change for the same commit (a version of another branch, a Workspace without versions) is reused. For that the Worker has to say which kind of failure it is.

## Fix

After the decision: read the payload also when the response is failed (`06-developer-extension-guide.md` has the rule), choose the reason from it, and correct the documents or the reuse rule in the same change. Until then the behavior stays as it is.

## Tests

The scripted Worker of the tests now answers in the form of the real one (`Support/WorkerAnswers.cs`). Before that, three tests passed on a form that no Worker sends. They now hold the behavior of today and name this note: `EffectiveVersionResolverTests.A_parent_version_that_cannot_be_calculated_keeps_its_own_version_and_stops_nothing`, and in `EffectiveVersionReferenceSnapshotTests` `A_consumed_snapshot_whose_source_version_cannot_be_calculated_stops_operations` and `An_unconsumed_snapshot_whose_source_version_cannot_be_calculated_stops_nothing`. Change them with the decision. Add one test that a failure that passes is asked again.
