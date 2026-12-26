# Issue 2821: a saved insert is reported as failed

When the log exceeds the `CHECKPOINT` pragma, the call that committed last also copies the log into the
data file. On a full disk that copy fails. The insert then threw, although its commit was already saved
in the log: after a reopen the document is there, and a retry inserts it twice.

The repro inserts documents into a database whose data file has room for a few pages only and whose log
has room for everything, until a call throws. It then opens a copy of both files and compares.

## Expected outcome

- Known bad, LiteDB `5.0.21`: exit `0`. The insert that threw is found after the reopen.
- Candidate (the in-repo source): exit `1`. Every insert that returned is found, the one that threw is
  not, and that one reports the full disk.
- Any other outcome exits `2` and fails the proof.

The permanent guards are `Issue2821SavedCommit_Tests` and `GroupCommitFailedCheckpoint_Tests`; see
`.github/safety/regression-proofs.json` and `docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2821_FailedCheckpointAfterCommit
```
