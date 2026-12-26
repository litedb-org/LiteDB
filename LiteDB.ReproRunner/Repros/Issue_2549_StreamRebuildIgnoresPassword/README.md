# Issue 2549: Rebuild with a password on a stream database reports success and leaves the data readable

Reproduces [LiteDB issue #2549](https://github.com/litedb-org/LiteDB/issues/2549).

Since 5.0.18 `Rebuild()` does nothing for a database in a stream. #2549 reports that for a plain rebuild, after which
the copied bytes of the stream lack the documents. This repro covers what it means for a password: the call answered
success, so the caller took readable data for encrypted. The fix refuses the password. A plain `Rebuild()` still does
nothing (D-45), so #2549 itself is not fixed by it.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10`. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2549_StreamRebuildIgnoresPassword
```
