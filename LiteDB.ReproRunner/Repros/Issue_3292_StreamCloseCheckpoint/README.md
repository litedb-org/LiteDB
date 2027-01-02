# Issue 3292: A stream database with CHECKPOINT = 0 loses its commits at Dispose

Reproduces [LiteDB issue #3292](https://github.com/litedb-org/LiteDB/issues/3292).

## Expected outcome

Against the known-bad LiteDB `5.0.21` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3292_StreamCloseCheckpoint
```
