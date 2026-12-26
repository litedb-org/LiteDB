# Issue 3195: Deleting later rows inside a loop stops the engine or skips rows

Reproduces [LiteDB issue #3195](https://github.com/litedb-org/LiteDB/issues/3195).

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3195_DeleteAheadInLoop
```
