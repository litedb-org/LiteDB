# FileStorage in a transaction returns new content under the old record

A transaction takes one snapshot per collection, when it first uses that collection. When another thread replaced a
file after the transaction had read its record (`_files`) and before it read the first chunk (`_chunks`), the reader
returned the new content under the old record, without an error.
Issue [#3283](https://github.com/litedb-org/LiteDB/issues/3283).

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3283_FileRecordAndContentOfTwoVersions
```
