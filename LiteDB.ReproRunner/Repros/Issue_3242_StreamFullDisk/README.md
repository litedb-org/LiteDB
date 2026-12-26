# PR 3242: a full disk destroys a database opened from a stream

`new LiteDatabase(stream)` without a log stream keeps its log in memory and copies every commit into the caller's
stream. When the disk filled up during that copy, some pages were already overwritten, and with the log in memory
nothing could finish or undo the copy. The refused insert had destroyed the whole database. 5.0.21 has the
defect too, but copies only when it is closed, and reports nothing; this repro does not cover that.

The repro uses a stream with room for a number of bytes, and refuses the same insert at different pages.

## Expected outcome

- Known bad, LiteDB `6.0.0-prerelease.355`: exit `0`. After at least one refused insert the database cannot be read.
- Candidate (the in-repo source): exit `1`. After every refused insert the database has all earlier documents and
  takes new ones.
- Any other outcome exits `2` and fails the proof.

The permanent guard is `StreamFullDisk_Tests`; see `.github/safety/regression-proofs.json` and
`docs/rules/safety-evidence.md#regression-proofs`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3242_StreamFullDisk
```
