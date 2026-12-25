# Issue 2549: Rebuild with a password on a stream database reports success and leaves the data readable

Reproduces [LiteDB issue #2549](https://github.com/litedb-org/LiteDB/issues/2549).

A database in a stream is never rebuilt: `Rebuild()` answers 0, which #2549 describes for a plain rebuild. The same
happened when the options asked for a password, so the caller took readable data for encrypted.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10`. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2549_StreamRebuildIgnoresPassword
```
