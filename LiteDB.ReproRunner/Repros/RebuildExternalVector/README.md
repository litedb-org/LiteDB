# Rebuild reads vectors stored outside the index as documents

A vector of 1,997 values or more is stored outside its index node, in the data pages of its collection.
`Rebuild()` read the first block of each such vector as a document. The repro counts the false entries that
this leaves in `_rebuild_errors`.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run RebuildExternalVector
```
