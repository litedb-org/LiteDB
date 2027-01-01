# Issue 2826: Upgrading a v3/v4 file with one broken page link fails or fills memory

Reproduces [LiteDB issue #2826](https://github.com/litedb-org/LiteDB/issues/2826).

## Expected outcome

Against the known-bad LiteDB `5.0.21` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `1`; `2` is an unexpected failure. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2826_LegacyBrokenLinks
```
