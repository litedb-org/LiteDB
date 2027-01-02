# Issue 2981: A mapping error throws a second exception on top of the stack of the first

Reproduces [LiteDB issue #2981](https://github.com/litedb-org/LiteDB/issues/2981).

## Expected outcome

Against the known-bad LiteDB `0.0.0-knownbad.a4c5b66185ae` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2981_MappingErrorStack
```
