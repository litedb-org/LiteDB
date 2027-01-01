# CoordinatorSourceErrors: A client's document source stops the coordinator, or cannot use the database

Found by the reviews of PR #3235; there is no separate issue.

## Expected outcome

The repro runs several cases. Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj`
every case shows its bug (exit `0`). Against the fixed in-repo source no case does (exit `10`). A mix of
both exits `2`, which fails the **Regression proof** workflow either way; see
`docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run CoordinatorSourceErrors
```
