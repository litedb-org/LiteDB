# Issue 2785: Opening a data file deletes the committed log of another one

Reproduces [LiteDB issue #2785](https://github.com/litedb-org/LiteDB/issues/2785).

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2785_ForeignLogDeleted
```
