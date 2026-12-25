# Inserts into a vector index fail once a page is nearly full

Found and fixed with [PR #3235](https://github.com/litedb-org/LiteDB/pull/3235). A page of a vector index was listed as
free without the space for another node. From 365 dimensions on an insert could fail with error 999, which stops the engine.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run VectorIndexPageSpace
```
