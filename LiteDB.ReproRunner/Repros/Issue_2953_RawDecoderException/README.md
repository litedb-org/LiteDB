# Issue 2953: Damage in a 5.x file escapes as a raw .NET exception and never starts AutoRebuild

Reproduces [LiteDB issue #2953](https://github.com/litedb-org/LiteDB/issues/2953).

## Expected outcome

Against the known-bad LiteDB `5.0.21` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits non-zero. The **Regression proof** workflow
requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2953_RawDecoderException
```
