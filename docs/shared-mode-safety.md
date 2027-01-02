# Shared-mode storage guarantees

Shared connections use the same durable commit, data-page checksum, WAL
verification, index ordering, compact storage and MVCC implementations as direct
connections. They add a named mutex for writer/recovery admission (on Unix
together with a flock on `<database>-lock`, see
[cross-process exclusion on Unix](#cross-process-exclusion-on-unix)) and
file-handle leases for streaming snapshots. This protocol is intended for
processes on one Windows, Linux or macOS host with working named mutexes and
file-sharing locks.

```csharp
using var db = new LiteDatabase(new ConnectionString
{
    Filename = "application.db",
    Connection = ConnectionType.Shared,
    DurableCommits = true
});
```

`DurableCommits` defaults to true. Checksums and MVCC require no separate shared
mode switch. See [checksums](page-and-wal-checksums.md),
[MVCC coordination](mvcc-checkpoint.md#shared-mode), and the
[storage acceptance map](storage-stack-safety.md).

## Connection identity and lifetime

A shared connection captures its absolute database filename at construction.
Changing the process working directory later does not redirect a reopen, its
WAL/temp files, mutex or reader registry to another database. The caller's
`EngineSettings` object is cloned and remains unchanged.

All participating processes must use the same database path, mutex naming
strategy and coordination protocol. Absolute path normalization does not resolve
symbolic links, hard links or other physical-file aliases; different aliases
must not be used to open the same database concurrently. Direct connections and
older shared implementations must not run concurrently with shared snapshots.

A pure read (no transaction, `FOR UPDATE` or `SELECT INTO`) runs on a read-only
snapshot engine opened under the mutex; it never writes, never deletes the WAL
and uses private sort space. A result of at most 100 values and 64 KiB finishes
under the mutex. A larger one registers its lease for that engine's read version
while the mutex is still held and then continues the same reader, so the query
runs once. A file that needs a writable open first (creation, upgrade, index
migration, promotion, auto-rebuild) is read through the writable engine as
before. One-file Shared rebuilds a file that is marked as damaged only while one
connection uses it. Until then it is opened as it is, and reads of the damaged
part go on reporting the damage. Leases are exclusive handles created with delete-on-close: a held lease
cannot be taken by a prober's exclusive open, and a closed one removes itself.
Registration does not scan the registry; checkpoints remove the leases of
crashed readers and fail closed on a registry they cannot read (performance
background: [shared read performance](shared-read-performance.md)). A paused
reader remains live; a terminated process loses its handles. Explicit
transactions, `FOR UPDATE` and `SELECT INTO` retain writer serialization. Rebuild
requires shared readers to close. Preserve the `-readers` directory while the
database is in use; it is part of coordination, not a disposable cache.

A connection's mutex ownership does not belong to the thread that acquired it:
a holder thread takes and releases the OS mutex, and one thread of the
connection owns it recursively. A result streamed under the mutex (no lease
could be registered) and the connection itself may be disposed on any thread,
for example after an `await`, without an `ApplicationException` or a leaked
mutex. When the owning thread exits with a result or transaction open, the
connection drops its engine without writing and releases the mutex, as the OS
abandons a mutex whose thread exits; other threads and processes neither wait
nor meet the dropped engine's file handles. An exited transaction owner is
reported to the connection's next call. Explicit transactions must still be
completed on the thread that began them. An operation's release is posted to the
holder. A connection's own checkpoint attempts wait for that release before trying
the mutex, and a `Dispose` called from outside the connection's own calls returns
only after it: a disposed connection holds no mutex, so the next connection's
final close finds it free. A `Dispose` called from inside one of the connection's
callbacks (a lazy insert input, a `ReadTransform`, a caller stream) returns at once
and the outermost call completes the close when it returns: keep caller streams
and peer opens until that call or read has returned. A second `Dispose` does not
wait in every case either; see [what `Dispose` guarantees](shared-one-file-ownership.md#what-dispose-guarantees)
for the bound, the cases and the effect of Shared linger.

User code can run while a connection holds the mutex: a lazy input sequence of a
write, a `ReadTransform`, a custom stream. On the same thread, such code may call
the same connection again (recursion) or a connection to another database. A
second connection to the same database would wait for a mutex that is released
only after the callback returns, so it refuses instead with
`InvalidOperationException`. This also covers results streamed under the mutex,
whose callbacks run after the query returned, and engine closes that write through
a custom stream outside any call: disposing such a result, a pin ending on its
holder thread, the checkpoint after the last leased reader, owner-exit cleanup and
disposing the connection. An uncaught refusal aborts the outer operation like any
exception from its callback.

Only executing work is refused. A same-thread wait on an idle reader or pin of
another connection still waits: it can end for the waiter, and a result left open
can be disposed on any thread. An open explicit transaction is different: a write
through another connection on its owning thread throws
`LiteException.SAME_THREAD_TRANSACTION` immediately. A read through another
connection on that thread works when it can use a snapshot that connection
already holds. A read that would have to acquire the database first (a cold
query, `FindById`, `Count`, a streaming result) throws `InvalidOperationException` ("Another connection ... owns the
writable transaction on this thread") instead, at once and in both Shared
protocols; this refusal is new in v6.
Complete the transaction before such reads. Waits that cross threads (a callback
waiting for another thread's call) are not detected. Legacy transactions remain
thread-bound; do not use `await` between `BeginTrans` and `Commit`/`Rollback`.

Each operation opens and closes an engine. Its close checkpoints only once the
WAL holds 50 pages (or the CHECKPOINT pragma if smaller), so between operations
committed work can remain in the WAL, which stays authoritative: a killed process
leaves a WAL that the next open recovers. Disposing the connection checkpoints the
remainder when the mutex is free; otherwise the current owner, a live connection,
checkpoints at its own close. Once every connection has closed, the data file
alone is the database again, unless a reader of another connection still pins the
WAL or CHECKPOINT is 0.

On Windows a connection keeps its data and WAL file handles open between
operations; opening them was most of an operation's fixed cost. Only the handles
are reused. Every operation still reads the header, WAL and pages afresh, because
another process may have committed, checkpointed or reused WAL slots meanwhile.
Before reuse, a handle must still name the file at its original path: a deleted
(for example the WAL after another connection's final checkpoint), replaced
(rebuild) or renamed file is closed and the path opened again. Each open stream
owns one handle, whose OS file pointer is not shared. Shared connections open the
files with read, write and delete sharing, so they coexist with each other and a
checkpoint can delete the WAL. While any shared connection is open, and not only
during an operation, direct connections and other openers that deny write sharing
(`FileShare.Read`) are refused; `File.Copy` shares write access and still works.
Other platforms open the files for every operation as before, and so do Windows
volumes that do not report POSIX delete semantics (`FILE_SUPPORTS_POSIX_UNLINK_RENAME`;
for example FAT, exFAT and many network or third-party file systems). There a
deleted WAL keeps its name pending until every handle closes, so a peer's idle
cached handle would make the next WAL creation fail with access denied.

After an abandoned explicit transaction, the connection discards that engine
without its close checkpoint: another process may have committed or checkpointed
meanwhile, so the engine's WAL index and cache can be stale. The next open
recovers the WAL as usual.

## Replacing the file of an open connection

Close every connection to a database, in every process, before you replace, move or
delete its file, and treat `<database>` and `<database>-log` as a pair. Windows
refuses most of these operations while the file is open. Linux and macOS do not:
the open connection keeps the old file, which has no name any more. 5.0.21 opened
the file for every Shared operation and so went on with the new one.

| Connection that was open | What happens |
| --- | --- |
| Shared, default (one-file) | Nothing more is written to the old file, and no write is confirmed there. The next commit, checkpoint or rebuild throws `IOException` ("The database file … was replaced, moved or deleted while a Shared connection had it open"); an open transaction is discarded. All further calls throw until every connection of the process to the file is closed. Reads can return the old data for up to the `shared linger` interval (1 second by default, 0.1 seconds without linger), and an open result can be read to its end |
| Shared with `Shared One File=false` | Goes on with the file now at the path, as 5.0.21 did, together with the other such connections of the process. While the `-log` file of the old database still holds commits, its calls are refused (see below). An open explicit transaction fails |
| Direct | Keeps the old file until it is closed, as 5.0.21 did. Only `Rebuild` throws the same `IOException`, and changes nothing |

The same process cannot open the new file while a connection still has the old one:
both would use the same `-log` file. That open throws `IOException` ("this process
still has the database open …"). A connection that is closed and only lingers is
released first, so close, replace, open works. A close after a replacement does not
touch the `-log` file at the path: it may belong to the new database.

One-file Shared does not follow the new file, because the coordination file
(`<database>-shm`) and other processes can still belong to the old one.

A `-log` file of the old database that stays behind is not applied to another v6
database. If it holds commits that the file at the path does not have, every open is refused
with `INVALID_DATABASE`, also read-only (or `NOT_ENCRYPTED` or `INVALID_PASSWORD`,
if its password differs). If it holds commits and there is no file at the path, every writable
open is refused; an empty data file can appear there. Nothing else changes
([logs of another generation](page-and-wal-checksums.md#logs-of-another-generation)). Move
the old `-log` away together with the old database, and keep it as long as you may need its
commits. The main case that is not noticed: a backup of the same database, taken since its log
was last emptied, matches the log, and the commits in the log are applied to it, or the open is
refused if a checkpoint has moved some of them out of the log. The link lists the others.

What the check does not cover: a file whose content is overwritten in place is still
the same file, a replacement in the moment between the check and the write counts as
one after the commit, and on macOS FAT and exFAT the file cannot be recognised
([storage support](storage-support.md#macos-fat-and-exfat-one-writer-per-folder)).
Mounting another volume over the directory counts as a replacement.

## Cross-process exclusion on Unix

A .NET named mutex on Unix is one object only among processes that share the
runtime's mutex backing directory. .NET 8.0.32, 9.0.21, 10.0.13 and .NET 11 make
`Mutex(bool, string)` user-scoped by default and keep it under `$TMPDIR`,
`$XDG_RUNTIME_DIR` or the user's home
([breaking change](https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/11/named-mutexes-unix-default-scope)).
Two accounts, two runtime patch levels (one before, one after that change) or two
containers with private `/tmp` therefore get different mutexes with the same name.
The `Global\` prefix only selects the session namespace. Opting out needs the
.NET 10 `NamedWaitHandleOptions` overloads or the application's
`System.Threading.Mutex.UnsafeDefaultMutexScopeGlobal` runtime option, neither of
which a `netstandard2.0`/`net8.0` library can rely on.

Shared mode therefore does not depend on the mutex scope for exclusion between
processes. On Unix every acquisition of the database mutex also takes an exclusive
`flock` on `<database>-lock` next to the database, and every release drops it
before the mutex. A flock belongs to the file's inode, so it excludes every process
that opens the same file, whatever its account, runtime version or mount
namespace. Within one mutex domain the lock is always free when the mutex is
acquired, so it adds two system calls and no waiting. Windows keeps its
machine-wide `Global\` mutex with a world-accessible ACL and creates no lock file.
The mapped one-file path takes the database mutex outside an operation for its
open-time validation (queued at the turnstile), its final close and mapped rebuild
recovery; those acquisitions
take the same lock file in the same order within their timeouts, so a
peer in another mutex domain makes them wait or time out exactly like a peer
holding the mutex.

Deployment requirements on Unix:

- **Several accounts.** Every file that LiteDB creates beside a database (`-shm`,
  `-lock`, the log, the sort file, the `-shared-*` files and `-readers` of two-file
  Shared, and on macOS the lock files in
  `.litedb-admission`) gets the read and write bits, the group and, on Linux, the
  access list of the data file, whatever the umask of the account that comes first.
  Root also hands it to the owner of the data file. So:
  - To **write**, an account needs read and write access to the data file and the
    right to create files in its directory.
  - To **read** next to a writer without waiting for it, an account needs the same:
    such a reader publishes its snapshot in `-shm`. An account that may only read the
    data file can use a connection with `readonly=true`. Each of its reads then holds
    the writer lock until the result is complete, as every Shared read did in 5.0.21:
    writers wait for it (dispose results promptly), and it waits for a transaction or a
    writer without pauses. It needs read access to the log and to `<database>-lock`.
    `-shm` is never opened to such accounts, because whoever may write it can disturb
    the writers.
  - An account cannot give a file to another owner or to a group that it is not a
    member of. On Linux the access list of the new file then names the owner and the
    group of the data file, with their rights to it, so they do not lose the database
    to the account that came first. This also holds for a rebuild, after which the
    data file belongs to the account that ran it, and for `.litedb-admission`. A later
    `chmod g-w` or `chmod 600` limits these names too, because the group bits are the
    mask of the list. A name stays when another account rebuilds the database later. So
    an account that has rebuilt it once keeps its own right to the file after it leaves
    the group, if it can still enter the directory. Look with `getfacl test.db*
    test-log.db` and take the right away with `setfacl -x u:<account>`.
  - Without access lists (macOS, some network and FAT volumes, or a directory with a
    default access list for `.litedb-admission`) nobody can be named. The new file then
    gives its group and everybody no more than the data file gives both its group and
    everybody, so the owner of the data file can lose access. Let all accounts,
    the owner included, share the group of the data file, or use a directory with the
    setgid bit, and rebuild with the account that owns the database.
  - In a **sticky** directory (mode `1777`, such as `/tmp`) an account can delete only its
    own files. One-file Shared deletes none. Two-file Shared removes what a closed or killed
    process left: `-readers` and its leases, and `-shared-state`. The files of another
    account stay, so the log is not emptied, and the default Shared mode refuses to open
    until the account that owns them, or root, has opened the database once. Do not use
    two-file Shared with several accounts there.
  - A log that is already there, for example from 5.x, only loses rights: a writable
    open, Direct or Shared, takes away what the log grants beyond the data file. If the
    log has another group than the data file, it gets the group of the data file, with
    no more than everybody could do before. Root also returns a log that everybody could
    read to the owner of the data file. Only the owner of the log or root may change its
    rights; for any other account the log stays as it is. The database still opens if
    that account may write the log. If it may not, a writable open is refused
    (`UnauthorizedAccessException`, Direct and Shared) until the owner of the log or root
    opens the database first or runs `chmod`; `readonly=true` still reads if the
    account may read the log. A
    symbolic link, or a log with a second hard link, is left alone, and so is everything
    on a read-only open.
  - No other existing file is touched, and rights are never added to one. After you
    change the rights of a data file, change those of the files beside it too, for
    example `chmod ug=rwX,o= test.db* test-log.db`, on macOS also `.litedb-admission/*`. That
    also helps with files that an earlier v6 prerelease has left behind.
  - A rebuild keeps the rights of the data file.
- The first connection creates `<database>-lock` (it is never deleted), so the
  first account to open the database needs permission to create files in its
  directory. Every participating account needs **read** access to the file; flock
  needs no write access (except on Linux NFS, where the lock is the server's: there every
  account needs write access to it too), and an existing file is opened without `O_CREAT`, so a
  `0644` file of another account is enough, including in a sticky
  world-writable directory under `fs.protected_regular` (a concurrent creator that
  wins the race is accepted the same way). If the file is missing and cannot be
  created, or cannot be opened for reading, operations refuse with an
  `IOException` naming the file; best-effort cleanup (the checkpoint on reader or
  connection disposal) skips its checkpoint instead, leaving the WAL for the next
  open. Do not delete or replace the file while any participant is alive: a new
  inode would split the participants again.
- This includes **read-only** connections (the default read-only fallback of a
  data-only copy too): a reader without the lock could read beside a writer of
  another mutex domain (native admission does not fence a legacy-family writer), so
  a read-only account that cannot create files in the directory, or any account on
  a read-only file system, is refused while `<database>-lock` is missing. The
  refusal names the file and the remedy: pre-create `<database>-lock` as an empty
  file readable by every account that shares the database (for example
  `touch test.db-lock && chmod 0444 test.db-lock`, or `0644` when a writer owns it),
  or grant create rights in the directory; on a read-only mount (`EROFS`), pre-create
  the file before mounting the file system read-only, or mount it writable. An
  existing lock file is always used and needs read access only.
- `<database>-lock` is **persistent**: Shared mode on Unix creates it as an empty
  file next to the database with the first mutex acquisition (also by an open that
  is then refused) and never deletes it, like the `-readers` directory. It holds no
  data and never needs a backup. Close every participant before you delete, move,
  rename or copy a database, and always take the log (`name-log.db`) along if there
  is one: it can hold committed data. `-lock`, `-shm` and `-readers` hold no data.
  You may move them along or leave them out; a missing one is recreated on the next
  open, and a `-shm` from another path is reset by the first process that opens the
  database. LiteDB itself has no API that
  deletes a database, so it never removes the file.
- The database directory must be on a file system that supports `flock` (local
  ext4, XFS, Btrfs, APFS and similar). A `flock` failure other than "held" refuses
  the operation instead of continuing without exclusion. If no C library with
  `flock` can be loaded, Shared mode is refused.
- Containers must share the database directory itself (a bind mount of the same
  inodes). The lock then works even with private `/tmp` or separate accounts.
- On the serviced runtimes above, a process whose UID has no user-database entry
  (`docker run -u <uid>`, Kubernetes `runAsUser`) or whose home it cannot write
  (`www-data`, a read-only root file system) cannot create named mutexes at
  all unless `XDG_RUNTIME_DIR` points to a writable directory it owns. A Shared
  open then fails with an `IOException` that says so. Direct mode needs no named
  mutex on Unix ([Direct process host](direct-process-host.md)).
- Older builds, including 5.0.21, do not take the flock. Mixed versions remain
  unsupported: they do not exclude each other.
- Process-isolated Windows containers have private object namespaces as well;
  sharing one database between them is not supported.

## Durability reporting

An ordinary commit whose device sync is explicitly unsupported follows the
stack's existing compatibility fallback to an OS-cache flush. Other sync errors
fail the commit; the outcome may be unknown and recovery must choose a complete
transaction. Protected checkpoint/header/retirement barriers always attempt a
real device sync. Only storage that answers "cannot sync" (#2242) falls back to
ordered OS-cache flushing there, which survives a process crash but not power
loss; any other sync error stops the barrier before data is overwritten. On such
storage reclaimed WAL slots are never reused. Every shared operation opens a fresh
engine, so before its first reuse of a slot found blank at open, that engine syncs
the raw log once; a "cannot sync" answer makes it append instead.

`$database.durableLogFlush` is false when the connection opts out of device sync
or has acknowledged a commit after that fallback. Shared connections retain this
diagnostic across internal engine reopenings, including diagnostic queries. A
later engine still attempts device sync; retaining the diagnostic does not disable
sync. A new independent connection starts with its own diagnostic state. The
value describes that connection, not every writer that has accessed the file.

## Safety coverage

| Invariant | Discriminating coverage |
| --- | --- |
| A relative connection stays bound to its original database and registry after a working-directory change, before or after its first operation. | [SharedSafetyProcess_Tests](../LiteDB.Tests/Internals/SharedSafetyProcess_Tests.cs): separate child process, plain/encrypted files, a retained snapshot, and an unrelated same-named database whose records must remain unchanged. |
| A result or connection disposed on another thread, or an owner thread that exits, never keeps other threads or processes waiting, and an exited transaction owner is still reported. | [SharedMutexOwnership_Tests](../LiteDB.Tests/Engine/SharedMutexOwnership_Tests.cs): unleased readers disposed on other threads and after an await, `Dispose` on another thread, exited reader and transaction owners, and a real second process that waits only while the reader is open. All six fail with the thread-affine mutex. |
| A pure read executes once on one snapshot: a result at the 100-value / 64 KiB budget completes under the mutex, one past it streams from the same snapshot under a lease registered before the mutex is released. Files that need a writable open (missing, legacy, invalid state with auto-rebuild) are still read through it. A held lease is live for other registries and a closed one leaves no file. Auto-rebuild never replaces files under a live reader. | [SharedReadPath_Tests](../LiteDB.Tests/Engine/SharedReadPath_Tests.cs) |
| An abandoned explicit transaction's engine is discarded without a checkpoint, and another connection's commits made meanwhile survive. | [Issue3005_AbandonedOrphan_Tests](../LiteDB.Tests/Issues/Issue3005_AbandonedOrphan_Tests.cs): checkpoint stages observed during the discard (none allowed), plain/encrypted, with and without a reader lease held by the other connection; the concurrent-commit variant runs on Unix hosts, where a peer can write while the orphan's handles stay open. |
| Cached handles are reused only while they name the file at their path: commits, checkpoints that delete the WAL and rebuilds by other connections or processes stay visible, no commit reaches a deleted WAL, and a killed process holding handles blocks no peer. | [SharedFileHandles_Tests](../LiteDB.Tests/Internals/SharedFileHandles_Tests.cs): cached reads compared with a fresh connection, plain and encrypted, real child processes; without the identity check four of seven fail: three lose an acknowledged commit to a deleted WAL, one reads the replaced data file. Direct mode and write-denying readers are refused while a shared connection is open; `File.Copy` works. |
| No write is confirmed to a file that is no longer at its path, no log of one database is applied to or removed from another, and one process never has two owners for one path. | [SharedReplacedFile_Tests](../LiteDB.Tests/Engine/SharedReplacedFile_Tests.cs) and [ReplacedFileOwners_Tests](../LiteDB.Tests/Engine/ReplacedFileOwners_Tests.cs): replaced, deleted and moved files with idle, writing and reading connections, transactions, linger, legacy Shared across processes and Direct. |
| Storage that cannot sync never has reclaimed WAL slots reused by later shared engines; a live reader keeps its snapshot and a crash image recovers. | [SharedUnsyncableLog_Tests](../LiteDB.Tests/Internals/SharedUnsyncableLog_Tests.cs): a leased reader across a snapshot checkpoint and later writes on fresh engines; fails with 315 overwritten slots when the reuse probe is removed. |
| An operation's close checkpoints only a WAL past its threshold; the connection's final close, and the last streamed result's disposal, checkpoint the rest; read-only connections change neither file; the WAL between operations recovers every committed operation. | [SharedLazyCheckpoint_Tests](../LiteDB.Tests/Engine/SharedLazyCheckpoint_Tests.cs): counts reclaiming checkpoints below and past the threshold, a smaller or disabled CHECKPOINT pragma, explicit checkpoint, two connections closing in either order, byte-preserving read-only access and plain/encrypted crash images. Both the old close-every-operation behavior and a missing final checkpoint fail it. |
| Confirmation respects the durability setting, and fallback cannot be hidden by the next shared operation. | [SharedDurability_Tests](../LiteDB.Tests/Internals/SharedDurability_Tests.cs): observed device syncs, automatic/explicit commits, encrypted wrappers, injected unsupported sync, retry and connection-local diagnostics. |
| A callback of an operation or streamed result that holds the mutex never waits for it through another connection to the same database; recursion, other databases, leased results and idle pins keep working. | [SharedPeerCallback_Tests](../LiteDB.Tests/Engine/SharedPeerCallback_Tests.cs) and [SharedPeerReaderCallback_Tests](../LiteDB.Tests/Engine/SharedPeerReaderCallback_Tests.cs): lazy input on the owned and pinned routes, write-query, pinned and unleased readers, and [SharedPeerCloseCallback_Tests](../LiteDB.Tests/Engine/SharedPeerCloseCallback_Tests.cs) for custom-stream writes during result disposal, pin close, last-reader and connection-dispose checkpoints; plain/encrypted, with cold state checked through the index. Every refusal case deadlocks without the check, while all controls pass. Regression proof `Issue_3071_SharedPeerCallback` against the published `6.0.0-prerelease.319`. |
| Lost/torn new writes cannot damage the previously acknowledged prefix or expose a partial transaction. | [SharedCommitFailure_Tests](../LiteDB.Tests/Internals/SharedCommitFailure_Tests.cs): durable/volatile file images, lost writes, later sectors persisting ahead of a torn frame, failure after successful sync, and a successful-sync control. Covers BSON/compact, plain/encrypted, automatic/explicit commits; repeated shared recovery checks full documents, indexes and an untouched collection. A foreign thread verifies writer-mutex release. |
| Process death preserves acknowledged transactions, discards unconfirmed safepoints and preserves another process's snapshot. | [SharedStorageProcess_Tests](../LiteDB.Tests/Internals/SharedStorageProcess_Tests.cs): actual killed writers, proven nonempty/unconfirmed WAL, full payload/index checks and checkpoint after readers drain. |
| Damaged data fails with a page diagnostic; damaged WAL follows the verified-prefix recovery policy and reports discarded bytes. | The same process suite checks repeated data-page rejection, read-only data/WAL byte preservation, repeated recovery and checkpoint/reopen across BSON/compact and plain/encrypted files. |

Run the focused suite with `TestingEnabled=true` and `tests.runsettings`:

```sh
dotnet test LiteDB.Tests -c Release -f net8.0 -p:TestingEnabled=true --settings tests.runsettings --filter 'FullyQualifiedName~SharedLazyCheckpoint|FullyQualifiedName~SharedSafetyProcess|FullyQualifiedName~SharedMutexOwnership|FullyQualifiedName~SharedPeer|FullyQualifiedName~Issue3005|FullyQualifiedName~SharedUnsyncableLog|FullyQualifiedName~SharedStorageProcess|FullyQualifiedName~SharedDurability|FullyQualifiedName~SharedCommitFailure'
```

Repeat on `net10.0`; the stream-fault and durability tests also compile/run on the
Framework targets. Process tests use the packaged .NET harness, launched by the
test host's runtime installation with an explicit runtime version; the child
checks that its actual runtime and architecture match the parent. The existing
platform CI runs them on Windows, Linux and macOS; a local Linux run does not
establish the results for the other operating systems.

The fault model assumes successful device sync persists addressed bytes and
power-safe overwrite preserves synced bytes outside the write range. Process
termination alone does not simulate loss of the OS cache. Checksums detect
accidental damage and do not reconstruct data without intact recovery evidence.
No on-disk format, upgrade, checkpoint or retirement protocol changes are needed
for these shared-connection fixes.
