# Issue 2823: A v4 datafile with duplicate keys cannot be upgraded

Reproduces [LiteDB issue #2823](https://github.com/litedb-org/LiteDB/issues/2823).

LiteDB v4 can store the same `_id` twice, and it keeps `azAZ09` and `azaz09` apart, which are equal in a
case-insensitive v5 file. `Upgrade=true` stopped at the first such key, so the file could not be opened at all.
The repro upgrades the file attached to #2405 and a file written by LiteDB 4.1.4 (`DuplicateKeys_4_1_4.zip`,
see `LiteDB.Tests/Resources/RegressionFixtures.md`). Fixed: one copy is kept, every other one is in `_rebuild_errors`.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2823_UpgradeDuplicateKeys
```
