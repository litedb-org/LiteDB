# A vector as _id makes the collection unreadable

The reader of index pages did not know the type number of a vector (the cause of issue #3190). With a vector as
`_id`, the index on `_id` itself could not be read any more.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run VectorDocumentId
```
