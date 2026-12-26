# Issue 3191: An index on FIRST, LAST or MATCH rejects documents without a value

Reproduces [LiteDB issue #3191](https://github.com/litedb-org/LiteDB/issues/3191).

## Expected outcome

Against the known-bad LiteDB `5.0.21` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3191_FirstLastIndexEmptyList
```
