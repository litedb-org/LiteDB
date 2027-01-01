# Issue 2803: a failed rollback hides why the statement failed

A statement that fails rolls its transaction back. When that rollback failed too, its error replaced the
first one, so nothing told the caller why the statement had failed.

The repro inserts a document that takes new pages, then a duplicate key, on a disk that is full by then: the
rollback cannot write the pages it gives back. It then looks at everything the insert threw, at the next
call, and at a reopened copy of both files.

## Expected outcome

- Known bad, LiteDB `5.0.21`: exit `0`. The insert throws the full disk only.
- Candidate (the in-repo source): exit `1`. The insert throws the duplicate key, which carries the error of
  the rollback in `Exception.Data`; the next call reports the full disk; only the saved document is there.
- Any other outcome exits `2` and fails the proof.

The permanent guard is `Issue2803_Tests`; see `.github/safety/regression-proofs.json` and
`docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_2803_FailedRollbackHidesError
```
