# Issue 3146: Default writable Shared open refuses a 5.x database with a leftover log

Reproduces a defect found in the phase-3 stack PR [#3146](https://github.com/litedb-org/LiteDB/pull/3146) before it reached `dev`.

## Expected outcome

Against the known-bad LiteDB `0.0.0-knownbad.5a4786c65ac5` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `2` with `FIXED_VERIFIED`; `1` is a harness failure. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3146_DefaultSharedConverts5xLog
```
