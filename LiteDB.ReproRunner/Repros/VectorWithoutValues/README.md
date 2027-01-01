# new BsonVector(null) fails with a NullReferenceException on insert

`new BsonValue((string)null)` and the other constructors make a BSON null. `new BsonVector(null)`, also from the
conversion of a null `float[]`, made a vector without an array.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run VectorWithoutValues
```
