# Issue 3213: Shared connection hangs for good after a transaction owner thread ended

Reproduces [LiteDB issue #3213](https://github.com/litedb-org/LiteDB/issues/3213).

A thread ends inside `BeginTrans` on a Shared connection while other threads of that connection
wait for it. A waiter that was late to clean up overwrote the release that the next owner had
posted. The native mutex then stayed held without an owner, which also blocks other processes.
If the waiter came slightly later, its own command was lost, and only that connection hangs.

The race is not forced: four independent databases repeat it for up to 120 s. How soon it shows
was measured on Linux only, so the repro runs there. The permanent guard,
`SharedMutexOwnerLostCommand_Tests`, forces both orders with hooks on every platform.

Every connection pins the lease-file Shared protocol (`shared one file=false`), because with
one-file coordination a transaction holds the mutex through a writer tenure (`SharedMutexPin`),
not through the owner that had the defect. The known-bad package has no one-file protocol and
ignores the unknown key.

## Expected outcome

- Known-bad `6.0.0-prerelease.355`: exit `0` with `PROVEN_HANG`. The owner thread ended, no waiter
  owns the connection, and none returned for 40 s, while a healthy database did the same work in
  the last 20 s. The log tells whether a second connection to the file is blocked as well.
- Fixed source: exit `2` with `FIXED_VERIFIED`. No waiter hung in 120 s, and a cold reopen finds
  exactly the committed rows.
- Anything else exits `1` and satisfies neither variant: an owner thread that does not end, a waiter
  that fails, a machine too slow to tell. Waiters that are only slow are waited for.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3213_SharedLostRelease
```
