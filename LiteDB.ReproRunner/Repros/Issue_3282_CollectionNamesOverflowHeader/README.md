# Too many new collections in one transaction stop the engine at Commit

All collection names share 8,000 bytes of the header page. A new name was compared only with the committed
collections, not with the names that open transactions will add. `Commit` then wrote beyond that area, failed with an
internal error such as `IndexOutOfRangeException` and stopped the engine.
Issue [#3282](https://github.com/litedb-org/LiteDB/issues/3282).

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3282_CollectionNamesOverflowHeader
```
