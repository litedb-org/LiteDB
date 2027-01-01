# Healthy files of LiteDB 5.0.0 to 5.0.5 cannot be opened

These releases stored `LIMIT_SIZE` in header bytes 92 to 95. Later 5.x releases moved it and left the
old value there. The engine read those bytes as its collation stamp and refused the file, also after
5.0.21 had used it for years.

The repro opens `v500.db`, `limit.db` and `continued.db` of `EarlyV5Files.zip` (LiteDB-Artifacts
`compatibility/fixtures`, pinned by `LiteDB.Tests/Resources/artifacts.json`, written by the released
packages with `tools/EarlyV5Fixture`), compares every document and index entry, and opens them again.

## Expected outcome

- Known bad, LiteDB `6.0.0-prerelease.355`: exit `0`. Every file is refused with "Database index
  ordering/collation differs".
- Candidate (the in-repo source): exit `1`. Every file opens with all documents.
- Any other outcome exits `2` and fails the proof.

The permanent guard is `EarlyV5Files_Tests`; see `.github/safety/regression-proofs/` and
`docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run EarlyV5FileRefused
```
