# Upgrading from LiteDB 5.x to v6

## For most apps

Most code written for 5.0.21 needs a recompile and nothing else: collections, LINQ,
SQL, the mapper, repositories and file storage keep their names and meaning, and
v6 opens a 5.0.21 file in place, also encrypted, read-only or from a stream.

**When you deploy**

1. Back up the database. The first writable open converts the file, and 5.x cannot
   read it afterwards. That includes a connection without `ReadOnly=true` that only reads.
2. Stop every process that still uses 5.x before the first v6 process opens the file.
   With Shared connections in several processes, let a writable one open it first: a
   long-running read-only one would otherwise
   [keep the others out](connection-string-parsing.md#read-only-files-from-5x).
3. Recompile every project of yours that references LiteDB. A NuGet package built
   against 5.x can still fail; see [compiled packages](#compiled-packages).
4. On .NET Framework, target 4.6.2 or later, best 4.7.2 or later. If you use a library
   built against 5.x, a web application also needs a [binding redirect](#binding-redirect).

**If your code does one of these**, make the edit. The list starts with what a
normal app is most likely to hit.

| Your code | What v6 does | Edit |
| --- | --- | --- |
| Commits many single writes | Each commit is slower, because v6 syncs it to disk by default | Use `InsertBulk`, or put related writes in one transaction. `durable commits=false` restores the 5.x behaviour, which can lose the last commits in a power failure. In Shared mode, then call `LiteDatabase.ReleaseIdle(filename)` before you copy or replace the files, also when you copy both `.db` and `-log` |
| Calls `BeginTrans`, `Commit`, `Rollback` | Works. The compiler warns (CS0618), which fails a build with `TreatWarningsAsErrors` | `<WarningsNotAsErrors>CS0618</WarningsNotAsErrors>`, or use [`BeginTransaction()`](transaction-handles.md) |
| Opens one file from two processes without `connection=shared` | The second open throws `IOException`; 5.0.21 could lose writes here. Two read-only processes may still share a file | Put `connection=shared` in every process |
| Copies the `.db` file while a Shared connection is open | The copy can be old or empty, without any error: new commits stay in `-log`. In 5.0.21 every Shared call ended with a checkpoint | Call `Checkpoint()` and check that `-log` is absent or empty, or copy both files in one file system snapshot, with no writer in between |
| Uses .NET Framework (or x86) and 64-bit .NET 8+ processes on one file with `connection=shared` | The second one is refused | Add `Shared One File=false` in the .NET 8+ processes |
| Deletes, moves or replaces the file right after closing a Shared connection | On Windows the file stays in use for up to 1 second. On Linux and macOS this works; only a database that was moved or renamed while *another* process had just closed it cannot be opened under its new name for up to 1 second | Call `LiteDatabase.ReleaseIdle(filename)` first, in the process that closed the file and with the name it used, or add `shared linger=0` there |
| Replaces or deletes the file while a Shared connection is still open (restores a backup on a running app, on Linux and macOS) | The open connection throws `IOException` ("was replaced, moved or deleted") instead of writing to the old file. 5.0.21 went on with the new one | Dispose every connection to the file first, call `LiteDatabase.ReleaseIdle(filename)`, then replace it. [Details](shared-mode-safety.md#replacing-the-file-of-an-open-connection) |
| Keeps the file on NFS, SMB, a mapped drive, a Docker Desktop share or WSL2 `/mnt/c` | The open is refused | Move it to a local disk, or add `Admission=unsafe-shared-storage` and keep a single writer |
| LINQ: `x.Name.StartsWith("bob", StringComparison.Ordinal)`, also `Equals`, `EndsWith` | The argument now counts, so this is case-sensitive. 5.0.21 ignored it | `StringComparison.OrdinalIgnoreCase`, or drop the argument |
| `EnsureIndex(x => x.Name, unique: true)` where a non-unique index exists | Throws code 135. 5.0.21 returned `false` and left the index non-unique | `col.DropIndex("Name")` first |
| Opens a second `LiteDatabase` on the file while the same thread has an open `BeginTrans` | Its writes and reads throw at once. 5.0.21 let them through, unsafely | Pass the first `LiteDatabase` to that code |
| LINQ: `x.N < 5` on a nullable member | Rows where `N` is null no longer match, as in C# | `x.N < 5 \|\| x.N == null` if you want them |
| LINQ range on an enum stored by name: `x.Level >= Level.Mid` | Throws `InvalidOperationException`. 5.0.21 compared the names as text and returned wrong rows | `x.Level == Level.Mid \|\| x.Level == Level.High`, or `levels.Contains(x.Level)` |
| LINQ on something the engine cannot compute: `(x.End - x.Start) < limit`, `x.Length.TotalHours > 2`, `x.Offset.Year == 2024`, `x.Address.Host == "a"` | Throws `NotSupportedException`. 5.0.21 compared with null and returned wrong rows | Compare the stored value: `x.Start > DateTime.Now.AddDays(-30)`, `x.Length > TimeSpan.FromHours(2)`, or filter in memory. [All cases](release-notes.md#linq-changes) |
| LINQ with text that cannot be parsed: `x.At > DateTime.Parse(text)`, also `int.Parse`, `Guid.Parse`, `Convert.ToInt32` | Throws `LiteException` when `text` is invalid or null. 5.0.21 compared with null: `>` returned every document, and `DeleteMany` deleted it | Check `text` first. `text == null \|\| x.At > DateTime.Parse(text)` works |
| LINQ outside UTC: a plain member against the date part of a UTC value, `x.At >= utcValue.Date` | Starts at midnight UTC. 5.0.21 used midnight of the local time zone, so other rows match near midnight. `x.At.Date >= utcValue.Date` is unchanged | `x.At >= DateTime.SpecifyKind(utcValue.Date, DateTimeKind.Local)` for the old rows |
| LINQ cast of a captured fraction: `x.Day < (int)span.TotalDays` | Cuts the fraction, as in C#. 5.0.21 rounded: 10.75 became 11 | None, or `(int)Math.Round(span.TotalDays)` before the query for the old rows |
| Compares a `decimal` member with a fractional `double`: `Find("Price = 31.6")`, `Query.EQ("Price", 31.6)`, `x.Price == (decimal)d`, `(double)x.Price == d` | No longer matches, and `>= 31.6` misses the boundary | `Query.EQ("Price", 31.6m)`, a `decimal` variable in LINQ, or `DECIMAL(31.6)` in SQL and string expressions |
| Raw documents with a `ulong` above 2^53, such as a Discord or Twitter ID: `doc["_id"] = 175928847299117063UL`, `col.FindById(id)`, `col.Count("user = @0", id)` | Documents that 5.0.21 wrote are no longer found: `FindById` returns null, `Update` returns `false`, `Upsert` inserts a second document. Classes with `ulong` members are not affected | `col.FindById((double)id)`, or [rewrite the keys once](#large-ulong-values-in-raw-documents) |
| `var q = col.Query().Select(x => x.Name); q = q.Limit(10);` | Does not compile (CS0266) | `ILiteQueryableResult<string> q = …` |
| `new Query { OrderBy = "$.Name", Order = Query.Descending }` | Does not compile | `new Query { OrderBy = { new QueryOrder("$.Name", Query.Descending) } }` |
| A class whose only id-like member is inherited and named after the class: `Invoice : InvoiceBase` with `InvoiceBase.InvoiceId` | v6 uses it as `_id`. Existing documents fail to read | `mapper.Entity<Invoice>().Field(x => x.InvoiceId, "InvoiceId")` keeps the 5.0.21 mapping |
| Reads a 5.0.21 file with `ReadOnly=true` and takes `FindOne(…)`, or `Find(…, skip, limit)`, without an order | Rows come in `_id` order until a writable open has converted the file, so other documents can be returned | Add an `OrderBy`, or [convert the file once](connection-string-parsing.md#read-only-files-from-5x): open it writable while nothing else has it open, and read something |
| Unit tests: a Moq setup of `ILiteRepository.Insert`, `Update` or `Upsert` with `IEnumerable<T>` | On .NET 8+, code that passes an array or a `List<T>` no longer reaches it | `CallBase = true`, or in a strict mock a setup of each overload; see [mocks](repository-bulk-overloads.md#mocks) |
| Implements `ILiteQueryable<T>` or `ILiteEngine`, or mocks `Select` | Does not compile | See [API changes](#api-mapper-and-package-changes-since-5021) |

**These need no edit**: settings applied to `BsonMapper.Global` after a database was
opened, `ReadOnly=true` on a file last written by 5.0.21, options left over from
LiteDB 4 such as `cache size=5000`, and classes that implement `ILiteRepository`.

The rest of this guide has the details, and what matters to Shared deployments,
unusual storage and tools that handle the files.

## Scope of this guide

This guide covers the Phase 1–5 v6 stack and its migration contract. Keep an
offline backup before the first writable v6 open: data/WAL conversion and index
migration can make files unreadable by 5.x. Returning to 5.x requires restoring
that backup, rather than opening the upgraded files with an old executable.
See [format compatibility](rules/compatibility.md) and
[index migration](release-notes.md#index-ordering-migration-format-v11).
The product decisions behind v6, who made them and what would reopen them, are
in the [v6 decision register](v6-decisions.md).

## Default durability and performance

`DurableCommits` defaults to `true`. A successful commit waits for a device
barrier covering its WAL and dependencies; group commit can cover several
writers with one barrier. This costs latency compared with 5.0.21's OS-cache
acknowledgement. Prefer batching related writes in one transaction. See
[group commit](group-commit.md) and its
[durability tests](../LiteDB.Tests/Internals/GroupCommit_Tests.cs).

Historical measurements below are **milliseconds for 5,000 single-document
auto-commit inserts**, medians from the Phase 1 `02c862730` hosted
[benchmark run 42381473312](https://github.com/litedb-org/LiteDB/actions/runs/42381473312).
They describe those runners/revision, not a final-v6 guarantee. The log's
`dev-default` means durable; `dev-os-cache` means `DurableCommits=false`.

| OS/runtime | 5.0.21 | v6 durable default | v6 OS-cache opt-out |
| --- | ---: | ---: | ---: |
| Linux .NET 8 | 493.84 | 2257.09 | 733.18 |
| Linux .NET 10 | 396.13 | 2480.70 | 1855.93 |
| Windows .NET 8 | 859.56 | 28452.62 | 4887.09 |
| Windows .NET 10 | 756.83 | 27768.60 | 4223.06 |
| macOS .NET 8 | 566.36 | 5019.52 | 667.06 |
| macOS .NET 10 | 472.01 | 3748.02 | 653.33 |

Hosted spread was substantial (especially macOS); the run failed the Linux
.NET 10 bulk gate at 1.158× against 1.10×, with observed bounds 0.982–1.239×.
The [Phase 1 report](https://github.com/litedb-org/LiteDB/pull/3131) and
[benchmark methodology](../tools/Ab5021Benchmarks/README.md) explain the scope.
Single insert versus 5.0.21 is report-only, including with durability disabled:
crash-recoverable checkpoints still have a cost. This is not a passed overall
v5 performance gate; the bulk gap remains [issue 3145](https://github.com/litedb-org/LiteDB/issues/3145).

To choose the earlier, weaker contract, set `durable commits=false` in the
connection string or `DurableCommits = false` on `ConnectionString` or
`EngineSettings`. Commits then reach the OS cache and can survive process death,
but are not guaranteed to survive power loss. Unsupported device sync also
uses the documented weaker contract (`$database.durableLogFlush=false`);
actual I/O failures stop the engine. Encrypted WAL preambles require successful
sync and have no unsupported-sync fallback. See
[durability opt-out and diagnostics](connection-string-parsing.md#opting-out-of-durable-commits-2818),
[device-sync behavior](release-notes.md#durable-commits-2818) and
[downgrade tests](../LiteDB.Tests/Internals/GroupCommitUnsupported_Tests.cs).

Background checkpointing is **off** ([3143](https://github.com/litedb-org/LiteDB/issues/3143));
checkpoint protocol option B is deferred ([3134](https://github.com/litedb-org/LiteDB/issues/3134)).
Neither decision disables ordinary automatic or explicit checkpoints.
See [checkpoint publication](header-publication.md).

Checkpoints use four device syncs by default. `Checkpoint Syncs=2` and
`Checkpoint Syncs=1` are **experimental** (D-03): they also need
`Checkpoint Syncs Experimental=true`, and are refused with an `ArgumentException`
that names that key without it. Mode 2 keeps the power-loss safety of 4 but is
weaker against media damage; mode 1 survives only a process crash. See
[checkpoint modes](checkpoint-modes.md).

### Threat model

v6 recovers from crashes, power loss and torn writes on storage that honours its
syncs, and detects damaged page and WAL bytes through their checksums. It does
**not** defend against an operator or attacker who substitutes or splices files:
a data file paired with another database's WAL or header journal, pages copied
between databases, or a file restored next to a WAL that belongs to a later
state. Data pages and WAL frames carry no database identity, so such a mix can
pass every checksum (D-07). A WAL of another generation is the exception: it is
compared with the data file, and the open is refused while it holds commits that
the data file does not have (D-44). Keep the data file, its `-log` and its journal
together, and replace them only as a set while no process has the database open.
A real page and WAL identity needs a format change and is planned for v7
([3154](https://github.com/litedb-org/LiteDB/issues/3154)); see
[page and WAL checksums](page-and-wal-checksums.md#threat-model).

## Direct connections share a process host

Compatible file-backed Direct connections to one physical database share a live
storage engine per loaded LiteDB assembly. Each facade owns its transactions;
ordinary peer calls do not join another facade's transaction. Settings must be
compatible, pragmas affect the shared host, and mapper state stays facade-local.
Native admission excludes incompatible Direct/Shared participants. Hard links
and aliases with separate WALs are refused; symlinks canonicalize. Memory,
temporary databases and custom streams retain their separate storage path.
See [Direct process host](direct-process-host.md) and
[host tests](../LiteDB.Tests/Engine/DirectProcessHost_Tests.cs).

Several processes can open the same database read-only in Direct mode at once,
as in 5.0.21. A read-only Direct process is still refused while a writable
Direct or a Shared process has the file open, and refuses both (D-24).

Native admission runs on every local file system: any local drive on Windows
(NTFS, ReFS, FAT32, exFAT), every local macOS volume (APFS, HFS+, exFAT, FAT),
and on Linux ext2/3/4, XFS, btrfs, tmpfs, overlayfs, ZFS and any file system on
a local block device (exFAT, vfat, f2fs, ntfs3 and others).

**Breaking change on macOS FAT and exFAT drives: one writer per folder** (D-33,
owner decision 2026-12-22). macOS does not give files on FAT (`msdos`) and exFAT
volumes a stable ID, so admission there is per directory. While one process
writes a database in a folder on such a drive (Direct or Shared), another process
cannot open any database of that folder, except as a Shared peer of the same
database. The refusal says why:

```
Database admission refused: another process holds incompatible Direct/Shared access. macOS FAT/exFAT: one writer per folder; another process has a database in this directory open.
```

Read-only Direct processes still coexist (D-24), and one process can write several
databases of a folder. A Shared database must be the only open database of its
folder. In the same process, opening another database of that folder is refused with
`Database admission refused: macOS FAT/exFAT: one writer per folder: this process has another database of this directory open in Shared mode.`
To let two processes write at once, put their databases in different folders. Moving
an open database into another directory is unsupported on these drives. Linux and
Windows FAT and exFAT are not affected. See
[storage support](storage-support.md#macos-fat-and-exfat-one-writer-per-folder).

### Network and virtual storage

**Breaking change against 5.0.21: network and virtual storage is refused by
default** (D-23, owner decision 2026-12-21). NFS, SMB/CIFS, Windows UNC paths and
mapped network drives, macOS network volumes, FUSE mounts (sshfs, bindfs,
rclone, Docker Desktop's file sharing; not `fuseblk` drives such as `ntfs-3g`,
which are local), 9p (WSL2 `/mnt/c`, QEMU), virtiofs
and file systems of unknown locality refuse Direct, Shared and coordinated
opens with a message that names the storage class, the file system and the
opt-in. LiteDB cannot keep a second writer out there: locks need not reach other
clients, VMs or mount views. To keep the 5.0.21 behaviour, add
`Admission=unsafe-shared-storage` to the connection string
(`EngineSettings.Admission = AdmissionMode.UnsafeSharedStorage`). The file then
opens without native admission. Direct connections of one process that use the
same path still share one engine, and Direct and Shared connections of one process
still refuse each other, but nothing stops another process, host or VM
from writing the same file, so keep one writer. A warning is written once per
file with `Trace.TraceWarning` and as event 1 of the `LiteDB.Admission` event
source ([where it appears](storage-support.md#the-opt-in)). Shared one-file and
checkpoint modes 2 and 1 stay refused there. 32-bit ARM Linux (Raspberry Pi
OS, Alpine armv7) gets native admission like x64 and ARM64. Platforms without
native lock support (x86 Linux, FreeBSD and other Unixes) are not refused; they open local
files without native admission and report it the same way. `$database` reports
`nativeAdmission` (`on`, `off` or `none`) and the reason in
`nativeAdmissionOff`. See [storage support](storage-support.md).

Common setups that v6 refuses by default. Each opens as in 5.0.21 with
`Admission=unsafe-shared-storage` in the connection string (or
`EngineSettings.Admission = AdmissionMode.UnsafeSharedStorage`); the better fix
is a local disk for the database:

| Setup | Storage | Opt-in, or the local alternative |
|---|---|---|
| Azure App Service (Linux, and Windows `D:\home`) with the database under `/home` | SMB share (Azure Files) | Opt in with a single writer ([what that takes](#azure-app-service)), or host the app where it gets a disk of its own, such as a VM or Kubernetes with Azure Disk. App Service has no local disk that keeps data: `/tmp` and `D:\local` are emptied |
| AWS EFS volumes (EC2, ECS, EKS, Lambda) | NFS v4 | Opt in with a single writer, or use an EBS volume that outlives the instance, task or pod. Instance storage and the disk of a container or a Lambda function (`/tmp`) are lost with it: caches only. A Lambda function cannot attach EBS, and runs several copies at once |
| Azure Files and GCP Filestore volumes, and other NFS or SMB persistent volumes in Kubernetes | SMB or NFS | Opt in, or use a block-storage volume (Azure Disk, Persistent Disk, EBS) |
| Rootless Podman on `fuse-overlayfs`, with the database inside the container's own file system | FUSE | Opt in, or put the database on a volume (a host directory or a named volume) |
| WSL2 with the database under `/mnt/c` (or any Windows drive) | 9p | Opt in, or keep the database in the WSL file system (`~`) |
| Docker Desktop (macOS, Windows) bind mounts of host directories | virtiofs, gRPC FUSE or 9p | Opt in, or use a named volume |

#### Azure App Service

`/tmp` on Linux and `D:\local` (`%SystemDrive%\local`) on Windows are temporary. App
Service empties them when the app restarts or moves to another machine, and each
instance has its own. Put only a database there that you can lose, such as a cache
or an index that the app can build again.

A database with real data stays under `/home` (`D:\home`), opened with
`Admission=unsafe-shared-storage`, as 5.0.21 opened it. No lock keeps a second
process out there, and two processes that write at the same time can destroy the
file. So make sure that there is one:

- Run one instance: no scale-out, no autoscale.
- Give every deployment slot its own database file.
- A restart, a deployment or a move can start the new process before the old one
  has ended. Stop the app before you deploy, and set the app setting
  `WEBSITE_DISABLE_OVERLAPPED_RECYCLING=1`. App Service can still move the app to
  another machine on its own, which that setting does not cover, so this risk never
  goes away entirely.
- Back up the file regularly, while the app is stopped.

If you cannot accept that risk, use a host with its own disk, or a database server.

Dispose every facade deterministically. Disposing one does not close its peers;
the final release closes storage. Readers do not keep a Direct host alive after
all facades close. Manual checkpoint/rebuild requires one facade, so close peer
facades first. A fatal engine failure affects all attached facades: release them
and reopen for recovery. See [host lifetime and maintenance](direct-process-host.md#settings-and-maintenance).

On Linux and macOS a `.litedb-admission/` directory now appears beside the
database after it is created, explicitly checkpointed or rebuilt, or opened in
Shared mode. It holds one empty `path-<sha1>.lock` per distinct database path
(the cross-process fence for creation and replacement, which also excludes
Native AOT processes) and, on macOS, the admission lock files. LiteDB never
deletes them: deleting a lock file while another process opens it would split
the lock. Applications that create many short-lived databases in one
directory (per-tenant files, test fixtures) accumulate one file per name; a
non-recursive delete of such a directory must remove `.litedb-admission/` too,
and the directory itself can be deleted once no process uses any database in
it. It is created with the database directory's permissions (on Linux,
including a POSIX access ACL; share a directory through a default ACL, which
the kernel inherits); an account that shares the directory needs write access
to `.litedb-admission/` as well, for example when an older build created it
with a narrower umask. On Linux a process that cannot write the database
directory keeps working with an existing database (including an explicit
checkpoint) without creating `.litedb-admission/`. On macOS a writable open
takes its admission lock file there, so the directory must exist or be
creatable: create `.litedb-admission/` once with the database directory's
permissions, or grant write access to the directory. See
[Direct process host](direct-process-host.md).

## Shared coordination, platforms and fallback

File-backed Shared connections default to ABI-2 coordination in
`<canonical-database>-shm` on qualified .NET 8+ Linux x64/ARM64, Windows x64 and
macOS ARM64/x64. This is a coordination format, separate from the data/WAL
formats. Qualified default opens no longer create the legacy `-readers` or
`-shared-*` families. x86/.NET Framework and other unqualified targets use
legacy coordination. Native-admitted volumes outside the mapped allowlist,
including tmpfs/overlay, also fall back to legacy. Network, virtual and
unknown storage refuses Shared opens unless `Admission=unsafe-shared-storage`
opts in (D-23, D-26); with it, and on platforms without native lock support,
Shared uses legacy coordination without native admission, and an explicit
`Shared One File=true` is refused there. Streams/memory/temp retain legacy behavior.
See [default policy](shared-one-file-prototype.md),
[platform/default tests](../LiteDB.Tests/Engine/SharedOneFileDefault_Tests.cs) and
[qualification report](https://github.com/litedb-org/LiteDB/pull/3146).

Use `Shared One File=false` or `EngineSettings.SharedOneFile=false` for the v6
legacy opt-out. Explicit `true` requires a qualified target, volume and physical
file; it refuses unsupported requests rather than silently falling back.
Legacy coordination remains frozen in v6 and is scheduled for removal in v7.
All participants must select the same family and canonical identity. ABI-2
facades must match the settings listed in the
[Shared contract](shared-one-file-prototype.md); automatic default selection
allows read-only/writable facades to coexist, whereas explicit ABI-2 opt-in
retains strict ReadOnly matching. See
[default availability guards](../LiteDB.Tests/Engine/SharedOneFileDefaultAvailability_Tests.cs).

### Offline upgrade procedure

1. Stop **every** application, service, worker and tool using the database,
   including idle facades and outstanding readers. Replace all old executables
   before reopening. Concurrent mixed old/new deployments are unsupported;
   older binaries may not implement native admission. On Linux and macOS a
   5.0.21 Shared process and a v6 Shared process use different named mutexes and
   do not exclude each other at all: running them together can lose acknowledged
   commits without any error. See
   [offline transition](shared-one-file-prototype.md#offline-coordination-transition).
2. Preserve an offline backup of the data file and its matching WAL. A checkpoint
   can leave a nonempty WAL while readers exist; a data-only backup requires
   writer/checkpoint exclusion and a verified empty WAL. Otherwise capture the
   pair in one filesystem snapshot. Never copy the two live files independently.
   See [backup rules](release-notes.md#snapshot-aware-checkpoints-format-v13).
3. Check target/runtime/volume qualification and agree on default versus legacy
   opt-out across all participants. Provide directory permissions and space for
   coordination, WAL and index migration. See
   [Shared policy](shared-one-file-prototype.md) and
   [index migration budget](release-notes.md#index-ordering-migration-format-v11).
4. Open once writable with v6 and the selected Shared settings. Default mapped
   admission automatically validates and retires recognised ABI-1 remnants under
   exclusive native admission and exclusive DMS (the mapped liveness lock).
   Retirement never writes data/WAL and never forces a rebuild. Normal storage
   recovery and index conversion follow. See
   [retirement implementation](../LiteDB/Client/Shared/SharedCoordinationFilesOfflineUpgrade.cs).
5. If admission fails, close remaining participants or correct the reported
   permissions/I/O problem, then retry. Each retirement deletion is independently
   retryable, including after another interrupted retry. Unknown names, formats,
   capabilities or symbolic links are preserved and refused: investigate them,
   never force-delete sidecars to bypass admission. See
   [offline upgrade tests](../LiteDB.Tests/Internals/SharedOfflineUpgrade_Tests.cs).
6. Verify application documents and indexed lookups, close, then reopen with all
   v6 participants using the same protocol/settings. Keep the original backup
   for rollback. Sequential reuse by native-admission-aware legacy clients is
   supported after all mapped clients close (subject to data-format compatibility);
   the next mapped open repeats remnant retirement. This does not permit a
   concurrent mixed-version rollout. See [offline transition](shared-one-file-prototype.md#offline-coordination-transition).

A default read-only open with legacy remnants stays on protected legacy access
without retiring them; close it before the writable mapped transition. Explicit
ABI-2 read-only selection refuses retirement. Rebuild/mapped maintenance needs
the **only participant**: close other processes, idle facades and query results.
Refusals include `IOException`, `PlatformNotSupportedException` and
`InvalidOperationException`; many have no LiteDB numeric code. The table below
distinguishes these from coded storage/transaction errors. See
[Shared contract](shared-one-file-prototype.md) and
[maintenance guards](../LiteDB/Client/Shared/SharedMemoryMaintenance.cs).

## Migrate to transaction handles

Legacy `BeginTrans`, database `Commit` and database `Rollback` remain callable
but are obsolete (CS0618). Replace the boolean begin with `using var transaction
= db.BeginTransaction()`, obtain **every** transactional collection/query from
that handle, and complete the handle itself. Ordinary database collections stay
independent. `ILiteDatabase` providers need the optional
`ILiteTransactionProvider` capability; unsupported providers refuse before
starting work. See [API and migration details](transaction-handles.md).

Each C# block in this guide is a complete program compiled with warnings as
errors and executed by the [Phase 4 compatibility runner](../scripts/test-transaction-handle-compatibility.py).
This example commits on another thread only after the preceding call returns;
thread handoff is sequential, not concurrent use.

```csharp
using System;
using System.Threading;
using LiteDB;

using var db = new LiteDatabase(":memory:");
using (var transaction = db.BeginTransaction())
{
    var rows = transaction.GetCollection("orders");
    rows.Insert(new BsonDocument { ["_id"] = 1, ["status"] = "paid" });
    Exception failure = null;
    var worker = new Thread(() =>
    {
        try { transaction.Commit(); }
        catch (Exception error) { failure = error; }
    });
    worker.Start();
    worker.Join();
    if (failure != null) throw failure;
    if (transaction.State != LiteTransactionState.Committed) throw new Exception("Commit failed");
}
using (var transaction = db.BeginTransaction())
    transaction.GetCollection("orders").Insert(new BsonDocument { ["_id"] = 2 });
if (db.GetCollection("orders").Count() != 1) throw new Exception("Dispose must roll back");
Console.WriteLine("PASS documentation examples");
```

Dispose active handles to roll back; dispose bound readers before commit.
Overlapping/reentrant calls are rejected, except reading the handle's own query as the
input of its write, and completed bound objects cannot be reused. Dropping a reference or ending the creator thread does not release an
active handle retained by a live database. There is no inactivity auto-rollback,
async API or ambient flow. SQL, file storage, drop/rename, maintenance and pragma
mutation are outside the handle API. See
[lifetime](transaction-handles/lifetime.md) and
[binding tests](../LiteDB.Tests/Engine/TransactionHandleBinding_Tests.cs).

**Q1: throw 141.** A peer `BeginTransaction()` behind this thread's legacy
transaction throws `SAME_THREAD_TRANSACTION` immediately. Same-thread conflicting
legacy-owner operations always refuse; there is no wait opt-in. Complete legacy
work on its owning thread first. Two independent handles instead use cooperative
waits and can time out (120); do not wait for yourself without another thread
able to complete the holder. See [rules and executable Q1 example](transaction-handles.md).

**Q2: reserve the writer.** A Shared handle reserves writer ownership throughout
its active lifetime, even if it only reads. Every ordinary call on the file waits
meanwhile, reads included, up to `Timeout`/`TIMEOUT` and then fails with 120. Look for
`db` calls left behind in a migrated block: in Shared mode `db.GetCollection(...)` on the
handle's own thread waits for that handle, 60 seconds by default. Keep handles short. The following program checks timeout
and peer progress after rollback; its temporary directory is application-owned.
See [Shared tenure tests](../LiteDB.Tests/Internals/TransactionHandleSharedTenure_Tests.cs).

```csharp
using System;
using System.IO;
using LiteDB;

var directory = Path.Combine(Path.GetTempPath(), "litedb-migration-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var connection = new ConnectionString
    {
        Filename = Path.Combine(directory, "shared.db"),
        Connection = ConnectionType.Shared
    };
    using var db = new LiteDatabase(connection);
    using var peer = new LiteDatabase(connection);
    peer.Timeout = TimeSpan.FromSeconds(1);
    using (var transaction = db.BeginTransaction())
    {
        _ = transaction.GetCollection("orders").Count();
        try
        {
            using var blocked = peer.BeginTransaction();
            throw new Exception("Expected timeout behind read-only work");
        }
        catch (LiteException error) when (error.ErrorCode == LiteException.LOCK_TIMEOUT) { }
        transaction.Rollback();
    }
    using (var next = peer.BeginTransaction()) next.Commit();
    Console.WriteLine("PASS documentation examples");
}
finally
{
    Directory.Delete(directory, true);
}
```

### Commit uncertainty

With durability enabled and supported, returned `Commit()` acknowledges the full
transaction. A crash after durable WAL confirmation but before return can still
recover it committed. `State == Indeterminate` after a failure means establish
the outcome by recovery/readback before retrying; use an application operation
identifier to avoid duplicates. State can also be Indeterminate while Commit is
in flight: it does not permit reuse. A dead process cannot report a state.
Unacknowledged work at the confirmation/barrier boundary can recover completely
present or absent; it must never recover partially. Process death preserves OS
cache and is distinct from power loss. See [commit contract](transaction-handles.md)
and [commit-cut tests](../LiteDB.Tests/Internals/TransactionHandleReviewSafety_Tests.cs).

## Breaking changes and fixes

| Change | Application fix | Evidence/details |
| --- | --- | --- |
| Durable default increases commit latency | Batch writes; choose `DurableCommits=false` only with its weaker guarantee | [Durability](#default-durability-and-performance) |
| Group commit (unencrypted file-backed Direct engines and one-file Shared writers on .NET 8+): concurrent durable commits share one device sync; readers see a commit only after its sync, and a write call (also a no-op count or an existing index) returns only after the commits it depends on are durable | Nothing, unless code expected to read another thread's commit before that thread's `Commit` returned | [Group commit](group-commit.md) |
| Shared protocol/participant lifetime changes | Stop/upgrade all executables offline, align family/settings; close every participant for maintenance | [Shared migration](#offline-upgrade-procedure) |
| One-file Shared connections linger after the last `Dispose` (`shared linger`, default 1000 ms): the process keeps its participant, its open files and one parked connection, so per-request open/dispose stays fast | Before deleting, moving or replacing the files call `LiteDatabase.ReleaseIdle(filename)` or `ReleaseAllIdle()`, required on Windows where the open files refuse `File.Delete` for up to the interval, and on every platform in another process that lingers on a file you move or rename (its new name is refused for up to that interval); check that `-log` is absent or empty before copying `.db` alone; in mixed deployments (a .NET Framework, netstandard2.0 or 32-bit process next to 64-bit .NET 8+ processes) set `Shared One File=false` in the .NET 8+ processes: the two kinds of process use different coordination files and refuse each other otherwise, also with `shared linger=0`; `shared linger=0` restores synchronous close. The key `shared linger checkpoint` is reserved | [Release notes](release-notes.md#shared-linger-on-by-default-v6-migration-note), [linger](shared-one-file-linger.md) |
| An open Shared connection does not follow a database file that was replaced, moved or deleted; 5.0.21 did, because it opened the file for every operation. The default (one-file) connection writes nothing more to the old file: a commit throws `IOException`, and so does every later call until all connections to the file are closed. Reads can return the old data for up to the `shared linger` interval (1 second by default) before they throw. A connection with `Shared One File=false` follows the new file, as before, but only once the `-log` of the old file is gone or holds no commits. In every mode the process that still has the old file open cannot open the new one beside it | Dispose every connection and call `LiteDatabase.ReleaseIdle(filename)` before you replace or delete the file, and remove or replace its `-log` with it | [Replacing the file](shared-mode-safety.md#replacing-the-file-of-an-open-connection), [tests](../LiteDB.Tests/Engine/SharedReplacedFile_Tests.cs) |
| `DurableCommits=false` one-file Shared writers linger next to their synced WAL (Q2, owner decision 2026-12-17): With `DurableCommits=false`, the last writer's changes reach the `.db` file when the lingering participant is released (interval, process exit, another process's commit or exclusive need, or `LiteDatabase.ReleaseIdle`). Call `ReleaseIdle(file)` before copying, moving or deleting the `.db` file, also when `.db` and `-log` are copied together: a release between the two copies moves the commits from `-log` into `.db`, and the pair then misses them. Before restoring or overwriting the `.db` file in place, call `ReleaseIdle(file)` too: the `-log` of a lingering non-durable writer holds commits that are not in `.db` yet, and the next open would replay them over a restore of the same WAL generation. After a killed holder `ReleaseIdle` cannot help: open the database once and call `Checkpoint()` before restoring. The release completes `.db` when this process is then the last one attached and `CHECKPOINT` is above 0. Otherwise the WAL stays, synced, for whoever completes it next: another process still attached (a writable one completes the file when it leaves; after a read-only one the next opener replays the WAL), files that no longer match the stamp (foreign: storage is not touched), the main mutex not available within 2 s, an exclusive requester elsewhere (it opens the files itself and replays the WAL), or a killed holder (the next opener replays the WAL). Durable connections are unchanged | Call `ReleaseIdle(file)` before copying, moving, replacing or deleting the files; nothing is lost if the process is killed (the next opener replays the synced WAL) | [Linger, opted-out connections](shared-one-file-linger.md#opted-out-connections-q1-and-q2-owner-decision-2026-12-17) |
| `LiteDatabase.Dispose` waits up to 10 s for transaction handle calls still executing on other threads (a lazy input or custom stream that blocks); past the bound it returns, raises `DisposeHandleCallOverdue` (event 5, every connection type) and the handle's rollback and the engine release finish on a background thread when the call returns | Do not block in callbacks of handle calls; watch event 5; until the call returns the files stay open and an exclusive open is refused | [Handle lifetime](transaction-handles/lifetime.md), [events](release-notes.md#litedbshared-diagnostic-events) |
| Last Shared `Dispose` of a process waits (up to 10 s) for the final close; past the bound it returns and raises `DisposeCloseOverdue` (event 3). A call blocked on the writer when its connection is disposed throws `ObjectDisposedException`. With linger on (default) `Dispose` parks the participant and the final close runs at its release | Treat `ObjectDisposedException` from calls racing `Dispose` as expected; call `ReleaseIdle(filename)` (or set `shared linger=0`) before relying on closed files; watch event 3 | [Release notes](release-notes.md#shared-dispose-waits-for-the-final-close-v6-migration-note), [guarantees](shared-one-file-ownership.md#what-dispose-guarantees) |
| Different v6 pre-release builds refuse to share a one-file Shared database (the message names the older or newer build); a map left by another build is reset by its first opener when no process uses it | Run one LiteDB version in every process | [Release notes](release-notes.md#shared-dispose-waits-for-the-final-close-v6-migration-note) |
| Direct facades share storage and enforce settings. A second connection of the process whose options differ from the first throws `InvalidOperationException`, which names the option. Not compared, because they only act while a file is opened, created or converted: `upgrade`, `initial size`, `auto-rebuild`, the index migration limit; in Shared mode also `readonly`. Another password throws `LiteException` 217 (216 for a file without one), as a first connection does | Align the other options, in Direct mode also `readonly`; finish owner transactions before peer use; close peer facades for maintenance | [Direct host](direct-process-host.md) |
| A failed `Rebuild` (for example on a full disk) leaves the database open: the same `LiteDatabase` works on the original. In 5.0.21 later calls in Direct mode threw 137 or `ObjectDisposedException` | None. If `Data["LiteDB.Rebuild.LiveState"]` of the exception is `replacement-published`, the finished replacement stayed live: open it with the new password and collation from then on (unless its marker file is still there, see the link). If a one-file Shared open first has to recover the database, it restores the original with the old ones | [Rebuild recovery](rebuild-recovery.md#the-connection-after-a-failed-rebuild) |
| Direct: `Rebuild` throws an `IOException` when the open file was moved, deleted or replaced (without native admission only when none is there). 5.0.21 rebuilt whatever file was at the path | Close the database before you move or replace its file | [Rebuild recovery](rebuild-recovery.md#the-connection-after-a-failed-rebuild) |
| Two processes cannot open one file in Direct mode, unless both are read-only, and Direct and Shared exclude each other. 5.0.21 allowed it and could lose writes. Direct and Shared exclude each other across processes through native admission on every local file system, including exFAT, FAT, ZFS and f2fs; read-only Direct processes coexist (D-24). 32-bit ARM Linux (glibc 2.28 or later, musl) has native admission too. On platforms without native lock support (x86 Linux, FreeBSD and other Unixes, glibc before 2.28 on 32-bit ARM) local files open without native admission and warn once per file (D-27) **Breaking on macOS FAT/exFAT drives:** one writer per folder (D-33), refused with "macOS FAT/exFAT: one writer per folder". | Put `connection=shared` in every process that opens the file, also in viewers and in a new instance that starts before the old one stops; check `$database.nativeAdmission` | [Direct section](#direct-connections-share-a-process-host), [Direct host](direct-process-host.md), [storage support](storage-support.md) |
| **Breaking:** network and virtual storage (NFS, SMB/CIFS, UNC paths and mapped network drives, macOS network volumes, FUSE including sshfs and Docker Desktop shares, 9p such as WSL2 `/mnt/c`, virtiofs) and storage of unknown locality refuse Direct, Shared and coordinated opens by default (D-23, D-25, D-26). 5.0.21 opened them | Move the database to a local disk; or add `Admission=unsafe-shared-storage` (`EngineSettings.Admission = AdmissionMode.UnsafeSharedStorage`) to open as 5.0.21 did, without cross-process locking: keep one writer, and watch the warning (`Trace.TraceWarning`, event 1 of `LiteDB.Admission`). Shared one-file and checkpoint modes 2 and 1 stay refused there | [Hosted setups](#network-and-virtual-storage), [storage support](storage-support.md), [release notes](release-notes.md#network-and-virtual-storage-is-refused-by-default-v6-migration-note) |
| A Shared call waits at most `Timeout` (`TIMEOUT` pragma, 60 seconds by default) for the other connections, then throws 120 (`LOCK_TIMEOUT`) and has done nothing. 5.0.21 waited for the holder without a limit, so a write behind a long transaction or import succeeded late instead of failing | Raise `db.Timeout` above your longest transaction, or catch 120 and repeat the call | [Release notes](release-notes.md#shared-calls-wait-at-most-timeout-v6-migration-note) |
| Conflicting same-thread legacy work throws 141; removed `WaitForSameThreadTransaction` option | Remove the option and finish legacy work first, or migrate to handles | [Parser/ownership contract](connection-string-parsing.md#same-thread-transaction-writes) |
| Legacy API CS0618 warnings | Use handles; temporary bridge: `<WarningsNotAsErrors>CS0618</WarningsNotAsErrors>` | [Handle migration](transaction-handles.md) |
| A query result created through a transaction handle belongs to the handle: collection and finalizers never release it. While it is open (also when the code dropped its last reference) the handle's `Commit` throws `InvalidOperationException` ("Close transaction-bound readers before committing.") before any change, and the handle stays active | Dispose every handle-bound reader before `Commit`; `Rollback` or `Dispose` of the handle releases abandoned ones | [Handle lifetime](transaction-handles/lifetime.md), [tests](../LiteDB.Tests/Internals/TransactionHandleAbandonedResult_Tests.cs) |
| A read through another connection on the thread that owns a legacy explicit transaction throws `InvalidOperationException` at once, in Direct and in Shared mode and on every target framework. In Shared mode on .NET 8+ it still works on a snapshot that connection already holds. 5.0.21 let the read through | Complete the transaction first, or read through the owning connection | [Same-thread work](shared-mode-safety.md#connection-identity-and-lifetime) |
| Pre-existing `ILiteEngine.EnsureVectorIndex` ABI break for 5.0.21-compiled implementers | Recompile implementers/decorators and implement/forward the vector member; unchanged client callers are a separate tested case | [ABI limitation](release-notes.md#known-pre-existing-custom-engine-abi-break) |
| Automatic checksums/index-order migration makes upgraded files unreadable by older engines | Back up before writable open; restore backup for old-version rollback | [Formats](rules/compatibility.md) |
| A read-only open of a file last written by 5.x leaves it unchanged and answers queries with full scans instead of its indexes. Results and `ORDER BY` are correct; rows of a query without `ORDER BY` come in `_id` order, not in the order of the index 5.0.21 used | Nothing. Open the file writable once to get indexed lookups back, for example before you ship a prebuilt database. Do it while nothing else has the file open, and read something: a two-file Shared connection converts it on its first read or write, the others when they open. Next to a read-only Shared connection of the same process a writable one can read the file as it is, through what a small read on that connection has left; its first write converts it. One large result on the writable connection uses that up. Then, until the read-only one makes a small read again, it has to open the file itself, which converts it too, and is refused with 120 while another process has the file open. `legacy index scan=false` refuses such files instead | [Read-only opens](connection-string-parsing.md#read-only-files-from-5x) |
| Exact numeric equality and corrected index ordering | Use one numeric type per field; compare decimal fields with decimal parameters, and resolve unique collisions before migration | [Numeric comparison](release-notes.md#breaking-change-exact-numeric-comparison) |
| LINQ: a cast between `decimal` and `double` compares exactly too: `(double)x.Price == d` and `x.Price == (decimal)d` no longer match a stored `31.6m` for `d = 31.6` | Use a `decimal` variable: `x.Price == 31.6m`. In SQL and string expressions: `Price = DECIMAL(31.6)` | [Numeric comparison](release-notes.md#breaking-change-exact-numeric-comparison) |
| LINQ range operators on an enum stored by name throw `InvalidOperationException`; 5.0.21 compared the names as text and returned wrong rows | List the values: `x.Level == Level.Mid \|\| x.Level == Level.High`, or `levels.Contains(x.Level)`. `BsonMapper.EnumAsInteger` makes ranges work for data stored that way from the start | [Release notes](release-notes.md#linq-changes) |
| LINQ throws `NotSupportedException` for a member, operator or conversion that the engine cannot compute, also in `Select`, `OrderBy` and `EnsureIndex`; 5.0.21 got null for it, which sorts below every value, so `<` matched every row | Compare the stored value itself, or filter in memory. `mapper.RegisterType<T>` with your own stored form keeps members and operators of `T` available | [Release notes](release-notes.md#linq-changes), [tests](../LiteDB.Tests/Mapper/LinqUnsupported_Tests.cs) |
| LINQ throws `LiteException` (`INVALID_FORMAT`) when a parser gets invalid or null text that does not come from the document: `Parse` of `DateTime`, `Guid`, `int`, `long`, `double` and `decimal`, `new Guid(text)`, `new ObjectId(text)`, `Convert.ToInt32` and its siblings, `Convert.FromBase64String`; 5.0.21 used null. The database still parses, with its own culture. Text of the document (`int.Parse(x.Text)`) gives null for that document, as before | Check the text before the query | [Release notes](release-notes.md#linq-changes), [tests](../LiteDB.Tests/Mapper/LinqParsedText_Tests.cs) |
| LINQ: a `char` member equals a `char`: `x.Code == 'b'`. `Count` of a dictionary or a `BsonDocument` is its number of entries. 5.0.21 never matched the first and answered 1 for the second | Nothing | same |
| LINQ honours the `StringComparison` argument of `StartsWith`, `EndsWith`, `Contains` and `Equals`; 5.0.21 ignored it and used the database collation | `StringComparison.OrdinalIgnoreCase`, or drop the argument to use the collation | [Release notes](release-notes.md#linq-changes) |
| LINQ lifted `<`, `<=`, `>`, `>=` are false when either operand is null; 5.0.21 returned null rows for `x.N < 5` because BSON null sorts below numbers | Add `\|\| x.N == null` where the old rows were wanted. Nullable `==`/`!=`, SQL, raw `BsonExpression` text and stored index expressions keep total-order null comparison | [LINQ comparisons](shared-query-ir.md#linq-numeric-and-nullable-comparisons), [tests](../LiteDB.Tests/Mapper/LinqLiftedComparison_Tests.cs) |
| Only when you upgrade from a v6 prerelease: those copied `BsonMapper.Global` at each open, so settings applied later, and some attribute registrations (`RegisterIdAttribute`, `RegisterIgnoreAttribute`, `UseDataAnnotations`), did not reach an open database. v6 uses Global itself, as 5.0.21 did | Nothing for 5.x code. Documents a prerelease wrote without those settings stay as written: rewrite them | [Late configuration tests](../LiteDB.Tests/Database/LateGlobalMapper_Tests.cs), [attribute tests](../LiteDB.Tests/Mapper/AttributeMappingClone_Tests.cs), [interface tests](../LiteDB.Tests/Mapper/RegisteredIdInterface_Tests.cs) |
| Damaged vector index metadata is refused (999) instead of silently changing the metric or skipping index maintenance | Run `Rebuild`, then recreate the reported vector index | [Troubleshooting](#troubleshooting) |
| `BsonValue` copies CLR containers and hashes their contents | Mutate the BSON container itself; avoid mutating values used as hash keys | [BSON behavior](release-notes.md#bsonvalue-clr-collection-compatibility) |
| Caller streams remain caller-owned | Dispose streams after database disposal; retain data and log together when using a writable caller log | [Stream ownership](release-notes.md#stream-ownership-change) |
| Raw equals-sign paths and unknown single `key=value` inputs are filenames | Use a `ConnectionString` object for arbitrary paths; verify option spelling | [Parsing](connection-string-parsing.md) |
| Checkpoint can retain WAL, and a Shared connection that stays open keeps its commits in the WAL: 5.0.21 ended every Shared call with a checkpoint, so its `.db` file alone was a complete copy | Call `Checkpoint()` first. Verify empty WAL under exclusion before data-only backup, or snapshot the pair | [Checkpoint/backup](release-notes.md#snapshot-aware-checkpoints-format-v13) |
| A write whose commit is saved succeeds when the automatic checkpoint after it fails, for example on a full disk; 5.0.21 threw although the document was there after a reopen ([#2821](https://github.com/litedb-org/LiteDB/issues/2821)) | Nothing for a retry, which no longer inserts twice. To learn of the failure at once, listen to `AutomaticCheckpointFailed`; a Direct database throws it from its next call | [Release notes](release-notes.md#a-failed-automatic-checkpoint-2821) |
| `Dispose` still returns normally when closing the files fails, but now raises the event `CloseFailed`; 5.0.21 said nothing, so a copy of the `.db` file alone could miss commits ([#3047](https://github.com/litedb-org/LiteDB/issues/3047)) | Nothing. Before copying `.db` alone, close all readers, call `Checkpoint()`, which throws, then `Dispose`, and check that `-log` is absent or empty; otherwise copy both files | [Release notes](release-notes.md#a-failed-close-3047) |
| A failed statement throws its own error, for example a duplicate key, also when its rollback fails; 5.0.21 threw only the rollback's `IOException` ([#2803](https://github.com/litedb-org/LiteDB/issues/2803)) | Code that caught `IOException` around a statement to notice a failed disk: look at `Exception.Data["LiteDB.StatementRollback"]` too, and in a transaction handle at `Exception.Data["LiteDB.TransactionCleanupError"]`. A Direct database also throws the rollback's error from its next call; a Shared connection recovers, and only the `Commit` of an explicit transaction throws it | [Release notes](release-notes.md#a-failed-rollback-2803) |
| A `FileStorage.OpenWrite` stream whose write failed stays failed: `Write` and `Flush` throw, and `Dispose` writes nothing; 5.0.21 wrote again in `Dispose` and could save a file with a missing chunk ([#2803](https://github.com/litedb-org/LiteDB/issues/2803)) | Code that goes on with the same stream after an error: open a new one and write the file from the start. Outside a transaction, the old content of an existing file is gone once `OpenWrite` opened it, and `OpenRead` throws until the first `Flush` or the `Dispose` saved new content; `Upload` keeps the old file when it fails | [Release notes](release-notes.md#a-failed-rollback-2803) |

### Behaviour changes from the phase fix rounds

Listed here until the tables above absorb them; details are in the release notes.

| Change | Application fix | Details |
| --- | --- | --- |
| Any unique `EnsureIndex` (`EnsureIndex(x => x.Name, true)`, a named one, or SQL) on an existing non-unique index of that name throws 135 (`INDEX_ALREADY_EXIST`) instead of returning false; so does a scalar ensure on a vector index of that name | Drop the index first to change it | [Release notes](release-notes.md#direct-process-host-admission-and-index-ensure-changes) |
| A filename with a custom `TempStream` or `LogStream` goes through Direct host admission and must present the same stream instances as other openers of the file | Share the stream instances, or open with a custom `DataStream` for an independent engine | [Release notes](release-notes.md#direct-process-host-admission-and-index-ensure-changes) |
| Shared mode with a filename and a custom `TempStream` or `LogStream` takes shared native admission and is refused next to a live Direct connection | Do not mix Direct and Shared on one file | [Release notes](release-notes.md#direct-process-host-admission-and-index-ensure-changes) |
| A Shared explicit transaction discarded by a storage failure (also one another thread's read caused) makes the owner's `Commit` throw that failure; `Rollback` returns false | Treat the exception as "writes lost"; dispose and reopen before retrying | [Release notes](release-notes.md#shared-explicit-transactions-after-a-storage-failure-v6-migration-note) |
| `new LiteDatabase` in the default Shared mode reads the file, so it waits while another process holds a transaction or one long write, or converts or recovers the file. 5.0.21 waited at the first call instead. Without an end it throws 120 (`LOCK_TIMEOUT`) after `TIMEOUT` (60 seconds by default); a conversion that goes on is waited for | None. For a file of several gigabytes, open it once alone after the upgrade | [How long an open waits](shared-one-file-ownership.md#how-long-an-open-waits) |
| One-file Shared checkpoints empty the WAL next to attached processes; only an open read keeps it (`WalHeldByReader` event) | Dispose results and cursors promptly | [Release notes](release-notes.md#the-wal-while-several-processes-have-the-database-open) |
| Unix: the log, the sort file and the files of Shared mode get the read and write bits, the group and the access list of the data file, and a rebuild keeps them. 5.0.21 left them to the umask, so with a data file of mode `0600` the log could be readable for everybody, and in v6 prereleases a second account could not open the database. Where an account cannot give a new file to the owner or group of the data file, the access list of the file names them (Linux). A log that 5.x left behind loses what it grants beyond the data file when v6 first opens the database for writing; its documents are kept | Make the first writable open with the account that owns the log, or with root. Another account may not change the rights of the log: if it may write the log, the database opens and the log keeps them until you run `chmod`; if it may not, a writable open throws `UnauthorizedAccessException` until then, and only `readonly=true` reads, if the account may read the log. Check copies and rebuild backups (`-backup`) of 5.x yourself. After you change the rights of a data file, change those of the files beside it too (`chmod ug=rwX,o= test.db* test-log.db`, on macOS also `.litedb-admission/*`) | [Several accounts](shared-mode-safety.md#cross-process-exclusion-on-unix) |
| `Rebuild` of a database in a stream, `:memory:` or `:temp:` returns 0 and keeps the data. With another password or collation, or any `CompactStorage` value, it throws `NotSupportedException`. 5.0.18 to 5.0.21 ignored the options for a stream and returned 0, and for `:memory:` and `:temp:` they threw 103 and lost the data. Up to 5.0.17 such a database was really rebuilt | Create a new database with the settings you want and copy the documents. Check streams that 5.0.18 or later was meant to encrypt this way: they are readable. Call `Checkpoint()` or `Dispose()` before you copy the bytes of a stream; up to 5.0.17 `Rebuild()` wrote them too | [Release notes](release-notes.md#rebuild-refused-changes-and-leftovers-v6-migration-note) |
| `Rebuild` keeps the password unless told otherwise. 5.x removed the encryption whenever it got options without a password, such as `REBUILD {collation: 'en-US'}`, a misspelled `password` or `Password = null`; 5.0.18 to 5.0.21 then also threw 216 | To decrypt, use `RemovePassword = true` or `REBUILD {removePassword: true}`. If 5.x ran such a rebuild on an encrypted file, check that the file still asks for its password | [Release notes](release-notes.md#rebuild-refused-changes-and-leftovers-v6-migration-note) |
| `Rebuild` of a database file with a custom `LogStream` throws `InvalidOperationException` while a file is at the usual log name (`data-log.db`), and so does an open with `Upgrade` or `AutoRebuild` that has to rebuild. When the stream was on that file, 5.0.21 could lose later commits in a crash. A stream that cannot be written throws `IOException`; 5.0.21 rebuilt when that stream was empty | If the stream is on `data-log.db`, open without a `LogStream`. Otherwise move that file away and keep the stream: it can hold commits. For a stream that cannot be written, checkpoint through a writable copy first, then rebuild without a `LogStream` | [Rebuild recovery](rebuild-recovery.md#a-callers-log-stream) |
| SQL `REBUILD` refuses an unknown option and a value of the wrong type with `ArgumentException`, and text after the options with 203. 5.x ignored them | Correct the statement | [Release notes](release-notes.md#rebuild-refused-changes-and-leftovers-v6-migration-note) |
| The default Shared mode needs about 1 MB of free disk space for `<database>-shm` when it opens a database for the first time. On a full disk that open fails with an `IOException` that says so; 5.0.21 opened the file | Free some space, or open the database with `Connection=Direct`, or in every process with `Shared One File=false` | |
| The default Shared mode serves at most 256 processes at the same time. One more is refused with an `IOException` ("Shared process capacity exhausted"); slots of processes that ended are used again | Set `shared process capacity` in the connection string. The first process that opens the database decides, so set it in all of them | |
| Windows: while another program has the log file memory-mapped, a checkpoint fails with an `IOException` and stops the engine, and the database opens again when that program lets go. No committed data is lost | Do not map the log file of an open database | |
| A new database whose log file (`name-log.db`) would have a name that is too long is refused with `PathTooLongException`. 5.0.21 opened it and failed at the first write | Use a shorter name | |
| A large sort uses up to 10 MB of memory and then a file with a unique name beside the database, which disappears with the process. 5.0.21 used `data-tmp.db` for `data.db` and deleted that name when it closed, also when it was a database of yours. Where the account cannot create files there, it uses a file in the temp folder that only this account can read | None. A `data-tmp.db` that a killed 5.0.21 process left behind stays; delete it if it is not yours | |
| Unix Shared mode takes an exclusive flock on a persistent empty `<database>-lock` with every mutex acquisition | Give every account read access (on Linux NFS also write access); move or delete it with the database only after all participants closed | [Cross-process exclusion on Unix](shared-mode-safety.md#cross-process-exclusion-on-unix) |
| <a id="unix-read-only-shared"></a>A Unix read-only Shared open in a directory the account cannot write, or on a read-only file system, is refused unless `<database>-lock` exists (5.0.21 and earlier v6 builds read there through the legacy read-only fallback without creating a file) | Pre-create an empty `<database>-lock` readable by every account, or grant create rights; on a read-only mount, pre-create it before mounting the file system read-only, or mount it writable | [Release notes](release-notes.md#shared-mode-excludes-processes-with-different-named-mutexes-on-unix) |
| A default read-only Shared open whose one-file coordination files cannot be created or opened for lack of permission, or on a read-only file system, or that comes first from an account that may not write the data file, reads under the database mutex, next to writers, as 5.0.21 did (D-41): writers wait while one of its results is open, and next to a writer that never pauses it can wait until `TIMEOUT`; any other one-file attach failure throws from the constructor, with no fallback | Dispose results promptly. On Unix also provide `<database>-lock` (row above); otherwise fix the reported cause and reopen | [Several accounts](shared-mode-safety.md#cross-process-exclusion-on-unix), [Mapped reads scope](shared-mapped-operations.md), [default policy](shared-one-file-prototype.md) |
| A stopped 5.x database whose WAL is not empty converts on the first writable open, including the default Shared open when it is the only participant. It is refused with 120 (`LOCK_TIMEOUT`) while another connection may still read the WAL: a Shared connection in another process, or a query result or snapshot in the same one that is still open after a wait of about one second. In the default Shared mode a process that opens the file during that wait ends it with the same 120; nothing is lost, repeat the write after that process has closed the file. It is refused with 103 when the WAL is invalid or belongs to another database; neither file changes | Stop every 5.x process and keep the WAL beside the data file; dispose open readers before the first writable open; never delete the WAL to get past a refusal | [Legacy WAL conversion](release-notes.md#legacy-wal-conversion-5x-files) |

### API, mapper and package changes since 5.0.21

These come from the dev line. Recompile every assembly that references LiteDB:
binaries compiled against 5.0.21 can fail with `MissingMethodException`.

| Change | Application fix | Details |
| --- | --- | --- |
| `ILiteQueryable.Select` returns `ILiteQueryable<K>`, so `Where` and `OrderBy` work after `Select`. Code that assigns the result again (`var q = ….Select(…); q = q.Limit(10);`, CS0266), wraps it (`Task.FromResult(….Select(…))`, CS0029) or mocks it (CS1503) needs an edit | Declare the variable as `ILiteQueryableResult<K>`; write `Task.FromResult<ILiteQueryableResult<K>>(…)`; return an `ILiteQueryable<K>` from the mock. Recompile callers | [Release notes](release-notes.md#api-mapper-and-package-changes-since-5021-v6-migration-note) |
| `Query.OrderBy` is a `List<QueryOrder>` without a setter; `Query.Order` removed | `new Query { OrderBy = { new QueryOrder(expression, order) } }`, or `query.OrderBy.Add(…)`. `Query.All("Name", Query.Descending)` still works | same |
| `ILiteQueryable<T>` has new members | An implementation adds `ThenBy` ×2, `ThenByDescending` ×2, `GroupBy<K>` and `SingleOrDefaultById`, and changes the return type of `Select` ×2 | same |
| `ILiteRepository`: no new members to implement. `SingleOrDefaultById` is an extension method. On .NET 8+ the array and `List<T>` overloads of `Insert`, `Update` and `Upsert` are default interface members, and a third overload takes collection expressions, `repo.Insert<Item>([a, b])` | Nothing in an implementation or a caller. A Moq mock needs `CallBase = true`; a strict one needs a setup of each overload the code calls: array, `List<T>`, `RepositoryItems<T>` | [Repository overloads](repository-bulk-overloads.md) |
| New method `ILiteDatabase.BeginTransaction()` | Your own `BeginTransaction()` extension method is no longer called: rename it. With `var` this compiles and silently uses v6's transaction | [Transaction handles](transaction-handles.md) |
| New public types in namespace `LiteDB`, such as `QueryOrder` and `MemoryProfile`, can clash with yours (CS0104) | `using QueryOrder = MyApp.QueryOrder;` | same |
| `collation.Compare(left:, rigth:)`: the parameter name is now `right` (CS1739) | `right:` | same |
| `EntityMapper(Type)` gained an optional `CancellationToken` | Recompile callers | same |
| `BsonMapper.BuildAddEntityMapper` removed; an override compiled against 5.0.21 still loads but is silently never called | Move customisations to `GetIdMember`, `ResolveMember`, `Entity<T>()` or the new `SerializeObject`/`DeserializeObject` overrides | same |
| `BsonMapper.ResolveCollectionName` is a property; it was a field | Recompile callers; no source change | same |
| A failed mapping throws `LiteException` 221 (`MAPPING_ERROR`) with the member path; 5.0.21 threw `InvalidCastException`, `ArgumentException` or others | Catch `LiteException`; the old exception is its `InnerException` | same |
| `mapper.ToDocument(value)` for an array or list throws 221; 5.0.21 returned null | `mapper.Serialize(value)` gives the `BsonArray` | same |
| A `ulong` converted to a `BsonValue` (`doc["n"] = 5UL`, `FindById(5UL)`, a query parameter) becomes an Int64; 5.0.21 made it a Double, and rounded values above 2^53. Members of mapped classes are not affected | Up to 2^53: nothing, unless you test the type. Above: documents of 5.0.21 are not found by the exact value | [Large `ulong` values](#large-ulong-values-in-raw-documents) |
| `JsonSerializer.Deserialize(string)` and the `JSON()` expression function read exactly one value. `{a:1};`, `{a:1} {b:2}`, an escape JSON does not have (`"it\'s"`, `"\q"`), `\u` without four hex digits and a lone string without its end are refused: `LiteException` 203, and `JSON()` returns null. 5.0.21 ignored what followed the value and silently dropped such characters. `new JsonReader(textReader)` and `Deserialize(TextReader)` still read one value after the other | Fix the text, or read several values with `JsonReader` | [Release notes](release-notes.md#json-text-is-read-strictly) |
| `Min`/`Max` on an empty collection return null or the default; 5.0.21 threw | Nothing | same |
| `Commit()` on another thread than `BeginTrans()`, typically after an `await`, throws; 5.0.21 returned `false` and had lost the work | Do not `await` between them, or use [`BeginTransaction()`](transaction-handles.md) | same |
| Use after `Dispose`, and a Direct call that is running when another thread disposes its database, throw `LiteException` 137 (5.0.21: mostly `ObjectDisposedException`). The call's uncommitted work is rolled back; other open databases of the file go on. If the message says that a commit was running, the commit may have been saved: look before you repeat it. In Shared mode `Commit()` on a disposed database throws too; 5.0.21 returned `false`, although the work was lost; a missing file opened read-only throws `LiteException` 101 (5.0.21: `FileNotFoundException`) | Change the `catch` | same |
| `Thread.Interrupt` no longer ends a commit, rollback, release or `Dispose` that has begun: the call finishes, and the next wait of that thread throws. A wait for another writer still ends with `ThreadInterruptedException`, and other threads are never affected. In 5.0.21 such a call failed, and it could leave a transaction or a lock behind | Expect the interrupt also after a database call that succeeded | [Decision D-39](v6-decisions.md) |
| A write in a `BeginTrans` on a read-only connection throws `IOException` when it is made; 5.0.21 accepted it and threw at `Commit`: `FileNotFoundException` without a log file, `NotSupportedException` with one. Transactions that only read work as before | Nothing | same |
| New files beside the database: on Unix a `.litedb-admission` folder, in Shared mode also `<database>-lock` and `<database>-shm`, or `<database>-readers` in the two-file protocol. They stay after closing. They hold no data: you can move or copy the database with or without them, but always with its log | `Directory.Delete(folder, recursive: true)` | same |
| LINQ on a `BsonDocument` collection or on `FileStorage` throws `NotSupportedException` when a lambda captures one of your own objects as a value: `col.Find(x => owners.Contains(x["owner"]))` with `Person` objects. 5.0.21 mapped them through reflection. Typed collections are not affected | `mapper.RegisterType<Person>(…)`, or convert the objects to `BsonDocument` before the query | same, and [AOT guide](AOT.md) |
| Trimmed and Native AOT apps get new warnings (IL2026, IL3050) from typed collections. 5.0.21 gave none, though it was no safer | [AOT guide](AOT.md) | same |
| Typed dictionary keys use the invariant culture; 5.0.21 keys written in a decimal-comma culture (`"9,9"`) fail with 221 `MAPPING_ERROR` when the dictionary is an entity member, and with `ArgumentException` when it is deserialized directly. `DateTimeOffset` keys, which 5.0.21 could write but not read back into an entity, are written in the round-trip format (`2024-04-03T10:20:30.0000000+02:00`). Keys written by earlier versions are read with the current culture, that is, correctly under the culture that wrote them | Rewrite those keys to the invariant spelling before upgrading | same |
| Id inference also matches `<ReflectedType>Id`, which can turn an inherited ordinary field into `_id`; documents 5.0.21 wrote then fail to read (221) | Without another id member: `mapper.Entity<Invoice>().Field(x => x.InvoiceId, "InvoiceId")` keeps the 5.0.21 mapping. With one: mark that one with `[BsonId]` or `Entity<T>().Id(...)` | same |
| Constructor-bound members (`[BsonCtor]`, or the parameterized constructor picked for a type without a parameterless one, such as a record) are not set again when the constructor's value `Equals` the stored one | Make `Equals` compare the full state, or keep the constructor argument | same |
| The assembly has the strong name of 5.x (public key token `4ee40123013c9f27`) and version 6.0.0.0 in every 6.x release | .NET Framework only: a [binding redirect](#binding-redirect) if a library was built against 5.x. Most builds generate it | [Compiled packages](#compiled-packages) |
| Targets are `netstandard2.0`, `net8.0`, `net10.0` (no `net45`, `netstandard1.3`) | Target .NET Framework 4.6.2+ or a supported .NET. .NET Core 2.1 and later still load the `netstandard2.0` build; .NET Core 2.0 does not | same |

### Large `ulong` values in raw documents

Affected is only code that puts a `ulong` into a `BsonDocument` or passes one as a key or
query value, and only above 2^53 (9,007,199,254,740,992): Discord, Twitter and similar IDs,
hashes. 5.0.21 stored such a value as the nearest Double, and rounded the search value in the
same way, so it found the document although the ID in the file is not exact. v6 stores and
searches the exact Int64, which is not equal to the rounded Double. Without an error,
`FindById(id)` returns null, `Update` and `Delete` return `false`, `Upsert` inserts a second
document, and `Count("user = @0", id)` returns 0. `Query.EQ("user", id)` finds nothing in
v6 and found nothing in 5.0.21 either.

Not affected: `ulong` members of mapped classes, which both versions store as Int64, and
values that a Double holds exactly, such as everything up to 2^53. Field values above
`long.MaxValue` become negative Int64s in v6, so `n > 0` and sorting change for them.

To see whether a file has such keys, count them. Do the same for each other field that may
hold a large `ulong`. Doubles that your application stored as Doubles are counted too:

```cs
const double limit = 9007199254740992; // 2^53
var affected = col.FindAll().Count(doc => doc["_id"].IsDouble && doc["_id"].AsDouble >= limit);
```

`(double)id` is the value 5.0.21 used. It finds the old documents, and
`doc["_id"] = (double)id` keeps writing them as before:

```cs
var doc = col.FindById((double)id);
var mine = col.Find(Query.EQ("user", (double)id));
```

v6 does not look for the rounded value by itself: two IDs can round to the same Double, and
an `Update` or `Delete` could then change the wrong document. So rewrite the keys once, or
keep using `(double)id`.

The file does not contain the exact ID, so a rewrite needs the IDs from your application.
**Run it on a copy of the database first**, and check the result there. This loop gives each
known ID its exact key. It can run again, also for IDs you learn later:

```cs
var twice = new List<ulong>();
db.BeginTrans();
foreach (ulong id in knownIds)
{
    var old = col.FindById((double)id);                 // the key as 5.0.21 stored it
    if (old == null || !old["_id"].IsDouble) continue;  // not there, or already rewritten
    var now = col.FindById(id);
    if (now != null && !now["_id"].IsDouble) { twice.Add(id); continue; } // v6 has added one: compare the two
    col.Delete(old["_id"]);
    old["_id"] = id;
    col.Insert(old);
}
db.Commit();
```

Then count again: what is left has an ID that was not in `knownIds`. `twice` lists the IDs
that have an old and a new document; the loop changes neither.

For another field, also one that refers to such a key, look the documents up with
`(double)id`, assign `doc["user"] = id` and `Update` them.

**Two IDs that round to the same Double** shared one document in 5.0.21, where the last write
won. IDs around 10^18 round to steps of 128. The loop gives that document to the first of the
two in `knownIds`, which can be the wrong one, and the other ID finds nothing. In another
field, the documents of both IDs hold the same number, and `(double)id` finds them all. The
file cannot tell the two apart: if your IDs can be that close, compare a field that can
before you rewrite.

[Tests](../LiteDB.Tests/Document/UnsignedKeyMigration_Tests.cs) run the loop as it stands here.

### Compiled packages

A NuGet package built against 5.0.21 runs with v6 unless it uses one of the members
that changed shape. Those calls fail with `MissingMethodException`,
`MissingFieldException` or `TypeLoadException` until the author rebuilds the package:
`ILiteQueryable.Select`, `BsonMapper.ResolveCollectionName`, `Query.OrderBy` and
`Query.Order`, `new EntityMapper(Type)`, `new AesStream(…)`, and classes that
implement `ILiteEngine` or `ILiteQueryable<T>`.

<a id="binding-redirect"></a>
On .NET Framework 4.7.2 and later, an application that uses LiteDB only from its own
code needs no binding redirect. If a library in it was compiled against 5.x, it needs
this one:

```xml
<configuration>
  <runtime>
    <assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1">
      <dependentAssembly>
        <assemblyIdentity name="LiteDB" publicKeyToken="4ee40123013c9f27" culture="neutral" />
        <bindingRedirect oldVersion="0.0.0.0-6.0.0.0" newVersion="6.0.0.0" />
      </dependentAssembly>
    </assemblyBinding>
  </runtime>
</configuration>
```

The build writes it for executables: always in SDK-style projects, and in older project
files that target 4.7.2 or later. Add it by hand in every `web.config` and where
`AutoGenerateBindingRedirects` is `false`. Without it the first use fails with
`FileLoadException` naming `LiteDB, Version=5.0.21.0`. It covers every 6.x release. If
another package brings a newer version of a library that LiteDB uses, such as
`System.Buffers`, that needs a redirect of its own, as with any package.

**.NET Framework 4.6.2 to 4.7.1** lacks parts of .NET Standard 2.0. The build adds them
as separate assemblies, and they need redirects even without a 5.x library: about 50 on
4.6.2 and 4.7, and 12 on 4.7.1.
Target 4.7.2 or later if you can. Otherwise use an SDK-style project, or set
`<AutoGenerateBindingRedirects>true</AutoGenerateBindingRedirects>`. For a `web.config`,
build a small executable with the same target and packages and copy the redirects from its
`.exe.config`.

Documents can need the LiteDB redirect too. 5.0.21 stored the name of a type in `_type`
when a member was declared as `object` or a base class. For a generic class of yours with
a LiteDB type argument, such as `Box<ObjectId>`, that name contains
`LiteDB, Version=5.0.21.0`.

.NET (Core) needs none of this. The early v6 prereleases had no strong name: recompile
anything that was built against one of them.

### Diagnostic events

Shared mode reports what does not fail a call on the `EventSource` named
`LiteDB.Shared`: 1 `IdleCheckpointFailed`, 2 `IdleCheckpointSkipped` (both .NET 8+
with linger on), 3 `DisposeCloseOverdue` (all builds), 4 `WalHeldByReader`
(.NET 8+), and for Direct databases too 5 `DisposeHandleCallOverdue` and
6 `AutomaticCheckpointFailed` and 7 `CloseFailed` (all builds). Ids are stable. Subscribe with an `EventListener` or `dotnet-trace`
where a non-empty `-log` after `Dispose`, a slow last `Dispose` or a growing WAL
matters. See the [event table](release-notes.md#litedbshared-diagnostic-events).

## Troubleshooting

Numeric constants below are defined in [LiteException](../LiteDB/Utils/LiteException.cs).
Use the exception message as well as its type/code; admission errors often have
**no** LiteDB error code.

| Error | Typical migration trigger | Action and supporting contract |
| --- | --- | --- |
| 103 `INVALID_DATABASE` | Invalid legacy WAL/header relationship or unsupported input | Preserve data/WAL together, investigate; do not force conversion. [Legacy WAL validation](release-notes.md#legacy-wal-conversion-5x-files) |
| 103 `INVALID_DATABASE` ("log file holds WAL frames of a converted database or an unsupported page format while its data file still has the legacy (v5) header", or "its log ends in a checkpoint that does not belong to this data file, or the data file is damaged") | Data file restored from a pre-upgrade backup beside the newer WAL, a WAL copied from another database, a lost synced write of the cutover header, or a damaged data-file header the journal cannot verify. Refused before replay, repair or truncation; neither file changes | Keep both files. Restore data file and WAL as one pair from the same backup or filesystem snapshot; never delete the WAL to get past the refusal. [Format guards](../LiteDB.Tests/Regressions/ConvertedWalFormat_Tests.cs), [residual](#known-limits-and-remaining-release-work) |
| 103 `INVALID_DATABASE` ("its log file holds a page (ID ...) that is not a valid page of its type", "commits the header of another database", "a committed page (ID ...) beyond any page") | A 5.x log that is damaged, or that belongs to another data file. Neither file changes | Keep both files: the log can hold commits that the data file does not have, so do not delete it or go on without it. Put the data file and log that belong together back side by side. For a damaged page, let 5.0.21 open and close copies of both files, check their data, and open the copies with v6. [Legacy WAL validation](release-notes.md#legacy-wal-conversion-5x-files) |
| 103 `INVALID_DATABASE` ("Cannot open this database: ...", in most cases with "Opening it would delete the log file '...-log.db'"), with one of: "its log holds committed transactions that are not in this data file", "its data file is missing, empty or cut off, but its log holds committed transactions", "its log does not belong to this data file", "its data file is an older copy than its log", "its data file continues in its own log, and this log is another or an older one", "page ... is damaged, blank or missing in its data file" | The `.db` file was deleted, replaced or restored while its `-log` file stayed, a log was copied from elsewhere, or the data file is damaged. 5.0.21 replayed such a log over the data file, or created a database from it. The log does not change (decision [D-44](v6-decisions.md)) | Keep both files. Put the data file that belongs to the log back beside it. If the data file is the one you need, or you want a new database, move the log to a safe place first and do not delete it. When you replace or delete a database file, do the same with its `-log` file. If the data file continues in its own log, put that log back: the data file cannot be opened without it. For a damaged page, keep the log: it can hold the good version. A copy of the data file alone, in another place, can be rebuilt, but loses what was on every damaged or missing page; in a file that was cut off, this can be everything. If the text says "its log is a database of its own", as with `app-log.db` beside `app.db`, rename one of the two. A similar text with code 216 (`NOT_ENCRYPTED`) and "its log is not encrypted" means a plain log, or one with a damaged first page, beside a database that is opened with a password. Code 217 (`INVALID_PASSWORD`) with "its log cannot be opened with this password" means a log with another password, or one with a damaged first page. If there is a data file, the password opened it, so it is right for that file. [Details](page-and-wal-checksums.md#logs-of-another-generation) |
| 103 `INVALID_DATABASE` ("Cannot write to this database: the log file ... was put beside it while it was open", or "Cannot rebuild this database: ...") | A `-log` was restored or created next to a database that was open in Direct mode and had no log or an empty one, for example a database named `app-log.db` beside `app.db`. The write or the rebuild was refused, because it would overwrite that file or move it away; neither file changed. | Close the database. Restore the data file that belongs to that log, or move the log away, and open again. |
| 103 `INVALID_DATABASE` ("Cannot upgrade this database: the log file ... beside it holds committed transactions, or is a database of its own") | `upgrade=true` on a 4.x file that has a `-log` file beside it. LiteDB 4.x writes no such file, so it belongs to another database. 5.0.21 renamed it to `...-log-backup.db`. Neither file changed. | Keep both files. Put the log back beside the data file that it belongs to, or move it to a safe place, and upgrade again. |
| 0 (message-specific) | Read-only open of an unmigrated file with `legacy index scan=false`, or migration capacity exceeds LIMIT_SIZE | Open writable once, remove that setting, or raise the explicit migration budget as the message directs. [Migration admission](../LiteDB/Engine/Engine/IndexMigration.cs), [capacity](../LiteDB/Engine/Engine/IndexMigrationCapacity.cs) |
| 110 `INDEX_DUPLICATE_KEY` | Corrected ordering reveals unique collisions | Correct source keys using a compatible workflow before migration. [Preflight](../LiteDB.Tests/Engine/IndexMigrationPreflight_Tests.cs) |
| 120 `LOCK_TIMEOUT` | Held Shared writer/handle, also while opening; a process that hangs while it opens or closes the database; or legacy WAL still needed by readers | Finish/dispose holders; close readers before offline retry. [Handles](transaction-handles.md), [legacy WAL](release-notes.md#legacy-wal-conversion-5x-files) |
| 138 `UNSUPPORTED_FILE_VERSION` | Unsupported data-file version | Preserve files and use an engine supporting that version; do not force a downgrade. [Formats](rules/compatibility.md) |
| 139 `REBUILD_INCOMPLETE` | Interrupted replacement/rebuild | Keep every file the marker names. The original is the data file **and** its log, each at its live or its backup name; put both back before you remove the marker. [Recovering a guarded database](rebuild-recovery.md) |
| 140 `CHECKSUM_MISMATCH` | Damaged checksummed data | Preserve evidence and restore a verified backup; do not suppress integrity validation. [Checksums](page-and-wal-checksums.md) |
| 141 `SAME_THREAD_TRANSACTION` | Peer conflicts with this thread's legacy owner (including Q1) | Complete owner on its thread before peer work. [Ownership](transaction-handles.md) |
| `IOException` (no numeric code) | Mixed admission families, live participant during retirement, unknown/aliased remnants, failed deletion, unsupported native volume or terminal I/O failure | Read message/inner exception. Close participants; correct I/O; retry only recognised offline transition. Never delete unknown remnants. [Admission](../LiteDB/Client/Shared/NativeAdmission.cs), [retirement](../LiteDB/Client/Shared/SharedCoordinationFilesOfflineUpgrade.cs) |
| `PlatformNotSupportedException` (no numeric code) | Explicit mapped request on unsupported target/volume | Use qualified storage/runtime or the v6 legacy opt-out. [Platform policy](shared-one-file-prototype.md) |
| `InvalidOperationException` (no numeric code) | Incompatible host settings, maintenance with peers, overlapping/completed handle use | Align settings, close peers/results, serialize handle calls. [Host](direct-process-host.md), [handles](transaction-handles.md) |
| 999 `INVALID_DATAFILE_STATE` ("Vector index ... has no usable metadata ... Rebuild the database before querying or writing") | A collection page's vector section is checksum-valid but cannot be decoded or names the wrong slot, dimensions or metric. Earlier builds could answer a Euclidean query with cosine distance and acknowledge writes without index maintenance | Vector queries (`TopKNear`, `WhereNear`), `DropIndex` and every write to that collection refuse without changing files; other queries still work. As the only participant run `Rebuild`: it records the discarded index in `_rebuild_errors`, keeps documents and healthy indexes; then recreate the vector index. An unmigrated legacy file reports missing vector metadata at its writable open instead: open it with `Auto-Rebuild=true`. [Damage tests](../LiteDB.Tests/Regressions/VectorMetadataDamage_Tests.cs), [rebuild matrix](../LiteDB.Tests/Regressions/VectorMetadataDamageMatrix_Tests.cs), [format rule](rules/compatibility.md) |
| 221 `MAPPING_ERROR` on a dictionary member | Typed dictionary keys 5.0.21 wrote in a decimal-comma culture | Rewrite the keys to the invariant spelling. [API changes](#api-mapper-and-package-changes-since-5021) |
| `MissingMethodException`; `TypeLoadException` naming a custom `ILiteQueryable` implementation | An assembly compiled against 5.0.21 calls `Select`, `Query.OrderBy`/`Order` or `EntityMapper(Type)`, or implements `ILiteQueryable` (the `Select` return type changed) | Recompile it against v6. [API changes](#api-mapper-and-package-changes-since-5021) |
| `FileLoadException` naming `LiteDB, Version=5.…` (.NET Framework) | No binding redirect in the configuration file of the application | Add the [binding redirect](#binding-redirect); no recompile |
| `ObjectDisposedException` | A call was waiting for the writer, or for open query results before it converts a 5.x file, when another thread disposed its Shared connection | Expected; do not use a connection while disposing it. [Dispose](release-notes.md#shared-dispose-waits-for-the-final-close-v6-migration-note) |
| `InvalidOperationException` "Close transaction-bound readers before committing." | A reader created through the handle is still open, possibly abandoned | Dispose or finish the reader, or roll back. [Handle lifetime](transaction-handles/lifetime.md) |
| No error: vector queries became slow; plan shows `VECTOR EXACT SCAN (REPAIR DEFERRED)`, `$indexes.vectorRepairDeferred` is true | A delete or update could not certify the graph repair within its budget (always in files above 8,192 pages); queries scan exactly, with correct results | As the only participant run `Rebuild` to restore approximate search; the state returns on the next such write above the limit ([3156](https://github.com/litedb-org/LiteDB/issues/3156)). Error 142 appears only on internal graph searches. [Vector connectivity](vector-query-compatibility.md#hnsw-graph-connectivity) |
| `TypeLoadException` | Old `ILiteEngine` implementation lacks vector method | Recompile and implement/forward `EnsureVectorIndex`. [ABI limitation](release-notes.md#known-pre-existing-custom-engine-abi-break) |

## Known limits and remaining release work

The [Phase 3 qualification](https://github.com/litedb-org/LiteDB/pull/3146) and
[Phase 4 qualification](https://github.com/litedb-org/LiteDB/pull/3147) establish
bounded runtime/platform and failure-model evidence, not arbitrary-filesystem or
physical-device/VM power-reset qualification. Their inherited quarantines and
reader-lease fault-model limits remain. A rebuild syncs its renames on Unix, not on Windows
([rebuild recovery](rebuild-recovery.md)); ambiguous legacy WAL
ownership is [3043](https://github.com/litedb-org/LiteDB/issues/3043), and custom
stream guarantees are bounded by [3044](https://github.com/litedb-org/LiteDB/issues/3044).
Recovery cannot prove that a data file and a WAL/header journal belong to the
same database: only page 0 carries identity. A data file whose header and body
are still entirely 5.x beside a valid modern journal is refused (103) even when it
is the same database whose header-only cutover write was lost; an ordinary crash
on storage that honours sync does not produce this. A substituted modern data file
with a damaged header beside a valid journal is still repaired from the journal,
as before. Never pair files from different backups or databases. A format-level
identity is [3154](https://github.com/litedb-org/LiteDB/issues/3154); see
[legacy identification limits](storage-stack-safety.md#legacy-identification-limits).
Vector indexes: a delete or update can leave a searchable neighbour unreachable
without reporting it, and large files fall back to exact scans after deletes;
both are [3156](https://github.com/litedb-org/LiteDB/issues/3156). Mixed old/new
concurrent deployments are unsupported: a 5.0.21 and a v6 Shared process on
Linux or macOS do not exclude each other, which can lose acknowledged commits
silently; stop every old process first. Callbacks can delay database close
indefinitely. There is no async/ambient
transaction API in this stack. See [handle lifetime](transaction-handles/lifetime.md).

Release-wide safety campaigns and final all-OS performance acceptance are tracked
in [roadmap 3124](https://github.com/litedb-org/LiteDB/issues/3124).
Bulk performance [3145](https://github.com/litedb-org/LiteDB/issues/3145) remains
open; single insert is report-only; background checkpoint stays off
([3143](https://github.com/litedb-org/LiteDB/issues/3143)); checkpoint option B
stays deferred ([3134](https://github.com/litedb-org/LiteDB/issues/3134)).
