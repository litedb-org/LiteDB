# Release notes

Notes that are not in this file yet: [release-notes/](release-notes/README.md).

See the consolidated [5.x to v6 migration guide](migration-v6.md) for defaults,
offline Shared rollout, transaction handles, breaking changes and troubleshooting.

## Network and virtual storage is refused by default (v6 migration note)

**Breaking change against 5.0.21** (D-23, owner decision 2026-12-21). Native
admission, the OS lock that keeps a second writer out, now runs on every local
file system, including exFAT, FAT, ZFS and f2fs. Storage whose locks cannot keep
a second writer out is refused by default, for Direct, Shared and the
coordinated engine:

- network storage: NFS, SMB/CIFS, Windows UNC paths and mapped network drives,
  macOS network volumes (smbfs, nfs, afpfs, webdav);
- virtual storage: FUSE (sshfs, bindfs, rclone, Docker Desktop file sharing;
  `fuseblk` on a local block device, such as `ntfs-3g`, is local), 9p (WSL2
  `/mnt/c`, QEMU), virtiofs, WSL1 drvfs, VM shared folders;
- storage of unknown locality (a Linux file system that is neither a known local
  type nor backed by a local block device).

The refusal names the storage class, the file system, the reason and the
opt-in. `Admission=unsafe-shared-storage` in the connection string
(`EngineSettings.Admission = AdmissionMode.UnsafeSharedStorage`) opens such
storage as 5.0.21 did, without cross-process locking. Direct connections of one
process that use the same path still share one engine, but other processes,
hosts and VMs that open the same file are not kept out. Hosted setups this
affects (Azure App Service `/home`, AWS EFS, Azure Files and GCP Filestore
volumes, rootless Podman on `fuse-overlayfs`, WSL2 `/mnt/c`,
Docker Desktop bind mounts) are listed in the
[migration guide](migration-v6.md#network-and-virtual-storage). Under the opt-in:

- a warning is written once per process and file, with the path, the storage
  class, the file system and the reason: with `Trace.TraceWarning` (any trace
  listener; also under Native AOT) and as event 1 (`OpenedWithoutAdmission`,
  Warning) of the new `LiteDB.Admission` event source (Native AOT needs
  `<EventSourceSupport>true</EventSourceSupport>` for it);
- `$database.nativeAdmission` is `off`, and `nativeAdmissionOff` starts with
  `unsafe-shared-storage:`;
- Shared one-file and the experimental checkpoint modes 2 and 1 stay refused;
- on local storage the setting changes nothing, so facades with and without it
  share one Direct host.

The lock check at admission also got stricter: a writer now also tries a
non-blocking conflicting lock through a second file description, which must be
refused. GETLK alone was fooled by lock-forwarding FUSE mounts. 32-bit ARM Linux
(armv7, glibc 2.28 or later and musl) now gets native admission. Platforms
without native lock support (x86 Linux, FreeBSD and other Unixes, glibc before
2.28 on 32-bit ARM) are not refused; they report reason `platform` the same way. There, symlinks are
resolved before the mount table is read, network and virtual mounts found there
are refused unless opted in, and storage that cannot be classified refuses
checkpoint modes 2 and 1. On Windows a local drive letter is not enough: the
file system must be NTFS, ReFS, FAT, FAT32 or exFAT (Cluster Shared Volumes are
network storage, WinFsp FUSE drives virtual, others unknown). See
[storage support](storage-support.md). Cross-host admission for network storage
is planned in [#3186](https://github.com/litedb-org/LiteDB/issues/3186).

**macOS FAT and exFAT: one writer per folder** (D-33, owner decision 2026-12-22;
breaking against 5.0.21 for these drives). macOS does not give files on FAT and
exFAT volumes stable IDs: on macOS 15 an ID can even change while the file is
open. Admission there therefore uses one lock file per directory
(`.litedb-admission/dir.lock`). Two processes cannot both write databases in
the same folder on such a drive. Read-only Direct processes still coexist, one
process may write several databases of a folder, and a Shared database must be
the only open database of its folder. The refusal names the reason:
`Database admission refused: another process holds incompatible Direct/Shared access. macOS FAT/exFAT: one writer per folder; another process has a database in this directory open.`
Moving an open database into another directory is unsupported on these drives.
Linux and Windows FAT and exFAT keep per-file admission. See
[storage support](storage-support.md#macos-fat-and-exfat-one-writer-per-folder).

## v6 synchronous transaction handles

Use the [transaction handle migration guide](transaction-handles.md) for bound
collections, sequential thread handoff, TIMEOUT and error 141, Shared writer
reservations, disposal, and migration from BeginTrans.

## Shared calls wait at most TIMEOUT (v6 migration note)

A call on a Shared connection waits for the other connections to the file at most
`TIMEOUT` (`LiteDatabase.Timeout`, 60 seconds by default). Then it throws `LiteException`
120 (`LOCK_TIMEOUT`) and has changed nothing. 5.0.21 waited for the writer without a
limit: a write behind another connection's long transaction or import succeeded once that
ended. Code that relied on it needs a `Timeout` above its longest transaction, or has to
catch 120 and repeat the call. A call made inside a call on another database (in its input
sequence, for example) has the `TIMEOUT` of its own database.

## Same-thread transaction writes (Phase 5 migration note)

When one `LiteDatabase` has a legacy explicit transaction open, a write through
another facade for the same file on that transaction's thread now fails
immediately with `LiteException.SAME_THREAD_TRANSACTION`. Finish the transaction
on its owning thread before using the peer facade. Use the [synchronous transaction handle API](transaction-handles.md) for
coordinated cross-thread completion.
A read through the peer facade on that thread fails immediately too, with
`InvalidOperationException` ("owns the writable transaction on this thread"), in
Direct and in Shared mode. In Shared mode on .NET 8+ it still succeeds on a snapshot
the peer already holds. In the `netstandard2.0` build (.NET Framework, .NET 6 and 7)
a Shared read used to wait 60 seconds first, for a transaction that only the waiting
thread could complete. 5.0.21 let such reads and writes through. Pass the
`LiteDatabase` that began the transaction to the code that needs it.
Legacy transactions remain thread-bound across `await` continuations: `Commit()` on
another thread throws, where 5.0.21 returned `false` and had lost the work.

## Shared explicit transactions after a storage failure (v6 migration note)

An I/O failure that stops a Shared connection's engine discards the owner's
explicit transaction, also when another thread's read of the transaction's
result (or its `ReadTransform`) caused it. The owner's `Commit` then always
throws that failure, whichever thread failed and whether the result was disposed
first; it never returns false for lost writes. `Rollback` returns false instead of
throwing, as LiteDB 5.x and Direct connections do: it must not replace the error a
`catch` block is handling, and nothing is left to roll back. Writer ownership of
that transaction ends only on its owner thread (its completion, its next call,
disposal of the result on that thread, or the thread's exit); a read or result
disposal on another thread no longer ends it. See
[explicit transactions](explicit-transactions.md#a-storage-failure-that-discards-the-transaction-shared).

## Shared coordination default (v6 migration note)

In v6, physical-file Shared connections default to one-file ABI-2 coordination
on qualified .NET 8+ Linux x64/ARM64, Windows x64, and macOS ARM64/x64.
x86, .NET Framework, and other unqualified targets automatically use legacy
sidecars. Native-admitted local volumes outside the mapped allowlist (including
Linux tmpfs/overlay) also retain legacy coordination. Network and unknown volumes
remain refused by native admission. Caller streams, memory and temporary databases
retain legacy coordination.
Set `Shared One File=false` in the connection string, or
`EngineSettings.SharedOneFile = false`, to explicitly use legacy on any platform.
Explicit `true` still requires a qualified platform, mapped-qualified local volume and a physical database file.
The legacy implementation is frozen for v6 and will be removed in v7.

Stop all participants before switching protocols. Native data admission claims
separate family bytes and refuses mixed current-v6 opens in either order with
an admission error, even for idle facades. Unmodified older executables do not
implement this handshake: stop and upgrade every executable before deployment;
concurrent use with those versions is unsupported.

The first writable default open retires recognised legacy sidecars only while
offline admission and DMS prove no live participants. This does not rebuild the
database. A default read-only open with legacy remnants uses protected legacy
reads without retiring or rewriting those remnants or database/WAL bytes. Close
that facade before a writable default open can switch to ABI-2. Explicit ABI-2
read-only opens still refuse when retirement is needed. Unknown remnants refuse
retirement in place. Interrupted retirement is retryable; ephemeral
entries may reappear after power loss and are revalidated on the next open.

Facades in one process using ABI-2 must match Password, DurableCommits,
CompactStorage, effective CacheSize, TransactionPageLimit,
InitialSize, IndexMigrationLimitSize, Upgrade, AutoRebuild, RejectInvalidLocalTime,
LocalTimeZone, ReadTransform delegate identity, SharedMutexNameStrategy and the
internal SharedReaderFiles delegate identity. An explicit Collation must match the
live database collation. For automatic default selection, ReadOnly may differ:
read-only and writable facades coexist in either opening order, and read-only
writes remain forbidden. Explicit ABI-2 opt-in retains its strict ReadOnly match.
Mapped
capacity/size requests use the live header declarations. All processes must use
the same coordination family and database identity; platform/runtime differences
can select different families and will be refused safely.

Rebuild and mapped maintenance require the only participant. Close other idle
facades, other processes and outstanding query results/readers before maintenance;
an idle facade still counts as a participant.

### The WAL while several processes have the database open

With one-file coordination a checkpoint empties the WAL although other processes
have the database open. Only a read that is still open (a cursor, a streaming
result) keeps it, for as long as that read lasts; open connections that are idle
do not. The `-log` file can stay on disk, empty, while more than one process is
attached; the last process to close removes it.

A reader that never releases its snapshot lets the WAL grow at the write rate:
writers are not stopped, and the WAL is emptied by the first checkpoint after
that reader ends. The application can observe it through the `LiteDB.Shared`
event source, event 4 `WalHeldByReader` (level Warning; `fileName`, `walBytes`,
`checkpointBytes`, `heldMilliseconds`, `processId`). In 5.x the reader blocked
the writer instead. See
[WAL truncation next to attached processes](shared-one-file-ownership.md#wal-truncation-next-to-attached-processes).

## Shared `Dispose` waits for the final close (v6 migration note)

In one-file Shared mode with `shared linger=0`, the last connection's `Dispose` of
a process now returns only after the participant's final close has finished
(with linger on, the default, the same final close runs when the lingering
participant is released; see **Linger** below): checkpoint, then the slot,
mapping, native admission and every file handle released. It waits for the
connection's own work on other threads (a writer tenure still releasing, calls
admitted before `Dispose`), bounded by 10 s. Past the bound it returns without an
error and raises the `LiteDB.Shared` warning event 3 `DisposeCloseOverdue`
(file name, milliseconds waited); the close then finishes on the thread that held
the work, and until it does an in-process Direct open is refused with a message
that names this process.

**Linger.** With Shared linger on (the default) the last `Dispose` parks the
participant instead, as described in the next section; the final close, and the
guarantee above, apply when it is released. Call `LiteDatabase.ReleaseIdle(filename)`
(it returns after the files are closed) or set `shared linger=0` where the
application needs the files closed when `Dispose` returns. `ReleaseIdle` closes
only an idle participant: while a connection or result to the file is still open
in the process, or while an overdue close (event 3) is still running on its
holder thread, it returns at once and the files stay open.

- A call blocked waiting for the writer on another thread when its connection is
  disposed now fails within about 20 ms with `ObjectDisposedException`, like any
  call after `Dispose`. 5.0.21 let it run on the disposed connection once the
  writer was free.
- A `Dispose` made inside one of the connection's own calls or callbacks returns at
  once; the outermost call completes the close before it returns.
- Processes running different v6 pre-release builds of the one-file protocol
  refuse to share a database; the message names the older or newer build. A map
  left by another build is reset by its first opener when no process uses it.
- On Windows a killed process's file locks are released by the OS after its exit,
  asynchronously: a Direct open right after killing a process can still be refused
  for a few milliseconds. Shared opens wait it out.

See [what `Dispose` guarantees](shared-one-file-ownership.md#what-dispose-guarantees).

## `LiteDB.Shared` diagnostic events

Shared mode reports conditions that do not fail a call on the `EventSource` named
`LiteDB.Shared`. Listen with an `EventListener` or `dotnet-trace`. Event ids are
stable. Events 5 to 7 are raised for every connection type, Direct included.

| Id | Name | Level | Payload | Raised when | Builds |
| --- | --- | --- | --- | --- | --- |
| 1 | `IdleCheckpointFailed` | Warning | file name, exception type, message | an exception ended a lingering participant's idle checkpoint, its final close or the sweep | .NET 8+, `SharedLinger > 0` |
| 2 | `IdleCheckpointSkipped` | Informational | file name, reason | a close ended with `-log` still holding content this participant had to finish (for example another writable process attached, a read-only last leaver, `CHECKPOINT = 0`) | .NET 8+, `SharedLinger > 0` |
| 3 | `DisposeCloseOverdue` | Warning | file name, milliseconds waited | the last `Dispose` returned at its 10 s bound before the final close | all |
| 4 | `WalHeldByReader` | Warning | file name, WAL bytes, checkpoint bytes, milliseconds held, process id | a reader that stays open keeps a one-file WAL from being emptied | .NET 8+ |
| 5 | `DisposeHandleCallOverdue` | Warning | file name, milliseconds waited | `LiteDatabase.Dispose` returned at its 10 s bound while a transaction handle call was still executing on another thread; the handle's rollback and the engine release finish in the background when the call returns ([handle lifetime](transaction-handles/lifetime.md)) | all |
| 6 | `AutomaticCheckpointFailed` | Warning | file name, exception type, message | the automatic checkpoint at the end of a call failed although the call succeeded; the log file stays until a checkpoint succeeds ([details](#a-failed-automatic-checkpoint-2821)) | all |
| 7 | `CloseFailed` | Warning | file name, exception type, message, log (`kept`, `empty`, `lost` or `unknown`) | closing the database files failed, for example the final checkpoint; `Dispose` still returned ([details](#a-failed-close-3047)). With linger on, a failed or skipped final checkpoint is event 1 or 2 instead | all |

Events are raised inside the call or close they tell about. That call can still hold the database for writing (event 6
does in Shared mode), so a listener must return soon, and must neither use the database nor wait for another thread or
process that does.

The reasons of event 2 are listed in [Shared linger](shared-one-file-linger.md).

## Shared linger on by default (v6 migration note)

One-file Shared connections now **linger**: when the last `LiteDatabase` of a
process for a database is disposed, the process keeps its participant (the
`-shm` mapping, native admission and, on Windows, its open file handles) and one
parked connection for `shared linger` milliseconds, **1000 ms by default**. A new
`LiteDatabase` with the same connection settings in that interval adopts the
parked connection instead of attaching from scratch. Applications that open,
work and dispose per request stop paying the attach on every request: on hosted
runners a per-request point read now costs 0.71x (Linux), 0.80x (Windows) and 0.92x
(macOS) of 5.0.21's, where linger off costs 9.4-25x ([measurement](shared-one-file-linger.md#choosing-the-default-interval)).
Per-request writes are reported, not gated: an insert costs 2.9-4.9x of 5.0.21 with
linger, against 3.8-7.1x without, because each write request still pays its
checkpoint and writer tenure at `Dispose`.

Set `shared linger=0` in the connection string, or `SharedLinger = 0` on
`ConnectionString` or `EngineSettings`, to close synchronously at `Dispose` as
before. Legacy Shared coordination, caller streams, memory and temporary
databases, and .NET Framework and netstandard2.0 builds never linger.

**What lingers.** Only a clean database: `Dispose` of the last writable
connection first runs one checkpoint (as 5.0.21 did on every close) and empties
`-log`; a participant whose WAL still has content after that closes at once.
No writer tenure, main mutex or WRITE lock survives `Dispose`, and a commit by
another process ends the idle state at the next 20 ms tick.

**Non-durable connections (owner decision 2026-12-17).** With `DurableCommits=false`, the last writer's changes reach the `.db` file when the lingering participant is released (interval, process exit, another process's commit or exclusive need, or `LiteDatabase.ReleaseIdle`). Call `ReleaseIdle(file)` before copying, moving or deleting the `.db` file, also when `.db` and `-log` are copied together: a release between the two copies moves the commits from `-log` into `.db`, and the pair then misses them. Before restoring or overwriting the `.db` file in place, call `ReleaseIdle(file)` too: the `-log` of a lingering non-durable writer holds commits that are not in `.db` yet, and the next open would replay them over a restore of the same WAL generation. After a killed holder `ReleaseIdle` cannot help: open the database once and call `Checkpoint()` before restoring. The release completes `.db` when this process is then the last one attached and `CHECKPOINT` is above 0. Otherwise the WAL stays, synced, for whoever completes it next: another process still attached (a writable one completes the file when it leaves; after a read-only one the next opener replays the WAL), files that no longer match the stamp (foreign: storage is not touched), the main mutex not available within 2 s, an exclusive requester elsewhere (it opens the files itself and replays the WAL), or a killed holder (the next opener replays the WAL). A writer with
`DurableCommits=false` syncs and publishes its own commits when its tenure ends,
then lingers next to that WAL while it is below 50 pages instead of running the
idle checkpoint; the release completes the `.db` file. A killed process loses
nothing: the next opener replays the synced WAL. Durable connections are
unchanged: their `.db` file is complete when `Dispose` returns.

**How a lingering participant is released.**

- at the end of its interval;
- at process exit (`ProcessExit`, and `AssemblyLoadContext` unloading);
- by `LiteDatabase.ReleaseIdle(filename)` (one database) or
  `LiteDatabase.ReleaseAllIdle()` (every idle participant of the process); both
  return after the files are closed, but leave a participant that is not idle
  (a connection or result still open, or an overdue close still running) open;
- when another process commits to the database (at the next tick);
- when another .NET 8+ process needs the database alone: a Direct open, a
  legacy-family Shared open, `Rebuild` or upgrade maintenance, or the offline
  upgrade of legacy coordination files asks the lingering processes to leave
  and waits for them up to 5 s; a process that is in use is never asked;
- by a Direct or legacy-family open of the same file in the same process, which
  releases this process's idle participant first.

A default read-only open that cannot create or open the one-file coordination
files (no permission, or a read-only file system) need not ask: it reads under the
database mutex, as 5.0.21 did, next to a lingering or active participant of another
process.

**Windows: `File.Delete` and other exclusive file operations.** A lingering
process keeps the database files open. On Windows, `File.Delete`, `File.Move`,
`File.Replace`, `Directory.Delete` of the folder, and an exclusive open by
another tool are refused (sharing violation) for up to the interval after the
last `Dispose`, for at most 8 databases per process. Call
`LiteDatabase.ReleaseIdle(filename)` (or `ReleaseAllIdle()`) after disposing
every owner and before such an operation, or set `shared linger=0`. On Linux and
macOS the operations succeed, also `File.Copy` over the database and
`File.Create`; the next open sees the new file.

**A file moved while another process lingers (every platform).** A process that
moves or renames a database after its own last `Dispose` opens it under the new
name at once. When *another* process lingers on it, the new name does not lead to
that process: the open is refused with an `IOException` until that process's
interval ends. Call `LiteDatabase.ReleaseIdle` with the previous name, or
`ReleaseAllIdle()`, in that process before the move, or set `shared linger=0`
there. The message names this. On macOS FAT and exFAT volumes this applies to the
same process as well.

**Checking that `.db` alone is complete.** The contract belongs to the last
writable connection to leave: when it was writable and no other process has the
database open, every acknowledged commit is in `.db` and `-log` is empty or
absent when its `Dispose` returns. `Dispose` never throws because of this. Check
it before copying `.db` alone: `-log` absent or empty means `.db` alone is
complete; a non-empty `-log` means a checkpoint failed or did not run (for
example a read-only process left last, another writable process was attached, or
`CHECKPOINT = 0`). The cause is reported on the `LiteDB.Shared` event source:
event 1 `IdleCheckpointFailed` (Warning) and event 2 `IdleCheckpointSkipped`
(Informational, with a reason). With linger off a failed close is event 7
`CloseFailed` instead. To be certain, call `Checkpoint()` before `Dispose`, which
throws when it fails, and still check `-log` afterwards: beside an open reader or
another writer the log can keep content without a failure. Copying `.db` and `-log`
together needs no check with durable commits (the default). With
`durable commits=false` call `ReleaseIdle(file)` first, also for that copy: the
release at the end of the interval can fall between the two copies.

**Mixed runtimes.** The coordination that lets a process ask a lingering one to
leave exists only in .NET 8 and later builds. A .NET Framework or netstandard2.0
process that opens the file exclusively (Direct mode) next to a lingering .NET 8+
process is refused until the interval ends, in every release. In mixed-runtime
deployments of that kind set `shared linger=0` on the .NET 8+ side, or call `ReleaseIdle`
there before the other process opens the file. When both kinds of process open the file
with `connection=shared`, set `Shared One File=false` in the .NET 8+ processes instead:
.NET Framework, netstandard2.0 and 32-bit processes use the older coordination files, the
two families refuse each other ("Incompatible Shared coordination ABI family"), and
`shared linger=0` does not change that.

**Reserved key.** The connection-string key `shared linger checkpoint` is
reserved for a possible later opt-out from the idle checkpoint (lingering with
WAL content). No build reads it: today it is an unknown key with no effect, and
it must not be used as a custom option. Applications that need write speed keep
one `LiteDatabase` open instead of opening one per request.

See [Shared one-file linger](shared-one-file-linger.md) for the full behaviour.

## Direct process host: admission and index-ensure changes

- **A unique `EnsureIndex` on an existing non-unique index throws.** The named
  overloads (`EnsureIndex(name, expression, unique: true)`, the LINQ form with a
  name) and SQL `CREATE UNIQUE INDEX` now throw `LiteException` code 135
  (`INDEX_ALREADY_EXIST`, "already exist and is not unique") when an index of that
  name and expression exists but is not unique; they used to return `false` and
  leave the weaker index in place. This includes the auto-named overloads (`EnsureIndex(x => x.Name, unique: true)`). The check
  runs on the writer's view, so a pending or newer non-unique index is also refused.
  A unique index still satisfies a non-unique request, and a scalar ensure on a
  vector index of the same name throws code 135 too. Drop the index first to
  change it.
- **A filename with a custom `TempStream` or `LogStream` goes through Direct host
  admission.** Such an engine still uses the physical data file. It now shares the
  process host with other openers of that file and must present the same stream
  instances (otherwise "Incompatible Direct engine settings"). Before, it opened a
  second, unsynchronized engine on the same file, whose rebuild or checkpoint could
  replace or overwrite data acknowledged by the other. Only a custom `DataStream`
  keeps the independent engine.
- **Shared mode with a filename and a custom `TempStream` or `LogStream` takes shared
  native admission**, like a plain Shared file connection. It is refused next to a
  live Direct connection instead of writing beside it.

## Dates keep their value in upgrades and rebuilds

Most time zones repeat a local hour, usually at the end of summer time. The v4 upgrade,
`Rebuild()` and `AutoRebuild` could store a date of that hour one hour off, without an error.
Dates closer to either end of the date range than the UTC offset of the zone changed too. All
of them now keep their exact value. Dates that an earlier upgrade or rebuild already moved
cannot be recognized or restored; compare with the `-backup` file if they matter.

`EnsureIndex` and the automatic index migration of 5.x files had the same fault. They could
write index keys that did not match the documents, or refuse a unique index with a false
duplicate. Migration now also repairs such keys that 5.0.21 left in a 5.x file. If an array index
such as `$.items[*]` lacks keys because of this, a file close to its `LIMIT_SIZE` can be refused. It
stays unchanged, and the message names the `index migration limit size` that lets it open.

Files of 6.0 prereleases, which had these faults too, get their date keys corrected in the same way at their
first writable open. Older prereleases cannot open the file afterwards. For a database opened from a stream, see
[when the correction is postponed](collation-runtime-compatibility.md#files-of-revision-1-and-2-60-prereleases).

Without `UtcDate`, documents are read with local dates, and local time cannot name every instant. So
`DeleteMany` could delete, and `Update` could overwrite, the document of the other pass if the `_id` was
such a date. `UpdateMany`, SQL `UPDATE` and `SELECT ... INTO` could move dates that they should only copy,
and filters, `ORDER BY` and `GROUP BY` without an index could mix two instants up. A `BsonValue` that was
read from a database now keeps its exact instant beside the local `DateTime`, and is compared, indexed and
written by it. This also works for a `BsonDocument` that you read, change and write back, for `DateTimeOffset`
members of mapped classes, and for a date in a query text that names its instant, as `Query.EQ` writes it.
Text with `Z` or an offset close to the ends of the range, such as `DateTime.MaxValue` or `default(DateTimeOffset)`
in JSON, could be refused or read a day late, and is now read exactly if the instant exists. `$date` with
`9999-12-31T23:59:59`, without fractions, is now stored as that second and not as `DateTime.MaxValue`.

**Use `UtcDate = true` if you map documents to classes and need every instant exactly.** A `DateTime`
property, or a date in an `object` property, holds only the local time. Writing it back keeps the repeated hour in most zones, such as Vienna,
London, New York and Sydney. It still loses

- the repeated hour in zones where .NET cannot tell its two passes apart. Which ones depends on the
  time zone data of the machine: with the data of 2026, Vancouver, Edmonton and Winnipeg up to 2025;
- the hour that repeats because a zone changed its UTC offset (Moscow, 2014-10-26);
- dates close to the ends of the range.

If the `_id` is such a date, `Update(entity)` can then still change the document of the other pass. Dates that
an expression computes, such as `$.t + 1` or `DATEADD(...)`, also hold only the local time, and so does the
upload date of a file in `FileStorage`, which `SetMetadata` writes back.

## Shared mode excludes processes with different named mutexes on Unix

.NET 8.0.32, 9.0.21, 10.0.13 and 11 scope named mutexes per user on Unix, and
containers with a private `/tmp` never shared them, so two Shared processes could
hold "the" database mutex at once. Shared connections on Unix now also take an
exclusive flock on a new `<database>-lock` file with every mutex acquisition.
The empty file is persistent (LiteDB never deletes it, like `-readers`); give every
participating account read access to it, and delete it together with the database
only after every participant has closed. A read-only account in a directory it
cannot write needs the file to exist already: pre-create it (empty, readable by every
participating account) or grant create rights; the refusal says so. See [cross-process exclusion on Unix](shared-mode-safety.md#cross-process-exclusion-on-unix).

In v6 this also applies to a default read-only Shared open of a database in a
directory the account cannot write, or on a read-only file system: it is refused
unless `<database>-lock` already exists (before, it read through the legacy read-only
fallback without creating a file). The remedy above applies; on a read-only mount,
pre-create the file before mounting the file system read-only, or mount it writable.
Windows is unchanged.
## Unix: the log has the rights of the data file

The log, the sort file and the replacement that a rebuild writes were created with
what the umask leaves, usually `0644`. Beside a data file of mode `0600` every
account that may enter the directory could read the documents in them, and a rebuild
made the data file itself `0644`. On Linux (x64, arm64, arm) and macOS new files now
get the read and write bits, the group and, on Linux, the access list of the data
file; root also hands them to the owner of the data file. 5.0.21 has the same
defect. File formats are unchanged.

A log that 5.x left behind loses what it grants beyond the data file when v6 first opens
the database for writing ([several accounts](shared-mode-safety.md#cross-process-exclusion-on-unix)).
Correct backups of earlier rebuilds once: `chmod 600 test-backup*.db`. After you change the
rights of a data file, change those of its log too.

## Damaged 5.x files start AutoRebuild

Damage in a 5.x data file often surfaced as an `IndexOutOfRangeException`, an
`ArgumentException` or an endless loop, so `AutoRebuild=true` never started. Reading
damaged bytes now always fails with error 999, and the next writable open with
AutoRebuild rebuilds the file from every document that can still be read. What it could not
keep is listed in the collection `_rebuild_errors`. An I/O error or a wrong argument
does not mark the file. See
[what starts automatic rebuild](rebuild-recovery.md#what-starts-automatic-rebuild).

## Shared mapped reads

Repeated Shared queries on qualified .NET 8+ local filesystems can retain a read-only
snapshot and use mapped status to avoid reopening under the database mutex. Writers
publish version/storage changes and cached readers yield briefly under writer pressure.
Database/WAL formats and commit durability are unchanged by this optimization.

Set `AppContext.SetSwitch("LiteDB.DisableSharedMappedReads", true)` before creating
connections, or `LITEDB_DISABLE_SHARED_MAPPED_READS=1` before startup, to opt out.
`SharedEngine.CoordinationFallbackReason` explains local attachment fallback in
production. The new `-shared-live`, `-shared-state` and `-shared-disabled` files are
ephemeral; do not remove or synchronize them while any participant is alive.
Unix processes with disabled .NET file-sharing locks now reject Shared/Coordinated
participation because both mapped admission and existing leases require those locks.
See [operation, backup, platform and scheduling details](shared-mapped-operations.md).

## Snapshot-aware checkpoints (format v13)

Checkpoint no longer waits for readers. It copies pages no live snapshot still
needs and reuses WAL payload slots that no local or shared-mode reader can reach.
New files keep the v11/v12 creation policy. Existing v11/v12 files promote to v13
at the first checkpoint that retires WAL frames, publishing one header through the
existing WAL-bound header journal; documents are not rewritten. Earlier formats first perform
the migrations below. Released engines and the v12 engine reject v13.

**`Checkpoint()` may leave a nonempty WAL** while readers are open. The data file
alone is a complete backup only when the WAL is empty afterwards. Exclude writers
and checkpoints throughout backup preparation and capture; then either close
readers, checkpoint and verify an empty WAL before copying the data file, or
capture data and WAL together as one filesystem snapshot. Never copy the two live
files independently, and keep a data/WAL pair together.

Retired frames keep durable witnesses (56 bytes each, up to 145 per WAL frame) so
recovery and rebuild still verify complete transactions after slot reuse.
Reclamation reuses WAL capacity but does not shrink the file; long-lived readers
can grow witness metadata and recovery work until a full checkpoint. On log
storage that rejects device sync (#2242), snapshot checkpoints and retirement
still run, but reclaimed slots are never reused: the WAL appends as before v13
until a full checkpoint truncates it. Larger
shared-mode query results stream from a private snapshot protected by a lease
file in `<database filename>-readers/`. All shared participants must run on one
host with working file-sharing locks, use the same mutex naming strategy and this
coordination protocol. Where lease files cannot be created (for example, a
read-only directory), large results stream under the database mutex as before.
Do not mix concurrent direct connections or older shared-mode engines with these
readers. Writes from the thread iterating a streamed result of the same connection
keep one engine open while that thread keeps writing, blocking other writers
meanwhile, as before v13. Unlike before, an idle iteration, a result disposed on
another thread (for example after an `await`), or an exited thread no longer
keeps other threads and processes waiting. This also holds for results that
stream under the mutex because no lease could be registered, and for disposing
the connection on another thread; before, both threw `ApplicationException` and
kept the mutex until the acquiring thread exited. When the last streamed result closes,
the connection checkpoints away the remaining WAL. A shared operation's engine
checkpoints on close only once the WAL holds 50 pages (or CHECKPOINT, if smaller);
disposing the connection checkpoints the rest. This roughly halves the cost of a
small shared write (about 9 ms to 4 ms per update on a local NVMe drive); the WAL
file therefore usually exists while shared connections are open.
On Windows a shared connection also keeps its data and WAL file handles open
between operations (each operation still reads the files afresh), which roughly
halves the cost again: about 4.8 to 3.3 ms per small update and 1.5 to 0.8 ms per
`FindById`. **Behavior change:** while a shared connection is open, and no longer
only during one of its operations, a direct connection or any other opener that
denies write sharing (`FileShare.Read`, e.g. `File.OpenRead`/`File.ReadAllBytes`)
is refused with a sharing violation. `File.Copy` shares write access and still
works. Close shared connections before opening the file in direct mode. Volumes
without POSIX delete semantics (FAT, exFAT, many network shares) keep opening the
files per operation, with the previous sharing behavior.
Rebuild requires shared readers to be closed. See
[snapshot checkpointing](mvcc-checkpoint.md) and
[the retirement format](mvcc-retirement-format.md).

## Rebuild: refused changes and leftovers (v6 migration note)

`Rebuild` of a database in a caller's stream does nothing and returns 0, as in 5.0.18 to 5.0.21. **Behavior change:** when its
options ask for another password or collation, or give any `CompactStorage` value, it now throws
`NotSupportedException`. Those versions ignored the request and reported success, so an application could take readable data for
encrypted. `:memory:` and `:temp:` behave the same way; there they failed on every `Rebuild` and lost the database.
Up to 5.0.17 a database without a file was really rebuilt. Code that copies the bytes of a stream after `Rebuild()`
has to call `Checkpoint()` or `Dispose()` instead ([#2549](https://github.com/litedb-org/LiteDB/issues/2549)).

SQL `REBUILD` throws `ArgumentException` for an unknown option, such as a misspelled `password`, and for a value of
the wrong type, and 203 for text between the options and the end of the statement. 5.x ignored all of them.

`Rebuild` keeps the password of an encrypted database unless the options name another one or say
`RemovePassword = true` (`REBUILD {removePassword: true}`). 5.x removed the encryption whenever it got options without
a password, also for `REBUILD {collation: 'en-US'}`; 5.0.18 to 5.0.21 then threw 216 as well. Check files that such a
rebuild ran on. A `null` value keeps what the database has.

On Unix a rebuild now syncs the directory after every rename. A failed sync fails the rebuild, and when the syncs go
on failing the database can stay guarded (139): see [rebuild recovery](rebuild-recovery.md).

When a caller's `LogStream` still holds commits after the engine closed, which is the normal case in Shared mode, a
rebuild copies them to `data-log-backup.db` and empties the stream at the end. **Behavior change:** with a `LogStream` and a file at the
usual log name, `Rebuild` throws `InvalidOperationException`. In 5.0.21 such a rebuild without a password change succeeded when the close
had emptied the log (the default), but on Unix later commits went to `data-log-backup.db` and were missing after a crash.
With commits left in the log it threw `ObjectDisposedException` after it had installed the new file. An open that upgrades a v4 file
or repairs one with `AutoRebuild` rebuilds too and is refused the same way. See
[a caller's log stream](rebuild-recovery.md#a-callers-log-stream).

A temporary log that a crash left behind no longer fails the next rebuild when the password has changed. A refused creation (`InitialSize` with a password) leaves no file that asks for a password. One
that an older version left that way (16384 bytes from 5.x, 8192 from a v6 prerelease) opens only with that password:
delete it to use another. Damage in the first page of an encrypted log is still reported as 217, 216 or 103, but the message names the log and the file
stays.

A rebuild that sets or changes a password keeps the old files as backups, readable without a password or with the old one:
see [files that stay readable](rebuild-recovery.md#files-that-stay-readable).

## Compact storage (v12)

Auto creates v12 files; existing v11 files promote on their first beneficial compact
write using the synced header recovery journal. Earlier formats first perform the
checksum and index-ordering migrations below. No document scan occurs merely to
enable compact writes. Legacy mode and explicit BSON rebuild use v11, retaining
checksums and corrected indexes; they cannot downgrade to released v8/v9 engines.
See `compact-document-storage.md`.

## Index ordering migration (format v11)

New files use v11. Writable opens automatically migrate v8/v9/v10 indexes for corrected
nested collation, unsigned ObjectId, canonical document and exact numeric ordering.
A read-only open leaves such a file unchanged and answers queries with full scans
instead of its unmigrated indexes, so a 5.0.21 file opens read-only without a
setting, as it did in 5.0.21. Open the file writable once to get indexed lookups.
`legacy index scan=false` makes a read-only open refuse the file instead. Unique-key
collisions abort before changing data or WAL. Computed/multikey keys regenerate
from documents; scalar member-path indexes reuse their pages after keys that
released updates left stale (for example `19.99` for a stored `19.99m`, including
primary keys) are regenerated from their documents. Old readers reject
v11, and interrupted migrations resume through WAL recovery. Migration can require
substantial temporary/WAL space. See [the compatibility contract](collation-runtime-compatibility.md).
Finite `LIMIT_SIZE` is checked before promotion for migrations that must grow the
file; insufficient budgets leave legacy files unchanged. Computed-index pages are reused during regeneration. An explicit
`index migration limit size` connection option raises the budget atomically with
a successful migration and allows retrying previously interrupted v11 migrations.

Files from 6.0 prereleases that already use v11 or later rebuild their computed, multikey
and computed vector indexes once, on the first writable open. The same open corrects wrong date keys and their order in
all other indexes, which needs no room in the data file: see [dates](release-notes/3250-date-indexes.md). `FIRST`, `LAST` and `MATCH`
now give null when they have no value, so an index over `DISTINCT`, `UNION` or `EXCEPT` of
their results can hold outdated keys (#3191). An index over the whole document, such as
`KEYS($)`, held the keys of empty documents for everything inserted before the index was
created; files from 5.x and older prereleases get it repaired by the migration above. That
migration still refuses a file, unchanged, when unique keys collide or a key is invalid, and
these changes can cause that: drop the index with the version that wrote the file, or change the documents. Files that need neither only get a new
revision in the header. Until the rebuild has happened, or when it cannot succeed, the file
opens as usual and queries do not use indexes with wrong keys; `$database.indexRebuildPending` tells.
That includes a database opened from a stream other than a `MemoryStream` without a stored log
stream. [Reasons and remedies](collation-runtime-compatibility.md#files-of-revision-1-and-2-60-prereleases).
Earlier prereleases refuse the file afterwards with "Database index ordering/collation
differs from this comparer or runtime"; open it with the newer version.

## Legacy WAL conversion (5.x files)

Conversion first drains a legacy WAL completely. While another shared connection may still
read it (a reader's lease, or a reader registry that cannot be inspected) the open is refused
with `LOCK_TIMEOUT` before any document is validated, changing neither file; an unreadable
registry keeps refusing until it can be read, and the file converts once the reader is gone.
Before, the conversion checkpointed only what the readers allowed and then emptied the WAL
anyway, losing the transactions 5.0.21 had committed there.

The same holds for an open query result or snapshot in the process that converts. Before,
the default Shared mode checked only that no other process was attached and emptied the WAL
under a reader of its own process, which then failed. The writable call now waits up to about
one second for the open results of its process to end, so short reads on other threads do not
refuse it. It waits in short turns that hold back new reads. Between them it holds nothing, so
that a loop over one result which reads again inside can go on and end. It gets `LOCK_TIMEOUT`
if a result stays open, and succeeds after that result is disposed. Several threads that run
such loops without any pause can still keep it out: one of their results is always open. Two-file Shared waits in the same way, also for the
results of other processes. Next to another process that has the file open in one-file Shared
it still refuses at once.

A stopped 5.x database whose WAL is not empty also converts on the first writable default
(one-file) Shared open: that open proves it is the only participant (bootstrap mutex and
exclusive DMS) before it drains the WAL. Earlier v6 builds refused it with `LOCK_TIMEOUT`
although no other process was running.

Legacy WAL pages carry no checksum, so their replay is validated. A committed legacy WAL page
that is not a page of its type (an unknown type, or page 0 that is not the header) or that
names a page beyond both files and every page a committed header counts, and a committed
header of another database (another creation time), fail the open with `INVALID_DATABASE`,
changing neither file (5.0.21 wrote it over the header, that far into the data file, or
replayed the other database into it). Keep both files then: the log can hold commits that the
data file does not have. Committed pages that concurrent 5.x writers allocated
above the data file's last page stay valid, and a torn tail after the last commit is ignored
as before. The creation time identifies the database that was created, not each copy of it: a
log left beside a fresh copy of the same seed file still passes, as in 5.0.21 (#3043 tracks
the ambiguous ownership cases). A 5.x data file found beside its conversion's WAL (whose
converted header never reached the device) fails to open instead of being replayed.

The first writable open can be stopped while it copies the 5.x WAL into the data file (a killed
process, a power cut). 5.0.21 can still open that database, commit to it and end without closing.
v6 recognises what its own stopped open appended to that WAL, between the commits of both 5.0.21
sessions, and replays every commit. The v6 prereleases refused this WAL as damaged.

## Breaking change: exact numeric comparison

Mixed numeric types (`Int32`, `Int64`, `Double`, `Decimal`) now compare by their
exact represented values, as MongoDB does. Previously a double was rounded to
decimal first. A double and a decimal are therefore equal only when the double
holds that exact value: `0.5 = 0.5m` and `1.0 = 1m` still match, but binary64
`0.1` (0.1000000000000000055511151231257827…) is greater than decimal `0.1m`.
Every query path now agrees: index seeks, full scans, `DeleteMany`/`UpdateMany`
predicates, in-memory expressions, `GROUP BY`, and `BsonValue` equality and hash codes.
Previously an index seek could disagree with a full scan.

A query that compares a decimal field with a fractional double no longer matches.
For example, `$.price = 19.99` (the literal `19.99` is a double) does not find a
stored `19.99m`. Compare with a decimal instead:

```csharp
col.Find(BsonExpression.Create("$.price = @0", 19.99m)); // decimal parameter
col.Find(Query.EQ("price", 19.99m));
col.Find("$.price = DECIMAL(19.99)");                    // rounds the literal to decimal
```

The same applies to a `double` passed as a parameter (`"$.price = @0", 19.99`), to
`Query.EQ("price", 19.99)`, and to LINQ that casts between the types:
`(double)x.Price == d` and `x.Price == (decimal)d` with `double d = 19.99` match no
stored `19.99m`, because the cast is not applied in the query. Use a `decimal`
variable: `x.Price == 19.99m`. Ranges are affected at the boundary: `price >= 31.6`
does not return a stored `31.6m`, because the double is slightly larger. Whole numbers match across all numeric types.

Use one numeric type per field, or convert explicitly, when a field holds values of
both types.

## Data-page and WAL checksums (#2935)

New files use format v10. Writable v8/v9 opens automatically recover the legacy
WAL and durably publish v10 before accepting writes. Existing pages gain
checksums lazily when written; cutover only rewrites the header.
Read-only legacy opens preserve their files. Older engines refuse v10, so keep a
backup before writable open if backward compatibility is required.

Recovery validates salted WAL frame checksums, transaction page counts/digests,
and commit order. Missing, torn, or stale frames discard the incomplete transaction
and its dependent tail; `$database.recoveryDiscardedWalBytes` reports excluded bytes
and `$database.recoveryInvalidWalTail` distinguishes invalid/partial frames from
intact unconfirmed tails. Shared mode retains the report across internal reopenings.
A log that belongs to another database or another copy of this one is no longer cut
beside a v6 data file when it holds commits that the data file does not have: the open is refused with
`INVALID_DATABASE` and both files stay as they are (#2785). The same holds for a missing
or empty data file, or an encrypted one that ends within its first page, beside such a
log. So deleting the `.db` file of a database whose log still holds commits (after a crash, or a close
with `CHECKPOINT = 0`), or replacing it with another database or a backup from before the last
checkpoint, no longer gives an open database: 5.0.21 replayed the leftover log. Beside
another 5.x file, a 5.x log is still replayed as by 5.0.21, unless it commits another
database's header or a page out of range. Move the `-log` file
together with the `.db` file.
Checkpointed data pages also have checksums and fail explicitly when damaged.
Checkpoint uses a temporary header journal to recover torn header writes.
Automatic conversion keeps verified legacy redo until v10 publication is durable,
using 32 KiB of temporary WAL, independent of database size (plus the encryption
preamble). `$database.checksumCoverage` distinguishes Mixed from Complete
protection. Explicit rebuild completes coverage; cold legacy pages remain
unchecksummed until written or rebuilt.
Plain and encrypted files use the same validation. See the
[format, conversion, and recovery details](page-and-wal-checksums.md).

## `BsonValue` CLR collection compatibility

`new BsonValue(object)` now supports CLR arrays, lists, and dictionaries as
mutable BSON containers. `AsArray`, `AsDocument`, JSON conversion, comparison,
and database persistence all use one stable BSON container for each wrapped
value.

Collection inputs are copied during construction. Later changes to the source
list or dictionary are therefore not reflected in the `BsonValue`. Dictionary
keys use case-insensitive BSON document semantics; when source keys differ only
by case, the last value enumerated wins.

`BsonValue.GetHashCode()` now agrees with `Equals()`: numerically equal values
(`1`, `1L`, `1.0`, `1m`), binary values with the same bytes, UTC-equivalent
dates, and arrays/documents with equal content share a hash code. Collection
hash codes are content-based, so they change when the collection is mutated.

Comparing a double that decimal cannot hold (NaN, infinity, or a magnitude of
2^96 and above) against an `Int32`, `Int64` or `Decimal` used to throw
`OverflowException` from `CompareTo`/`Equals`. Such a double now orders by its
sign (NaN and negative values first) and never compares equal.

## Stream ownership change

Streams supplied through `EngineSettings.DataStream`, `LogStream`, and
`TempStream`, or through the `LiteDatabase(Stream)` constructor, remain open
after the database is disposed. The caller owns these streams and must dispose
them after disposing the database. Engine-created file and temporary streams
are still closed by the engine.

Applications that previously relied on database disposal to close supplied
streams should add explicit stream disposal, for example:

```csharp
using (var stream = File.Open("data.db", FileMode.OpenOrCreate))
using (var database = new LiteDatabase(stream))
{
    // Use the database. It is disposed before the caller-owned stream.
}
```

## Transaction and WAL cleanup

Repeated safepoints reuse the transaction's existing unconfirmed WAL page
positions. A confirmation page is always appended after the transaction's
other pages, retaining the existing recovery format and ordering. Readers of
committed versions continue to use separate, immutable WAL positions.

Transaction cleanup errors no longer prevent removal from the transaction
registry, clearing the thread's transaction slot, or releasing its transaction
lock. Explicit cleanup also releases collection locks on their owning thread.

Transactions no longer run managed cleanup on the finalizer thread. The
monitor already retains registered transactions and releases their pages and
readers during explicit engine disposal. Applications must still finish their
transactions on the originating thread and dispose their databases; garbage
collection does not release abandoned thread-affine locks in a live engine.

## Checkpoint sync modes 2 and 1 are experimental (v6 migration note)

`Checkpoint Syncs=2` and `Checkpoint Syncs=1` need the opt-in
`Checkpoint Syncs Experimental=true` (`CheckpointSyncsExperimental` on
`ConnectionString` and `EngineSettings`); without it the connection string or the
engine open is refused with an `ArgumentException` that names the key. The default,
4 syncs per checkpoint, needs no opt-in. A bare `checkpoint syncs=N` (no `;`) is
now read as the option instead of a filename. Mode 2 is as safe as 4 against power
loss but weaker against media damage, and mode 1 survives only a process crash; both
stay experimental until a device-level power-cut campaign and one release of field
use (D-03 in [v6 decisions](v6-decisions.md)). See [checkpoint modes](checkpoint-modes.md).

## Durable commits (#2818)

Every committed transaction is now synced to the storage device before the
commit returns, so acknowledged commits survive power loss on storage that can
sync. Storage that rejects the sync (some network shares and virtual file
systems, #2242) falls back to the earlier behaviour for commits, checkpoints and
format conversion; `$database.durableLogFlush` reports which one is in effect. A
sync that fails with an I/O error still stops the engine before data is overwritten.
On Linux and macOS this requires LiteDB's own device sync: released .NET runtimes
lose every `fsync` error in `FileStream.Flush(true)` (dotnet/runtime#124725), which
had hidden EIO and unsupported-sync answers alike. After a failed sync the operating
system can keep showing data that the device never got, also to the next open, and a
later sync succeeds without it. The engine that stops after such a failure therefore
writes the data the sync should have saved once more, so that the next sync covers it: before, a
commit after a reopen could be confirmed and still be lost with the power. File handles are now synced with
`fsync` (`F_FULLFSYNC` on macOS, falling back to `fsync`), so such storage reports
`durableLogFlush=false` and an EIO stops the checkpoint. Encrypted databases on
such storage now fail when their WAL is created, as they already did on Windows:
the encrypted preamble requires a successful sync and has no fallback. This costs about one
device sync per commit (about 1 ms on NVMe, far more on hard disks and network
volumes); batched transactions and `InsertBulk` are unaffected. Set
`durable commits=false` (`DurableCommits = false`) to restore the earlier
behaviour, where commits survive a process crash but not necessarily a power
loss. See [the trade-off](connection-string-parsing.md#opting-out-of-durable-commits-2818).

## Connection strings and equals signs in filenames

Raw paths such as `data/test=1.db` now work in the string constructors.
A single unknown `key=value`, including `tenant=acme` or a typo such as
`filenam=production.db`, is treated as a filename; this changes the previous
custom-option behavior. Input containing both `=` and `;` is parsed as options
and never falls back to a filename. Use `new ConnectionString { Filename = path }`
for arbitrary paths. See [the parsing compatibility notes](connection-string-parsing.md)
for explicit syntax and integration requirements.

## WAL write and transaction failure containment

A WAL write that may have left a torn frame stops the engine before the WAL writer is
released, whatever the exception type: a failed overwrite of a transaction's own slot, an
append whose truncation failed (the original write failure is reported, not the cleanup's),
an append while a header journal is outstanding (its cleanup never truncates the journal),
and a checkpoint or file format promotion that fails while it holds the WAL writer. 5.0.21
rolled back and continued after a non-I/O failure; a later commit could then land behind the
torn frame and be lost at recovery. A commit already waiting for the writer now finds the
engine stopped.

A caller stream other than a `MemoryStream` may hold frames after their write returned (a
`BufferedStream`, a `FileStream` with a large buffer) and write them during its next write,
seek, length query, or flush. If a failure occurs while the stream may still hold a frame
from the batch and the batch's final flush has not succeeded, the engine stops permanently. A reader's
access (a seek) first flushes what the stream holds for the writer, under the lock the
wrappers share; any failure there fails the read as a write failure of that file and is
handed to the writer, whose batch fails. Before, the reader's seek tore a frame the writer
never heard of. The engine still flushes a caller stream once per WAL batch and per sync, not
per page. A caller stream must not replay a write that failed at another position.

A successfully truncated unconfirmed append does not by itself make the WAL unusable;
the original failure still propagates. I/O failures handled by commit or rollback still
stop the engine under the normal operation-level policy. The stop comes before the failed commit
lets go of the database header, so a commit or query that waited for it fails too. Before, also in 5.0.21, such a
commit could save the failed one's change: a collection was gone although its drop had thrown, or was listed but
unreadable although its creation had failed ([#3289](https://github.com/litedb-org/LiteDB/issues/3289)). In the same
way, a call that waited for a failed checkpoint now reports that failure, never a checksum error of the log.

The stop is terminal. A failure that reaches the commit or rollback path is recorded (file,
operation, error, time, whether the log file was kept) before the stop; a torn WAL append,
checkpoint or promotion failure stops the engine without a record in this change (recording
for those paths arrives with the durability protocol change). After the stop the engine
performs no further write or sync on its handles, except that after a failed sync it writes once more what
that sync should have saved ([durable commits](#durable-commits-2818)); no close-time checkpoint runs, and every later call, reads included,
throws `IOException("Engine closed after an I/O failure ...")` carrying the original failure
as its inner exception. Dispose and reopen the database: recovery shows exactly the commits
acknowledged before the failure.

### A failed automatic checkpoint (#2821)

When the log exceeds the `CHECKPOINT` pragma, the call that committed last also copies the log into the data
file. In 5.x a failure of that copy, for example on a full disk, was thrown by the call although its commit was
already saved in the log: the document was there after a reopen, and a retry inserted it twice. Such a call now
succeeds. The failure stays visible:

- The event `AutomaticCheckpointFailed` is raised on [`LiteDB.Shared`](#litedbshared-diagnostic-events), for Direct databases too.
- A Direct database is stopped, and its next call throws the `IOException` above, or a `LiteException`
  (`ENGINE_DISPOSED`) with the cause inside when that was no I/O error, for example denied access. A Shared connection
  starts the next call from the log and tries the checkpoint again; a commit that finds no room in the log throws.
- The log keeps every commit until a checkpoint succeeds. An explicit `Checkpoint()` still throws.
- A two-file Shared connection (`Shared One File=false`, and always below .NET 8) also checkpoints when a call closes its
  engine, from 50 log pages on. A failure of that checkpoint raises the same event: the log stays for the next call.

The same holds for a commit on another thread that was waiting for its device sync when the checkpoint failed: it
succeeds if a sync covered it. A call still throws when its commit may be lost: a sync of the log failed before any sync
covered the commit (`DurableCommits=false`, or storage that cannot sync), the storage failed before that in a
way that can cost its cache (it may have turned read-only or be gone; not when it only refused one operation: no space,
quota or file handle left, denied access, a file that another program holds or that cannot be synced), the header of a database that
never had a checkpoint cannot be synced, the checkpoint, or another thread meanwhile, found a damaged file, or the log
exists only in memory (a stream database without a log stream) and no checkpoint had completed since the commit. A
transaction handle is then `Indeterminate`. The exception is the last bullet above: with `DurableCommits=false`, a call on a two-file
Shared connection succeeds even when the checkpoint at its close cannot sync the log; the event reports it.

Opening a file whose indexes must be rebuilt still throws when the checkpoint after the rebuild fails. The rebuilt
indexes are saved: the next open does not rebuild them again.

### A failed close (#3047)

`Dispose` copies the log into the data file and removes the log. In 5.x a failure of that copy, or of any other step of
the close, disappeared: `Dispose` returned normally, and a copy of the `.db` file alone could miss the latest commits.
`Dispose` still does not throw, because an exception from it would replace the one that already leaves a `using` block.
Every other step of the close still runs. The failure is raised once as the event `CloseFailed` on
[`LiteDB.Shared`](#litedbshared-diagnostic-events), for Direct, Shared and stream databases. Its last field says what became of the log:

- `kept`: the log file has content. Keep `.db` and `-log` together: the next open recovers the commits.
- `empty`: no commit is missing from the data file because of the log. Another step failed, for example removing the empty log.
- `lost`: a stream database without a log stream keeps its log in memory. What the data stream does not have yet is gone.
- `unknown`: the log could not be read, or somebody moved or deleted it while it had content. Look for it, and treat it as `kept`.

The next open cannot recover what never reached the disk: a file that is damaged, or commits with `durable commits=false`
whose log sync failed.

A failed write or sync also stops a Direct engine or the current Shared engine, and the call that met it throws. No
checkpoint may follow such a failure. If the connection is then disposed and its log still has content, `CloseFailed` names
that earlier failure. If another process still has the database open, that is left to the last process to leave; a
read-only one reports nothing. After a writer in another process failed or was killed, the last Shared connection to leave runs no checkpoint
either, because only the next open may repair its work: `CloseFailed` says so. The same failure can be reported once in each process
that met it. Each connection of two-file Shared tries its own final checkpoint, and each one that fails is reported.
With `CHECKPOINT = 0`, as the connection
last read it, neither is reported, because the log is left by choice. If only the checkpoint at the end of a Shared call failed, the connection goes on and event 6 reports
it (#2821).

The event is raised after the close gave back its locks, on the thread of the `Dispose` that closes the files, before that
`Dispose` returns. A listener should therefore return soon. It may use the database. On a disk that still fails, its own
close fails as well: until the listener returns, what it does with that database raises no further event 6 or 7, also on
threads and tasks that it starts. Work that goes on after the listener returned raises them again, and so does work that the
listener hands to a thread that already runs. An application that retries there needs its own limit. At most eight
listeners run inside one another, for different databases. What a listener throws is ignored; one
whose own wait was interrupted has to interrupt its thread again. A second `Dispose` that runs at the same time can return
before the listener does. The event can come later or from a background thread:

- for a database that nobody disposed, and when `Dispose` stopped waiting for the close (events 3 and 5),
- when a Shared connection closed its files itself while it was idle, or after a call or open. This one is also raised with
  linger on,
- when `Dispose` ran inside a call of the same or another Shared connection: after that call.

`Rebuild` closes the database first. If it ends because that close failed, it throws, and the event says what became of the log.

An application that closes the streams of a stream database before the database itself gets the event too. Native AOT needs
`<EventSourceSupport>true</EventSourceSupport>` for all these events.

A `Dispose` that met a call of another thread in its last moment could fail its final checkpoint with "Cannot access a
closed file", without any disk fault. That is fixed.

A close can also leave the log without a failure, for example with `CHECKPOINT = 0`, beside an open reader, while a call
still runs on another thread, or while another process has the database open. So an application that copies the `.db` file alone should:

1. close its readers and keep other writers out,
2. call `Checkpoint()`, which throws when it fails, and then `Dispose`,
3. check that `-log` is absent or empty. If it is not, copy `.db` and `-log` together.

A transaction whose safepoint failed to write its pages can only roll back: later reads and
writes in it throw "can only be rolled back", and `Commit` rolls it back and throws. A
`$dump` or `$page_list` read inside an explicit transaction that pins one of the
transaction's own WAL slots no longer fails the next safepoint or commit (which used to stop
the engine and mark the data file invalid): the new version is appended and the pinned slot
stays readable.

### A failed rollback (#2803)

A failed statement rolls its transaction back. In 5.x, when that rollback failed too, for example on a full disk, the
caller got only the rollback's error and never learned why the statement had failed. The first error is now the one that
is thrown, also from `Commit`, a query, a failed write of a FileStorage upload and the index migration of an old file:

- The rollback's error is in `Exception.Data["LiteDB.StatementRollback"]`: the exception itself, or its text where .NET
  Framework refuses the exception because its type is not serializable, as for a `LiteException`. An exception type of
  your own that refuses data is thrown without it. When a query fails in a transaction handle, or your code fails there outside a
  write, the handle rolls back, and the key is `LiteDB.TransactionCleanupError`. A failed write of a handle, also one
  that your document sequence fails, uses `LiteDB.StatementRollback`.
- When several cleanups fail, the first stays attached, and the second one is in its own `Data`.
- An exception object that your code throws more than once, such as a static one, keeps what an earlier failure
  attached to it. So does the error of a stopped engine, which every later call throws.
- `Exception.ToString()` does not print `Data`. An application that logs only that text no longer sees the failed disk
  after such a statement: log the entries of `Data` too.
- `Rollback()` in your `catch` block is a next call: when it fails, it throws its own error, which then replaces the
  first one, unless you guard it. On a Shared connection and in a transaction handle it has nothing left to do when the failed
  statement already rolled back. It has when the transaction is still active, as after a refused `Commit` or a document that
  could not be mapped before its statement.
- When a query fails, or a document of it cannot be mapped to your class, and its end fails too, that error is in
  `Exception.Data["LiteDB.QueryRelease"]`, or in `LiteDB.SharedRelease` for the end of a result of a Shared connection. The end of the sequence that you passed to a failed `Insert`, `Update`,
  `Upsert` or `Delete` is in `Exception.Data["LiteDB.InputRelease"]`, the end of a failed checkpoint in
  `Exception.Data["LiteDB.CheckpointRelease"]`, and the close of the file of a `SELECT ... INTO $file`, for example on
  a full disk, in `Exception.Data["LiteDB.OutputFile"]`.
- A failed `Checkpoint()` of a Shared connection throws the failure itself, as a Direct one does, not a later "Engine
  closed after ..." around it.
- When a Shared connection also fails to give the database back after a failed call, that error is in
  `Exception.Data["LiteDB.SharedRelease"]`; it used to replace the first error. The same holds for a result that is
  disposed after a call, a read of another result or a transaction handle failed on this thread, for example by the end
  of a loop around that call. LiteDB cannot see
  whether your code handled the error in between: only when a later call or read succeeded (a `Rollback()` does not
  count) does the `Dispose` throw its own error again. On a Direct database the key for a result is `LiteDB.QueryRelease`.
- The same holds for a transaction handle that is still active when a call fails, such as a refused `Commit` with an open
  reader, or a statement of the database beside the handle: when the rollback of its `Dispose` fails too, that error is in `Exception.Data["LiteDB.TransactionCleanupError"]` of the
  first one, unless a later call succeeded. A document that cannot be mapped and SQL text that cannot be parsed count as a
  failed call. What your code or LiteDB throws outside of a statement does not: a `BsonExpression` that cannot be parsed, a LINQ
  expression that cannot be translated,
  a file that `FileStorage` does not have, or a source stream that fails. When a stream from `FileStorage.OpenWrite` ends in
  between and saves its file, that is a later call that succeeded. That is also so when the `Dispose` of the database ends the
  handle. Two errors of a `Dispose` are always thrown, because they say more than the first one: a handle that another
  thread still uses stays open, and a Shared connection could not be closed.
- An upload whose source stream fails still throws a `LiteException` that names both errors when the rollback fails too,
  with both inside an `AggregateException`.
- A stream from `FileStorage.OpenWrite` whose write failed takes no more: `Write` and `Flush` throw the first error
  again, and `Dispose` no longer writes. Before, the `Dispose` of a `using` block tried again: its error replaced the
  first one, or it saved a file with a missing chunk.
- `OpenWrite` on an existing file removes the old content when it opens, as before. Until the stream is flushed or
  disposed, and after a write that failed, a file that had content keeps its old name and metadata, but `OpenRead`
  throws; before, the old record could describe a mix of old and new chunks. Write the file again from the start, or
  delete it. (A `BsonMapper` that stores `int` as another type, or renames `Chunks` or `Length`, keeps the old behaviour
  here.) What an earlier `Flush` saved stays readable up to there; a `BufferedStream` around the stream flushes on its own.
  In a transaction, a failed write rolls back and brings the old file back. `Upload` keeps the old file when it fails.
- The stream does not see that another statement in its `using` block failed: its `Dispose` still saves what was
  written, as before. When that statement stopped the engine, the `Dispose` throws the "Engine closed after ..." error in
  its place; when it rolled your transaction back, chunks written before the rollback are missing. Do not mix other
  statements into the block, or use `Upload`.
- The failed rollback still stops the engine, and nothing of the statement is there after a reopen. The next call on a
  Direct database throws the rollback's error as described above; a Shared connection starts its next call from the log.
- An error that may rest on an earlier commit whose sync failed is still replaced by that failure, which now carries it
  in `Exception.Data["LiteDB.StatementError"]`.

## Caller streams: stored settings and non-writable streams

`new LiteDatabase(stream)` without a log stream keeps its WAL in memory, so every
commit is checkpointed into the caller's stream. This is now an engine setting of
the open only: the stored `CHECKPOINT` pragma is no longer rewritten to 1 by the
constructor and restored by `Dispose` (a file opened by name afterwards keeps its own
checkpoint size, also when the stream-based instance was never disposed). `Dispose`
can be called twice, and disposing with an open explicit transaction rolls it back
and releases the engine's use of the caller-owned stream without disposing it.

A full disk no longer destroys such a database. The log is in memory, so a copy into
the stream that stopped halfway could not be repeated: after a refused insert, or a
refused upgrade of a 5.x file, the database could not be opened again (5.0.21 did this
too, silently in `Dispose`). The copy now gets its space first. When that fails,
the stream keeps its last complete checkpoint, and the commit that ran the copy throws.
Commits that returned while a reader or another transaction was open, and with
`EngineSettings.DataStream` or a `MemoryStream` all commits since the last checkpoint,
may not be in it yet: they are lost. `Dispose` does not throw then, but raises the event
[`CloseFailed`](#litedbshared-diagnostic-events). A stream that
cannot shrink (`SetLength` throws `NotSupportedException`) can keep a part of a page at
its end; the next open accepts it. `Dispose` checkpoints such a database also when its
`CHECKPOINT` pragma is 0, which through 5.0.21 lost every commit since the last
`Checkpoint()`; with a log stream, 0 still means that `Dispose` leaves them in the log. A crash or a
device error during the copy is still not repairable. Supply a log stream to keep the
database and those commits. A full disk can still stop the copy where changed blocks need
new space: on btrfs, ZFS and APFS clones, and with file system compression; and where the
storage reports it only at a sync (some network file systems), for a `BufferedStream` and
for a file that was copied with holes. A commit that makes the stream longer, or uses
empty pages of `InitialSize`, writes its new pages twice and syncs once more. The first
change to a page after opening also writes its empty parts again. A creation that a full
disk refused leaves the stream as empty as it was, if it can be shortened (`SetLength`)
and holds no bytes back. A `FileStream` or `BufferedStream` can keep refused bytes in its
buffer: discard it after a refused creation, and delete the file.

A caller's data or log stream that cannot be written (`LiteDatabase(Stream)` or
`EngineSettings` streams, e.g. a `FileStream` opened with `FileAccess.Read`) opens as
before while opening changes nothing. When opening would have to change a stream
(recovery, header-journal repair, trimming a partial page, index migration or
checksum conversion, e.g. any 5.0.21 file) it opens read-only with `legacy index
scan` instead, as 5.0.21 read such streams: explicit transactions still work, write
operations are rejected. Such storage is never checkpointed, promoted to compact
storage, marked for rebuild or rebuilt (`Checkpoint()` and `Rebuild()` return 0, as
in 5.x; for a database file whose log stream cannot be written `Rebuild()` throws `IOException`, while `Upgrade` and `AutoRebuild` still rebuild the file; a checkpoint of a non-empty caller log throws `NotSupportedException`), and
the caller's `EngineSettings` instance is not modified. A non-writable data stream
without a caller-supplied log stream rejects writes with `IOException` before they
are acknowledged, including when opening needs no changes. Explicit transactions
that only read remain available. For writable sessions over non-writable data,
supply a writable log stream and retain it alongside the data: commits stay in that
log and reopening requires both streams. Durability promises for other
custom streams are unchanged (#3044).

## Legacy collection pages and vector metadata

A collection from which a released 5.x engine (5.0.21) dropped an index stays writable after
the writable open migrates it. 5.0.21 left the tail of the dropped index entries after the
collection page's index list, and this version read those bytes as vector metadata: every
insert then failed with "request page must be less or equals lastest page in data file", after
the file had been converted, so 5.0.21 could not open it anymore either. The engine now reads
a page's vector section only when the page lists a vector index, and keeps it only when it decodes and
names exactly those indexes. A vector index whose section a release without vector support
(5.0.21) displaced when it rewrote the index list has no metadata: read-only opens work, a
writable open reports it as damage (`INVALID_DATAFILE_STATE`), and the rebuild drops only that
index, listing it in `_rebuild_errors` instead of rebuilding it as an ordinary index. Vector
indexes written by 6.0.0 prereleases keep their metadata through migration and rebuild.

Up to 6.0.0-prerelease.355, inserts into a vector index failed with error 999 ("this page shout be
space enouth for this new vector node") and stopped the engine for vectors of 365 to 378, 467 to 519,
637 to 801 or 977 to 1646 dimensions, such as 512, 768, 1024 and 1536. This version inserts them, also
into files written by those prereleases. The indexes need no rebuild.

`Rebuild()` no longer reads vectors as documents. A vector of 1,997 values or more is stored outside its
index node, in the data pages of the collection, and up to 6.0.0-prerelease.355 a rebuild tried to read each of
them as a document. Usually that only added false entries to `_rebuild_errors`; bytes that happened to form a
document were added to the collection or took the place of a stored document. In a collection with a vector index,
documents that an index refers to now come first, and documents without a clear owner are counted in `_rebuild_errors`.

A `BsonVector` can now be an `_id` or a key of an ordinary index (up to 255 values, as keys are limited to 1,023 bytes),
a mapped `BsonVector` member can be read back, and `new BsonVector(null)` is a BSON null. Such a member reads only a
BSON vector; for another stored form, or for a class derived from `BsonVector`, use `BsonMapper.RegisterType`.
In a LINQ expression, `Values` of such a member is now refused instead of matching nothing; compare the member itself
with a `BsonVector`. This includes members with a serializer of their own, and lambdas over a captured list of vectors
(`vectors.Select(v => v.Values)`): compute such a value before the query. `Values` of a captured vector works.

Thanks to [@RamiNoodle733](https://github.com/RamiNoodle733), who fixed vectors as keys of ordinary indexes
([#3190](https://github.com/litedb-org/LiteDB/issues/3190), [#3204](https://github.com/litedb-org/LiteDB/pull/3204)).

`Query.EQ`, `Query.Not`, `Query.In` and the other `Query` and `Query.Any()` helpers now compare with a vector that is
passed to them, as a parameter; before, they compared with an array of its rounded values and selected wrong documents.
A `float[]` that is passed to them becomes a vector. A mapped `float[]` member is stored as an array, so
pass a `BsonArray` for it, or use LINQ. `EnsureIndex` refuses such an expression with a `float[]` or a vector,
also if the index exists, because an index expression cannot have parameters: pass a `BsonArray` there as well.

**Do not turn such an expression into a string.** The text holds only the name of the parameter, not its value, so
`string s = Query.EQ("A", new[] { 1f, 2f }); rows.DeleteMany(s);` is refused, see
[a parameter without a value is an error](release-notes/3273-parameter-without-value.md). Pass the `BsonExpression` itself. The same applies
to LINQ expressions and to `BsonExpression.Create("A = @0", value)`.

## Shared mode on Unix: long and non-ASCII database paths

On Linux and macOS, `Connection=shared` now opens databases whose URI-escaped
path would exceed the runtime's 255-character named-mutex limit, for example a
directory named with a few dozen Cyrillic or CJK characters. Previously every
shared open of such a path threw `ArgumentException` from the `Mutex` constructor;
5.0.21 opened them. With the default and `UriEscape` strategies, a Unix name is
hashed (`sha1-` + SHA-1 of the lower-cased full path) only when the escaped name
plus the longest mutex suffix (`.Turn.Mutex`) would exceed that limit; escaped
names of up to 244 characters keep their existing identity, and Windows naming is
unchanged. Earlier prereleases without the `.Turn` mutex could open names of 245
to 249 characters; running them together with this version on such a path is
unsupported.

## Known pre-existing custom engine ABI break

Custom `ILiteEngine` implementers and decorators compiled against LiteDB 5.0.21
must be recompiled for v6. The vector API added `EnsureVectorIndex` to
`ILiteEngine` in dev commit
[`66ec615a1b03058a84e2841caf0a72b2a4a2ae1d`](https://github.com/litedb-org/LiteDB/commit/66ec615a1b03058a84e2841caf0a72b2a4a2ae1d).
An old implementer lacking that method fails to load with `TypeLoadException`.
This predates transaction handles and affects current dev and both Phase 3 and
Phase 4 assemblies. Recompile the decorator with a forwarding implementation of
`EnsureVectorIndex`, or explicitly refuse unsupported vector operations according
to its policy. The transaction-handle API does not unwrap custom decorators.

This limitation does not apply to v5.0.21 callers of `ILiteDatabase`,
`ILiteCollection` and legacy `BeginTrans`/`Commit`/`Rollback` that do not implement
`ILiteEngine`. Hosted compatibility tests execute those unchanged binaries,
current-dev-compiled engine decorators, and a separate assertion of the documented
old-implementer limitation on dev, Phase 3 and Phase 4.

The released-caller tests do not cover the query, mapper and packaging changes in
the next section; some of them break 5.0.21-compiled callers as well.

## LINQ changes

- **Ranges on an enum stored by name throw** `InvalidOperationException`
  ("Numeric operations are not supported for enums stored by name"). Names sort as
  text, so 5.0.21 returned wrong rows for `x.Level >= Level.Mid`. The message names
  the fix: list the values (`x.Level == Level.Mid || x.Level == Level.High`, or
  `levels.Contains(x.Level)`), or store the enum as a number from the start with
  `BsonMapper.EnumAsInteger`.
- **The `StringComparison` argument counts.** `x.Name.StartsWith("bob",
  StringComparison.Ordinal)`, `EndsWith`, `Contains` and `Equals` are now
  case-sensitive when the argument says so (litedb-org/LiteDB#2847). 5.0.21 ignored
  it and used the collation of the database. Use `OrdinalIgnoreCase`, or drop the
  argument.
- **`<`, `<=`, `>` and `>=` on a nullable member do not match null**, as in C#. Add
  `|| x.N == null` where the rows are wanted. See
  [LINQ comparisons](shared-query-ir.md#linq-numeric-and-nullable-comparisons).
- **A query that the engine cannot compute throws** `NotSupportedException`. For the
  shapes below, 5.0.21 mostly read a field that does not exist or used an operator
  that does not fit the value. The result was null, or a value of another type. Null
  sorts below every value, so `<` matched every document, and `DeleteMany` deleted it.
  - The length of a period: `x.End - x.Start`, `(DateTime.Now - x.Created).TotalDays`.
    Compare the dates: `x.Created > DateTime.Now.AddDays(-30)`.
  - Members of a `TimeSpan`, `DateTimeOffset` or `Uri`, which are stored as one value:
    `x.Length.TotalHours`, `x.Offset.Year`, `x.Address.Host`. Compare the whole value.
  - Elements of a string, a `byte[]` or a dictionary: `x.Name.First()`, `x.Bytes[0]`,
    `x.Numbers.Any(pair => pair.Value == 2)`, and the indexer of a dictionary whose key
    is not a string. `x.Numbers["a"]`, `ContainsKey`, `Count` and `Any()` work.
  - Casts without a function: a fraction to anything but `int` or `long`
    (`(short)x.Price`), a `char` to a number (`x.Code < 'c'`), an enum stored by name to
    a number outside `==` and `!=` (`OrderBy(x => (int)x.Level)`), and
    `Convert.ToInt32` and its siblings for `bool`, `char` or a number base.
  - Operators that you defined for a class (`x.Price + x.Tax`), and `&` and `|` on
    integers.

  Only shapes that read the document are refused. Without a member of it, the client
  computes the value: `x.Length > end - start` works. A converter registered with
  `BsonMapper.RegisterType` keeps the members and operators of its type available,
  because only the application knows what it stores.
- **Casts of captured numbers follow C#.** `x.Day < (int)span.TotalDays` with 10.75 days
  means `x.Day < 10`. 5.0.21 rounded to 11, so `DeleteMany` deleted a document too many,
  and ignored casts such as `(byte)number`. A cast of a member, `(int)x.Price`, still
  rounds, as in 5.0.21.
- **A captured value that cannot be computed fails the query only when a document needs
  it**, with `LiteException`: `to == null || x.At.Date <= to.Value.Date` works with a null
  `to`, and so does `filter == null || x.Id == filter.Id` with a null `filter`. A plain call of your own code that throws, such as `x.Name == Normalize(name)`,
  still fails while the query is translated.
- **Dates.** `x.At.Date <= utcValue.Date` compares calendar dates, as in 5.0.21, also in
  lists. A plain member is compared by the instant: outside UTC, `x.At >= utcValue.Date`
  starts at midnight UTC, where 5.0.21 used midnight of the local time zone.
- **Invalid text in a query throws** `LiteException` instead of becoming null:
  `x.At > DateTime.Parse(text)`, and the same for the other parsers (`int.Parse`,
  `Guid.Parse`, `new ObjectId(text)`, `Convert.ToDateTime` and so on). 5.0.21 compared
  with null, so `>` matched every document, and `DeleteMany` deleted it. Null text is
  invalid too, also for `Convert`, where C# returns 0. As in C#, only text that a
  document reaches is parsed: `text == null || x.At > DateTime.Parse(text)` works. The
  database parses with its own culture, as before. Text of the document, such as
  `int.Parse(x.Text)`, still gives null for that document.
- **`x.Code == 'b'` works for a `char` member.** 5.0.21 compared the stored text with a
  number and never matched. `Count` of a dictionary or a `BsonDocument` member is its
  number of entries; it was always 1. `(int)` and `(long)` also convert `float` and
  nullable fractions; 5.0.21 dropped those casts.

## Connection strings from LiteDB 4

A plain number below 1 MB in `cache size`, such as the LiteDB 4 page count
`cache size=5000`, is ignored, as in 5.0.21 and like the other LiteDB 4 options.
Prereleases refused it. Write a unit for a small cache: `cache size=512KB`.

## API, mapper and package changes since 5.0.21 (v6 migration note)

These changes come from the dev line, not from the v6 phases, and were not
listed before. Recompile every assembly that references LiteDB; binaries compiled
against 5.0.21 can fail with `MissingMethodException` at the first call below.

- **`ILiteQueryable.Select` returns `ILiteQueryable<K>`** instead of
  `ILiteQueryableResult<K>` (both overloads), so `Where` and `OrderBy` work after
  it. Most source compiles unchanged. Three shapes do not: assigning the result
  again (`var q = col.Query().Select(...); q = q.Limit(10);`, CS0266: declare `q` as
  `ILiteQueryableResult<K>`), wrapping it (`Task.FromResult(....Select(...))` as a
  `Task<ILiteQueryableResult<K>>`, CS0029: name the type argument), and mocks that
  return an `ILiteQueryableResult<K>` (CS1503: return an `ILiteQueryable<K>`). A
  compiled 5.0.21 caller of `Query().Select(...)` fails to bind.
- **`ILiteQueryable<T>` has new members.** Custom implementations change the return
  type of `Select` and add `ThenBy` (2), `ThenByDescending` (2), `GroupBy<K>` and
  `SingleOrDefaultById`.
- **`ILiteRepository` has no new members to implement.** `SingleOrDefaultById` is an
  extension method; the array and list overloads, and the one for collection
  expressions (`RepositoryItems<T>`), are default interface members on .NET 8+. Moq
  mocks of the `IEnumerable<T>` methods need `CallBase = true` there, strict ones
  a setup of each overload. See
  [repository overloads](repository-bulk-overloads.md).
- **`BsonMapper.ResolveCollectionName` is a property** (a field in 5.0.21). Source
  compiles unchanged; compiled callers fail with `MissingFieldException`.
- **`AesStream` constructors changed**: compiled callers must be rebuilt.
- **`Query.OrderBy` is a list of `QueryOrder`, and `Query.Order` is gone.** Replace
  `new Query { OrderBy = "$.Name", Order = Query.Descending }` with
  `new Query { OrderBy = { new QueryOrder("$.Name", Query.Descending) } }`, or call
  `query.OrderBy.Add(...)`. `Query.All("Name", Query.Descending)` still works.
- **`new EntityMapper(Type)`** is now `EntityMapper(Type, CancellationToken = default)`:
  source compiles, compiled callers must be rebuilt.
- **`BsonMapper.BuildAddEntityMapper(Type)` was removed.** Subclasses that override
  it no longer compile. A subclass compiled against 5.0.21 still loads, but nothing
  calls its override any more, so its customisation is silently lost. Customise
  members with `GetIdMember`, `ResolveMember` or `Entity<T>()` (all in 5.0.21), or
  with the `SerializeObject` / `DeserializeObject` overrides (new overridable
  members in v6; private in 5.0.21), instead.
- **Databases opened without their own mapper use `BsonMapper.Global` itself**, as
  in 5.0.21, so `Entity<T>()`, `RegisterType`, `ResolveCollectionName` and other
  settings apply whenever they are made, also after `new LiteDatabase(...)`. The v6
  prereleases copied Global at each open (litedb-org/LiteDB#2949): later settings
  were silently ignored, so a converter registered after the open did not run and
  the plain value was stored. Pass a mapper of its own to `new LiteDatabase(connection,
  mapper)` to keep the settings of one database apart. `BsonMapper.Clone()` and
  `CreateCloneInstance()`, which only prereleases had, are gone.
- **Mapping failures throw `LiteException` 221** (`MAPPING_ERROR`), which names the
  member. 5.0.21 threw `InvalidCastException`, `ArgumentException` and others.
  `mapper.ToDocument(...)` of an array or list throws it too; 5.0.21 returned null.
- **A `ulong` converted to a `BsonValue`** (`doc["n"] = 5UL`, `FindById(5UL)`) becomes
  an Int64 (a Double in 5.0.21). Raw documents of 5.0.21 with a `ulong` key or field
  above 2^53 hold the rounded Double and are not found by the exact value: use
  `(double)id`, or
  [rewrite them](migration-v6.md#large-ulong-values-in-raw-documents). Members of
  mapped classes are not affected.
- **A pragma value that the pragma cannot hold** is refused in every spelling. 5.0.21
  took a negative number as text and a fraction below 1 (`PRAGMA TIMEOUT = '-5'`,
  `PRAGMA TIMEOUT = 0.4`); after the first of these every call failed.
- **`Min` and `Max` of an empty collection** return null or the default instead of
  throwing.
- **Other exception types**: use after `Dispose` throws `LiteException` 137 instead
  of `ObjectDisposedException`, and a missing file opened read-only throws
  `LiteException` 101 instead of `FileNotFoundException`.
- **A read-only connection accepts `BeginTrans`, `Commit` and `Rollback` again**, as
  in 5.0.21, in every mode; the v6 prereleases threw `IOException` from `BeginTrans`.
  A write throws `IOException` when it is made and leaves the transaction open.
  5.0.21 accepted the write and failed at `Commit`.
- **New names can clash with yours.** A type of your own named like a new public
  type, such as `QueryOrder` or `MemoryProfile`, needs an alias (CS0104). Your own
  `BeginTransaction()` extension method on `ILiteDatabase` is hidden by the new
  method: rename it. The misspelled parameter `rigth` of `Collation.Compare` is now
  `right`.
- **LINQ on a `BsonDocument` collection or on `FileStorage` does not map your own
  objects.** `col.Find(x => owners.Contains(x["owner"]))` with captured `Person`
  objects throws `NotSupportedException`; 5.0.21 mapped them through reflection.
  Register a converter for the type, or convert the objects to `BsonDocument`
  before the query. BSON-native values, values with a registered converter and
  typed collections work as before. See [AOT](AOT.md).
- **Trimmed and Native AOT applications get new warnings** (IL2026, IL3050) from
  typed collections. 5.0.21 gave none, though it was no safer. See [AOT](AOT.md).
- **Typed dictionary keys are read and written with the invariant culture.** 5.0.21 wrote them with the current
  culture: a `Dictionary<double, T>` written under a culture with a decimal comma
  stored `"9,9"`, which v6 refuses: with `LiteException` 221 (`MAPPING_ERROR`) when
  the dictionary is a member of a mapped entity, and with the key converter's
  `ArgumentException` when the dictionary itself is deserialized. Before upgrading,
  rewrite such documents (read them as `BsonDocument` and rename the keys to the
  invariant spelling, for example `"9.9"`). `DateTimeOffset` keys are written in the
  round-trip format (`"2024-04-03T10:20:30.0000000+02:00"`). Earlier versions wrote
  them with the current culture, and 5.0.21 could not read them back into an entity;
  v6 reads such keys with the current culture, so read them once under the culture
  that wrote them and save. Saving writes the new spelling.
- **Id inference also accepts `<ReflectedType>Id`** (#2867). For `class Invoice : InvoiceBase`
  where `InvoiceBase` declares `InvoiceId`, 5.0.21 mapped `InvoiceId` as an ordinary field
  and stored a generated `_id`; v6 maps `InvoiceId` to `_id`, so documents 5.0.21
  wrote no longer read back (221), and lookups by id find nothing. If the class has no
  other id member, `mapper.Entity<Invoice>().Field(x => x.InvoiceId, "InvoiceId")`
  keeps the 5.0.21 mapping. If it has one, mark that one with `[BsonId]` or
  `Entity<T>().Id(...)`. Do this before you open such a file.
- **Constructor-bound members are not set again when equal.** After a mapped
  constructor runs (a `[BsonCtor]` constructor, or the parameterized constructor
  the mapper picks for a type without a parameterless one, such as a record), a
  member whose getter returns a value `Equals` to the stored one keeps the
  constructor's object (#2303). A type whose `Equals` compares only a key and
  whose constructor substitutes another object keeps that object, and re-saving
  persists it. Make `Equals` compare the full state, or have the
  constructor keep the argument.
- **The assembly keeps the strong name of 5.x** (public key token
  `4ee40123013c9f27`), and its assembly version is 6.0.0.0 in every 6.x release;
  the file version carries the full version. Signed .NET Framework applications can
  reference v6. A library compiled against 5.x runs with v6 through a
  [binding redirect](migration-v6.md#binding-redirect), except for calls to the
  changed members above. LiteDB's own dependencies need no redirect on .NET
  Framework 4.7.2 and later: the `netstandard2.0` build is compiled against the
  `System.Buffers.dll` that its package ships (4.0.3.0). .NET Core 2.0 has an older
  one and can no longer load LiteDB; .NET Core 2.1 can. The v6 prereleases before this change were unsigned:
  recompile what was built against one of them on .NET Framework.
- **Targets: `netstandard2.0`, `net8.0` and `net10.0`.** The `net45` and
  `netstandard1.3` assets are gone; .NET Framework applications need 4.6.2 or
  later (through `netstandard2.0`).

### JSON text is read strictly

`JsonSerializer.Deserialize(string)` reads a text that holds exactly one value. These
texts, which 5.0.21 read, are refused with `LiteException` 203 (`UNEXPECTED_TOKEN`):

- anything but whitespace and comments after the value: `{a:1};`, `{a:1} {b:2}`. 5.0.21
  ignored it, with whatever data it held;
- a backslash before a character that JSON does not escape, such as `"it\'s"` or `"\q"`.
  5.0.21 dropped both characters. A backslash before the quote that encloses the string is
  still read: `'it\'s'`;
- `\u` without four hexadecimal digits, which 5.0.21 read as some other character;
- a text that is one string without its closing quote: `'abc`.

The expression function `JSON()` returns null for such a text, as for any text it cannot
read. Several values can still be read from one reader: `new JsonReader(textReader)`
returns one after the other, and `JsonSerializer.Deserialize(TextReader)` returns the first
without looking at what follows. The rules for backslashes, `\u` and quotes hold there too.
## Filters on `Tags` and `Tags[*]` no longer change each other (#3192, #3199)

`$.Tags ALL > 1` tests a value that is no array itself; `$.Tags[*] ALL > 1` tests only array
items. Both had one text, `BsonExpression.Source`, and the first of the two to run decided the
result of both for the rest of the process. Now each keeps its own meaning. `Source` is unchanged.

- An existing index on a computed value of the first form, such as `COUNT(MAP($.Tags => @))` or
  LINQ `x => x.Items.Sum(i => i.Price)`, is no longer used, because its keys may belong to either
  form. Queries scan instead. Drop the index and create it again to use it. The same holds for an
  index on an expression that subtracts a negative number, `$.a - -1`; drop that one before a
  `Rebuild`, after which it cannot be ensured by name.
- Indexes on fields, on array items and on mapped or filtered items are still used, unless the
  part inside is itself of the first form, as in `FILTER($.Items => @.Tags ANY = 1)` or LINQ
  `x => x.Items.Select(i => i.Parts.Sum(p => p.Price))`. `ORDER BY` on such a sequence, or on
  `DISTINCT(MAP($.Items => @.Name))`, is refused until the index is dropped and created again. If the path of
  such an index, or of a computed value of the second form such as `COUNT(MAP($.Tags[*] => @))`, can
  be anything but an array, an earlier version may have stored keys of the other form. Run
  `Rebuild` once, or drop the index and create it again.
- If such an index is unique, writes and `Rebuild` can fail with a duplicate key until it is dropped.
- Ensuring a unique index on both forms under one name, or without a name, now fails for the
  second form when the first one was indexed first. Give the two indexes different names.
- The implicit conversion of an expression to `string`, `ToSQL`, `EXPLAIN` and the `expression` column of
  `$indexes` show the form that was written: `$.Tags ALL>1`, not `$.Tags[*] ALL>1`.
- A new index on a mapped or filtered path, `MAP($.Address => @.City)` or LINQ
  `x => x.Items.Select(i => i.Name)`, always covers documents in which the path is a single value, null
  or binary. One that an earlier version created may cover only arrays, and does so after `Rebuild`;
  `ANY` queries and `ORDER BY` still use it and leave out the other documents, so drop it and create it
  again if the path can be anything else, for example a list that is null.
- An earlier 6.0.0 prerelease reports `INDEX_ALREADY_EXIST` when it ensures an index that this
  version created from a text whose first and second form differ, such as `MAP($.Tags => @.Name)`, or
  with `- -1`, and its `Rebuild` can fail on the latter. If it writes to the file, it may give an index
  the keys of the other form; run `Rebuild` with this version afterwards (a unique index with colliding keys has to
  be dropped first). If it rebuilds the file, it
  turns such indexes into those of the second form; drop them and create them again.
