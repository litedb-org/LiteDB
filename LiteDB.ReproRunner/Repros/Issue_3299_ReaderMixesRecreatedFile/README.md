# FileStorage reader mixes a deleted file with the one stored again in the same clock tick

A reader recognizes another version of its file by the upload date. A file that was deleted and stored again within one
tick of the clock, with the same name and length, had the same date, so an open reader returned the beginning of the old
content with the rest of the new content.
Issue [#3299](https://github.com/litedb-org/LiteDB/issues/3299).

## Expected outcome

Against the known-bad LiteDB `6.0.0-prerelease.355` pinned in the `.csproj` the repro exits `0` (the bug
reproduces). Against the fixed in-repo source it exits `10` (the fixed result was verified). Any other
code proves nothing. The **Regression proof** workflow requires both; see `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3299_ReaderMixesRecreatedFile
```
