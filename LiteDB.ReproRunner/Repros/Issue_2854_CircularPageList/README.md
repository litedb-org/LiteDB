# Issue 2854: Dropping a collection with a circular page list fails with a raw exception that never starts AutoRebuild

Reproduces [LiteDB issue #2854](https://github.com/litedb-org/LiteDB/issues/2854).

## Expected outcome

Against the known-bad LiteDB `5.0.21` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2854_CircularPageList
```
