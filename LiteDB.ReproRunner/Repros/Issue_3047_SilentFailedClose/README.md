# Issue 3047: Dispose hides a failed close

`Dispose` copies the log into the data file. When that failed, for example on a full disk, `Dispose` returned
normally and nothing told the application: a copy of the data file alone missed the latest documents.

The repro inserts documents that stay in the log, lets the data file run out of space, disposes the database
and listens to every LiteDB event source meanwhile. It then opens the data file alone and both files together.

## Expected outcome

- Known bad, LiteDB `5.0.21`: exit `0`. The data file alone misses documents and nothing was reported.
- Candidate (the in-repo source): exit `1`. `Dispose` still does not throw, exactly one `CloseFailed` event names
  the full disk and says that the log was kept, and both files together have every document.
- Any other outcome exits `2` and fails the proof.

The permanent guard is `Issue3047FailedClose_Tests`; see `.github/safety/regression-proofs.json` and
`docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3047_SilentFailedClose
```
