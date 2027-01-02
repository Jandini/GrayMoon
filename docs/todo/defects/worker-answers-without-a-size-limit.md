# Answers of the Worker that can be larger than a message may be

Status: open. Read from the code on 2027-01-02, not reproduced.

The hub of the App refuses a message over 10 MiB (`MaximumReceiveMessageSize`) and closes the connection. The Worker connects again and sends the same answer again, so one large answer takes it offline several times. Comparisons of a file are checked before they are sent (`GitRevisionReader.MaxDiffJsonBytes`). These are not:

1. **`GetFileContents`, text** (`GetFileContentsCommand`): `TextFileGuard` allows 16 MiB of raw text, and as JSON a text is larger.
2. **`ReadDocumentFile`, text** (`ReadDocumentFileCommand`), for the documents page: the same guard.
3. **Lists without a limit**: the branches and tags of GetBranches, RefreshBranches, FetchCommits, SyncRepository and ReturnToDefaultBranch, and the files in conflict of a merge or a sync. They need tens of thousands of names for it.

The list of changes (15,000 paths) and a page of the documents catalog (5,000 rows) are limited by count and not by size. Files as Base64 (2 MiB) and the evidence for AI have a limit in bytes.

For 1 and 2 the same measure fits (`GitRevisionReader.JsonSizeOf`), with an answer "too large" that the page shows.
