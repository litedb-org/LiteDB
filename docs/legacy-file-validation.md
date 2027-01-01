# Legacy file validation and recovery

## Released-file corpus

`scripts/test-release-compatibility.py` consumes the immutable artifacts revision
in `tools/ReleaseCompatibility/artifacts-revision.txt`. It verifies the manifest
against `artifacts-manifest.sha256` in the same directory, and the archives and
databases against the manifest, before opening disposable copies. It also checks that
`tools/ReleaseCompatibility/Corpus.cs` and the generator match the hashes recorded
in the corpus manifest, so the expected documents are the ones the writers used.
CI runs it for every PR on Linux/ICU and Windows/NLS; full runs add Windows/ICU and
macOS/ICU. The manifest must contain exactly one plain and one encrypted database
for all 22 stable v5 and six stable v4 packages.

Each database contains 1,024 documents across integer, Guid, ObjectId and string
primary-key collections. The corpus includes integer extrema, long values,
double/decimal values, booleans, nulls, UTC timestamps, Unicode, binary blobs up to
20 KB, nested and empty documents/arrays, secondary unique indexes, arrays and
computed indexes (v5). Tests compare every payload, sample primary/secondary seeks
against scans, verify sorted traversal and array membership, append a document to
each existing collection, roll back an extra insert, and reopen twice (including
read-only). V5 read-only inspection preserves bytes; v4 read-only rejection also
preserves bytes before the separate writable upgrade.
This is a clean-file corpus, not exhaustive compatibility coverage for every
historical WAL, interrupted operation or stale index layout. Those states need
their own focused migration and recovery regressions.

`tools/ReleaseCompatibility/pending-activation.json` lists fixtures whose checks
fail until a named engine fix lands, with the owner and reason for each. They stay
in the inventory and hash checks. The script still runs them and requires the
recorded diagnostic and unchanged source bytes; when one passes, the script fails
until its entry is removed. No fixture is pending.

The v5.0.0 to v5.0.5 writers stored `LIMIT_SIZE` in header bytes 92..95, which hold the
collation stamp since ordering revision 1. Later 5.x releases left the old value there.
The engine therefore reads a stamp only from a file with an ordering revision
(byte 165); `EarlyV5Files_Tests` covers real files of these versions.

Writers 5.0.0 to 5.0.3 on a newer .NET, such as .NET 8, linked index entries behind the tail
sentinel, where no scan finds them. Migration and `legacy index scan` refuse such an index with
error 999 instead of finishing with empty collections. A writable open also marks the file for
`AutoRebuild`. The read-only scan leaves the file unchanged, so the first open with
`auto-rebuild=true` after it can fail too and the second one rebuilds.

Generate a new corpus on Linux with Docker using
`python3 scripts/generate-release-corpus.py <artifacts-repo>/compatibility/released`.
The generator uses original NuGet packages in a pinned .NET Core 3.1 runtime image,
verifies scans and every payload using the writer, and records package/assembly
hashes. Early v5 writers do not produce healthy indexes on .NET 8, so the historical
writer runtime is part of the fixture provenance. The current reader uses .NET 8.
Commit the output to LiteDB-Artifacts, then pin the new revision in
`artifacts-revision.txt` and the SHA-256 of its `manifest.json` in
`artifacts-manifest.sha256`; the database files never enter this repository.

The exact generator of the pinned released corpus is preserved at
`tools/ReleaseCompatibility/provenance/generate-release-corpus.py`. The verifier
requires the manifest producer hash to match that snapshot or the current generator;
operational timeout fixes to the current tool do not rewrite historical provenance.
The producer, verifier, helper, and `Corpus.cs` are checked out with LF endings by
the repository attributes. The verifier rejects CRLF source bytes with an actionable
error instead of normalizing them, because the producer records raw source bytes in
the manifest. Before generating a corpus, confirm the checkout with
`git check-attr eol -- scripts/generate-release-corpus.py scripts/test-release-compatibility.py tools/ReleaseCompatibility/provenance/generate-release-corpus.py tools/ReleaseCompatibility/Corpus.cs`.
