# Issue 1958: A failed Rebuild leaves the open database unusable

Reproduces [LiteDB issue #1958](https://github.com/litedb-org/LiteDB/issues/1958).

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_1958_FailedRebuildReopen
```
