# PR 2949: Settings applied to BsonMapper.Global after a database was opened are ignored

[PR #2949](https://github.com/litedb-org/LiteDB/pull/2949) gave every database opened without its
own mapper a copy of `BsonMapper.Global`. Settings applied to Global after the open were silently
ignored: a registered password converter did not run, so the password was stored in plain text, and
`ResolveCollectionName` was not asked. 5.0.21 used Global itself.

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2949_LateGlobalMapper
```
