# Direct process host

File-backed Direct connections share a process-owned storage engine.
Transactions remain synchronous and thread-bound; this does not introduce
thread-independent transaction handles.

One physical file has one live storage engine per loaded LiteDB assembly.
Opening a compatible file-backed `LiteDatabase` or `LiteEngine` attaches an
engine facade: it references the same storage services and has a fixed owner
view of the transaction monitor. The registry strongly retains each published
host by its native admission entry until final release, with canonical data/WAL paths
and a facade reference count. This keeps pending facade finalizers from
allowing a second core while the old streams remain open. Finalizers enqueue
release to a normal-thread reaper; they never wait for storage teardown.
A cold-path registry gate publishes closing/maintenance and reference changes.
Per-host serialization runs final close and maintenance outside that gate, so
one file's slow teardown does not block unrelated files. A non-final facade's
owner cleanup (its rollback) runs without the per-host lifecycle monitor, so a log
callback of that rollback may dispose a sibling facade without a deadlock. Same-file
openers wait for final close outside the registry gate; recursive opening from
that closing thread refuses. The entry and native admission survive until
engine disposal finishes. A new host is reserved under the registry gate and built
outside it; other openers of the same file wait for it.
The native entry is stable while rebuild replaces its locked physical file.
Attach therefore still finds the maintaining host after the replacement inode
is published; there is no separate host identity rekey. Native admission keeps
the physical identity and canonical path checks, rejects hard links and binds
symlink aliases to the same entry. Other threads serialize through the native
gate across its identity swap; all attaches refuse until host maintenance ends.
A filename with a custom `LogStream` or `TempStream` still writes, checkpoints and
rebuilds the physical data file, so it attaches through the host like any other
file engine. Only a custom `DataStream`, memory/temp databases and the experimental
coordinator's internally owned engines retain their previous path. The same rule
decides Shared native admission: a Shared engine with a filename and a custom
`TempStream` or `LogStream` takes shared native admission and is refused next to a
live Direct host.

## Transactions

Transactions remain synchronous and thread-bound. A transaction also has the
identity of its facade's monitor. A write through another facade on that
same thread throws `LiteException` with error code
`LiteException.SAME_THREAD_TRANSACTION` before joining or changing the
transaction. A query through another facade on that thread (user or system
collection) throws `InvalidOperationException` naming the other facade's
transaction; it neither joins that transaction nor reads around it. That
facade's Commit/Rollback return false. Complete the owning
transaction before using the other facade on the same thread. Separate threads can run independent transactions
through different facades using the existing collection locks. This deliberately
rejects same-thread reentrant foreign work by default instead of allowing
thread-recursive collection locks to admit two writers.

Disposing a non-last facade ends its own transactions, on whichever thread they are; it does not
touch a peer's. An idle one is rolled back at once. One that a call is using at that moment is only
cut off: that call fails at its next step, and rolls it back and returns its lease as it leaves
(see [Dispose during a call](#dispose-during-a-call)). Last dispose uses the engine-close transaction cleanup.

The final close is elected once, by whichever release completes last. A sole
facade closes at once. Otherwise each release reserves itself, runs its owner
cleanup and then decrements; the release that leaves no reference and no reserved
cleanup runs the final close (and its checkpoint). Concurrent sibling disposals are
therefore not serialised: a `Dispose` that does not perform the final close can
return before another thread's release of the same host has finished, including
its final close. An open of the same file in that window either attaches to the
still-live host (the other release then no longer leaves the last reference, so it
does not close) or, once that release was elected final, waits for the final close
and then opens fresh, as after any last close. A sibling disposed from inside an outer release's
rollback callback never runs the final close inside that callback: the outer
release keeps its reservation until its cleanup returns.

There are no operation or cursor host leases and no per-call context binding.

### Dispose during a call

Do not dispose a facade while its calls run: they fail. But only they do (#3208):

- A call that a `Dispose` of its own facade overtakes throws `LiteException` 137
  (`ENGINE_DISPOSED`), whatever it ran into when the files closed (the inner exception), and what it
  had not committed is rolled back. Peers, the host and the file
  are not affected. `Dispose` does not wait for the call, except for transaction-handle calls
  ([handle lifetime](transaction-handles/lifetime.md)).
- A commit that has begun completes and is reported as a success, also when the last `Dispose` ends the
  automatic checkpoint that follows it. Only when the *last* facade closes
  can a commit find the engine gone before its device sync. It then throws 137 with a message that says a
  commit was running: its outcome is unknown. A commit that a device sync has covered is a success, also when
  the last facade closed during that sync, or when it was the sync of a checkpoint, for example that of the close. An `IOException` always means that a write or sync failed.
- A `Checkpoint` or `Rebuild` that a `Dispose` of its own facade overtakes is refused, also when one other
  facade is left: that one's engine is not touched.
- An open explicit transaction is rolled back. Its thread can use another facade as soon as `Dispose` has
  returned; until then the other facade can still refuse that thread.
- A rollback that fails still stops the host, as any failed rollback does.

How it works: each transaction counts the calls that use it, in the same `int` as the mark that cuts
it off. Whoever brings that count to zero on a transaction that was cut off (`Dispose`, or the last call)
ends it, so its pages are never released under a running call. A query of `$dump`, `$page_list` or
`$indexes` reads through the transaction that the query itself has entered. When the engine closes, its state
(disposed, not stopped by a failure) decides that a call ends with 137, never the type of the exception.
A lease goes back to the gate only through `TransactionLease.TryReturn`, which succeeds once.

The last `Dispose` does not wait for calls, but it waits for three things that a call can be doing with the
files, so that the next engine finds them free: opening the data file or the log, writing a batch or a
checkpoint, and the device sync of a commit. These waits have no time limit, like the syncs of the checkpoint
that a close makes itself. If the storage never answers a sync, `Dispose` does not return either, and opening
the same file in this process waits for it. (If a transaction handle's commit is in that sync, `Dispose` returns
after its limit for handle calls, and the engine stays open until the sync ends.) A call that is reading a page keeps its read-only handle until
the page is read; on Windows that can only delay the deletion or replacement of the file.

## Settings and maintenance

Attach validates password, read-only mode, durability, compact storage, legacy
scan mode, effective cache/page limits, requested collation, invalid-time
policy/timezone, read transform and custom `LogStream`/`TempStream` (both by
reference). A refusal names the first option that differs; another password fails
with `LiteException` 217 (or 216 for a file without one), as the first open would.
Options that only act while a file is opened, created or converted are not
compared, because the host has the file open already: `Upgrade`, `AutoRebuild`,
`InitialSize` and `IndexMigrationLimitSize`. The host holds a read transform
only weakly, so a callback that captures its facade cannot keep that facade alive;
each facade roots its own delegate. A host whose callback was collected while its
final release is pending still counts as having one and refuses every attach.
A null collation makes no new request; an explicit collation must match the live
header. Mapper state remains facade-local. Engine settings are captured on open;
pragmas are host-wide, as they were storage-wide in dev.

Manual checkpoint and rebuild require exactly one facade. Automatic checkpoints
still use the unchanged storage transaction gate. Replacement locks the candidate
before publication, retains the original lock across renames, then transfers the
registry to the live physical identity. Existing rebuild recovery markers and
rollback protocols remain authoritative. Missing-file openers take a path
bootstrap mutex before creation. Existing-file openers lock the physical file
without creating it, and recheck the recovery marker before opening the core.
Neither path can create a database in a replacement's missing-name interval.

## Native admission

The native lock implementation uses Windows LockFileEx and Linux
F_OFD_SETLK/F_OFD_GETLK (37/36) on the data inode. Darwin uses its own
F_OFD_SETLK/F_OFD_GETLK (90/92), including the arm64 variadic ABI, on a separate
lock inode. These commands are present in Apple's
[fcntl.h](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/fcntl.h)
and handled by
[kern_descrip.c](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/kern/kern_descrip.c).
Storage that cannot hold these locks is refused unless the connection opts in
(D-23, [storage support](storage-support.md)). There is no classic POSIX-lock
fallback, so closing an unrelated descriptor cannot release admission.

After taking admission, the opener checks that the lock is enforced against a
fresh open file description of the same file: `F_OFD_GETLK` (Windows: a
`LockFileEx` trial with `LOCKFILE_FAIL_IMMEDIATELY`, which is how Windows always
probed) must report the opener's own lock, and a writer additionally tries a
non-blocking `F_OFD_SETLK` through that description, which must be refused. A
writable Direct opener tries a read lock on its exclusive admission byte; a
writable Shared participant briefly takes `admission + 6` exclusively and tries
it from the second description. GETLK alone is not enough: a lock-forwarding
FUSE mount reports the conflict and still grants the lock. Read-only admissions
hold no exclusive byte and cannot take one through a read-only descriptor, so
they keep the GETLK probe; every writer on the same storage runs the trial.
Storage whose trial lock is granted, or whose lock calls (also the trial's)
fail with ENOLCK, ENOSYS or EOPNOTSUPP, is treated like unqualified storage.
EINVAL is not: it also means a kernel without OFD locks or a bad call, and is
reported as an admission error.

Darwin's OFD byte locks and whole-file `flock` locks share a conflict domain
([kern_lockf.c](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/kern/kern_lockf.c)).
.NET uses shared `flock` locks to emulate ordinary FileStream sharing
([runtime implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/Microsoft/Win32/SafeHandles/SafeFileHandle.Unix.cs)).
An exclusive OFD lock even beyond EOF therefore denies the host's own streams;
Shared path-range probes also see unrelated runtime locks as conflicts. Linux's
independent lock domains do not have that behavior.

On macOS, every admission descriptor also opens
`.litedb-admission/<device>-<inode>.lock` below the data file's canonical parent
with native `open(O_CREAT | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK)`, without a managed
FileStream or `flock`. The data descriptor still
supplies physical identity, single-link and volume qualification. All admission,
path-binding and conflict probes use the sibling descriptor; the existing
distinct-descriptor enforcement probe remains mandatory. Symlink, hard-link and
non-regular lock files, and symlink lock directories, are refused. The same physical file in the same canonical parent
always selects the same lock inode, including through symlink aliases.

On Linux and macOS the path fence (creation of a missing database, Direct
maintenance, rebuild replacement and mapped recovery) is a lock inside the process,
which orders its threads, followed by an exclusive `flock` on
`.litedb-admission/path-<sha1 of the canonical path>.lock`, released in the
reverse order. The flock excludes every process that opens the same inode,
whatever its runtime, account or container. On Windows the fence is the
machine-wide named mutex `LiteDB.Admission.Path.<sha1>`. Unix uses no named mutex
here: current .NET versions keep those below `XDG_RUNTIME_DIR` or the user's home,
and Direct mode also works for an account that has neither, such as a container
with a numeric user or a read-only root file system, as in LiteDB 5.0.21. Two
operations still need named mutexes there: Shared mode itself, and finishing a
Shared rebuild that was interrupted; their error names `XDG_RUNTIME_DIR`.
A Direct open that a lingering Shared process refuses cannot ask that process to
leave without one; it gets the ordinary refusal.

An ordinary Shared open of an existing
database, which creates and replaces nothing, takes the flock only when the lock
file already exists; otherwise it orders only its own process and may not create the
database, so a refused or read-only open leaves no new file; native admission
refuses it while another process replaces the file. A database that
disappears under such an open (a replacement in another process, which holds the
lock file) is refused as busy instead of being created afresh.

`.litedb-admission` is created with the database directory's permission bits
(owner, group and other rwx, setgid and sticky) rather than the creating
process's umask, so in a group-shared directory every account that may create
a database there may also create lock files. On Linux, a database directory
with a POSIX access ACL but no default ACL has its access ACL copied to
`.litedb-admission`: with an ACL the group bits are the ACL mask, and copying
only them would give the owning group write access it does not have on the
database directory while locking out the accounts and groups the ACL names.
Each new lock file then gets a copy that keeps only read access for those
entries. While an ACL is still to be copied, `.litedb-admission` has no group or
other write, from `mkdir` on. So a process that stops before the copy, a copy
that fails, or a parent ACL that changes while it is read leaves the parent's
bits without group and other write. No account gains write access that the
parent does not grant. Read and search access can be wider than the parent's
ACL, though: with an ACL the group bits are the mask, so the owning group may
keep read or search access its own ACL entry lacks (the lock names are SHA-1
hashes of paths). Accounts named only in the ACL are then refused with the
message below until they get write access to `.litedb-admission`. A default ACL is
inherited by the kernel as usual, which is the recommended way to share a
directory (`setfacl -d`). macOS ACLs reach `.litedb-admission` only through their
inheritance flags; its mode bits are copied as above. A lock file is created
with `O_NOFOLLOW | O_NONBLOCK`, readable by the accounts the directory grants
read access to, and opened with `O_NOFOLLOW | O_NONBLOCK`: like the identity
lock files, symlink, hard-link and non-regular path lock files (a FIFO is
refused at once instead of waiting for a writer while the path fence is held),
and a symlink lock directory, are refused, and LiteDB never creates a
symlink's target. `.litedb-admission` itself is checked by path before the
lock file is opened by name, so an account that may write the database
directory could swap it for a symlink in between and move the lock elsewhere;
that account can already delete or replace the database itself, and the macOS
identity lock files have the same window (opening the directory with
`O_DIRECTORY | O_NOFOLLOW` and the lock with `openat` would close it). Where no
lock file can be made, the fence orders only the threads of its own process.
These are the cases, and what orders two processes in each:

- The database directory is not writable by this process, or is on a read-only
  file system. The process can neither create nor rename a file there, so it can
  replace nothing; all it does under the fence is an explicit checkpoint of an
  existing WAL, and for that it holds the database's exclusive native admission.
  Another process with more rights needs the same admission to replace the file,
  so it is refused. (On macOS a writable open also needs the identity
  lock file in `.litedb-admission`, so there that directory must exist or be
  creatable.)
- A read-only open cannot create a missing lock file. It creates and replaces
  nothing; its native admission refuses a writer or a replacement.
- The file system has no `flock`, or any other failure on storage that cannot hold
  native admission (network, virtual or unknown storage). An open there is refused
  by default. With the opt-in (D-23) nothing orders two processes, as in 5.0.21:
  the application must keep the database to one process.

A holder in another process is never a fallback; it refuses as busy. A writer
on qualified storage whose database directory is writable but whose
`.litedb-admission` is not (another account created it with narrower bits) is
refused with a message that names `.litedb-admission`; grant that directory the
database directory's write access, or pre-create the lock file. The lock name
hashes the case-folded canonical path, so on a case-sensitive file system
`/d/A.db` and `/d/a.db` share one fence: harmless over-exclusion.

The lock lives in its own directory rather than an existing sidecar, because
the fence covers a database that does not exist yet and must outlive the
replacement or deletion of the database and its sidecars, and `<database>-lock`
exists only for Shared, whose own flock on it would conflict with the fence
held by the same process during mapped recovery.

A host runs only on an admission of its own strength: exclusive for a writable
host, shared with other read-only processes for a read-only one (D-24). An open
takes its admission before it enters the registry gate, because it may have to
wait for a lingering Shared process, so the host whose entry it found can close or
fail in between. The entry then does not carry over: an open of the other strength
gets no reference to it, only its name for the host lookup, and under the gate a new
host needs a referenced, unfailed admission of its own strength; otherwise the
open takes a new one. The host's constructor checks this again before it opens the
storage. A read-only open that upgrades or repairs the file keeps the locks of a
reader on the installed file. If the file at the path is not the one a rebuild
installed and locked, the rebuild fails and the database must be closed.

Lock files contain no database state and are never truncated, renamed or
automatically deleted, including after an unsuccessful open or last close.
Deleting an unlocked file would race an opener retaining its old inode and
allow two independent locks. Last close and process death release ownership by
closing the descriptor; the empty file may remain and is reused on reopen.
Only offline maintenance with no database participants may remove these files.
Writable admission requires access to this lock directory/file. Read-only Direct
opens the data descriptor and sibling lock descriptor read-only. If permissions
or a read-only filesystem prevent opening/creating the sibling lock, macOS can
fall back to a shared OFD lock on the read-only data inode **only when the data
file has no Unix write permission bits (0222), or its volume is mounted
read-only** (`MNT_RDONLY`, as a `.dmg` image often is). Any other data file still
refuses admission when its sibling lock cannot be obtained. The fallback keeps
process-local Direct/Shared exclusion and data-inode advisory locking; it does
not share the sibling inode's cross-process exclusion domain. Its writer fence
is the data file's OS permissions or the read-only mount, which must remain
non-writable to every potential writer for the full open lifetime. Changing
permissions, remounting the volume writable, privileged
writers, and participants that can bypass that fence are outside this fallback's
guarantee. It creates no lock directory/file in a read-only directory.
Admission does not support external removal/replacement of its
lock directory or files while participants are live. Rebuild candidates live in the same
directory: retaining original and candidate locks across publication preserves
exclusion as the physical identity changes, without moving either lock file.

Admission uses reserved bytes starting at `long.MaxValue - 4096`, beyond all
database pages. Writable Direct takes an exclusive admission lock; Shared takes
a shared lock and a shared Shared-participant marker at admission + 5.
Read-only Direct (Windows with GENERIC_READ only) first takes a shared read-only
Direct marker at admission + 2, then a shared admission lock, then probes the
Shared-participant marker. Both legacy and mapped Shared publish their marker
before probing the read-only Direct marker, then claim their family byte
(admission + 1 for legacy, + 3 for mapped) before checking the opposite family.
Neither family claim overlaps either marker. A racing incompatible pair
therefore cannot both succeed. Read-only Direct processes coexist with one another, as in 5.0.21
(D-24); a writable Direct or a Shared participant still refuses them, and they
refuse both. Unix probes use OFD_GETLK, which ignores the prober's own locks.
Windows has no lock query: a probe takes the byte for a moment, so a probe or
marker lock that meets another opener's probe is retried briefly before it
counts as a participant. Compatible local facades reuse their host's admission.
Linux OFD read locks work with O_RDONLY and never require database write access.
The normal sibling protocol applies on Darwin except for the restricted
permission-fenced fallback above. Admission never locks page data. Hard links are refused because WAL/recovery
names are path-based. Symlinks canonicalize, and a file alias with its own WAL is
refused. File-only bind mounts are refused.

Native admission runs on every local kernel file system: NTFS, ReFS, FAT,
FAT32 and exFAT on a local drive on Windows, every `MNT_LOCAL` volume except
FUSE on macOS, and on Linux the local types known by their `statfs` magic
(ext2/3/4, XFS, btrfs, tmpfs, ramfs, overlayfs, ZFS, exFAT, vfat, f2fs, ntfs3
and others) and any other file system on a block device of this kernel (from
the mount table). Network storage (NFS, SMB/CIFS, Windows remote drives, UNC
paths and Cluster Shared Volumes, macOS volumes without `MNT_LOCAL`), virtual storage (FUSE, except
`fuseblk` on a local block device, which is local behind the trial lock (D-30),
9p, virtiofs, WSL drvfs, VM shared folders) and storage of unknown locality are
**refused** by default (D-23, owner decision 2026-12-21; unknown: D-25), for
Direct, legacy Shared and the coordinated engine alike (D-26). The refusal names
the storage class, the file system, why, and the opt-in. With
`Admission=unsafe-shared-storage` (`EngineSettings.Admission =
AdmissionMode.UnsafeSharedStorage`) such storage opens without native admission:
Direct still attaches to this process's host through an *unlocked entry* keyed
by the canonical path, so facades of one process that use the same path share
one storage core,
transaction monitor and commit group; other processes, hosts and VMs are not
kept out, as in dev and 5.0.21. Legacy Shared keeps its named mutex; Shared
one-file always refuses there. The opt-in refuses the experimental checkpoint
modes 2 and 1 where it opened a file without native admission, and writes a
warning once per process and file (`Trace.TraceWarning` and event 1 of the
`LiteDB.Admission` event source). It is not part of host compatibility: on
local storage it changes nothing, and elsewhere a facade without it is refused
at admission before it could attach (D-28b, revised in D-29). See
[storage support](storage-support.md) for the per-file-system matrix and
[#3186](https://github.com/litedb-org/LiteDB/issues/3186) for the planned
cross-host admission.

32-bit ARM Linux (armv7, glibc 2.28 or later and musl) takes native admission
through the large-file entry points (`fcntl64`, `fstat64`, `fstatfs64` on glibc;
D-31). Platforms still without the native lock ABI (x86 Linux, FreeBSD and other
Unixes, glibc before 2.28 or an unidentified C library on 32-bit ARM) are not refused (D-27, owner decision 2026-12-21): Direct opens there with an unlocked entry keyed by the full
path and writes the same warning with reason `platform`. On Linux the mount
table of the real path (symlinks resolved in managed code) still names the file
system, so known network and virtual formats are refused there as elsewhere
unless opted in, and `$database` names that storage. Storage that cannot be
classified there opens, and refuses checkpoint modes 2 and 1; storage the mount
table names as local accepts them. The database path
is resolved in managed code there, never through the native layer. The policy is
one switch (`NativeAdmission.PlatformRefusedByDefault`, off).

`$database` reports `nativeAdmission` as `on`, `off` (with the reason in
`nativeAdmissionOff`, for example `unsafe-shared-storage: network storage
(nfs4), network` or `unsupported platform (...)`) or `none` (no physical file).
A file that does not exist yet is classified by its directory before anything is
created, so a refused create (Direct, Shared or coordinated) leaves neither the
file nor a path-fence file. Native entries are keyed by file identity, also on
FAT and exFAT: the entry's descriptor pins the inode while it is registered.
There a rename can change the file ID, so a rebuild re-registers the entry by
the identity of the file now at the live path.
Windows classifies the filesystem of the opened admission handle with
`GetVolumeInformationByHandleW` and the drive type of the canonical path's root
(UNC paths are remote); both must be local. It does not cache locality by pathname or
volume serial: replacement, aliases and later external opens still obtain and
validate fresh physical handles.

Shared takes a native admission reference at construction. Each of its opened
engines retains a local reference until it closes, so a supported leased Shared
reader can outlive facade disposal without admitting Direct. This retains no new
native transitions per operation. Deferred pin close releases the facade reference
after storage close. A failed native replacement invalidates local Shared admission;
public calls and engine creation reject that state. Native references finalize
after ordinary stream finalizers.

## Lifetime and platform limits

The data/WAL FileStream sharing modes use `FileShare.Read` for writers and
`FileShare.ReadWrite` for readers. The engine opens independent internal handles;
`FileShare.None` would deny its own readers/writers and admission handle. Native
admission excludes cooperating processes through the reserved byte, rather than
protecting page bytes from applications that do not follow this protocol.

Only the current facade count retains the host. A reader does not extend host
lifetime after all facades dispose. Engine-fatal failure stops every attached
facade; new attachment is refused until owners release and a fresh engine opens.
Read-only metadata getters can still read the live host after their facade is
disposed; transaction operations and maintenance reject that disposed owner.

The experimental coordinator shares this native admission layer, but retains its
own participant registry, mapping and result leases outside the Direct pool.
Its internal cores bypass Direct host attachment. Old LiteDB binaries do not participate in
this native protocol. Unix advisory locks do not exclude arbitrary applications
that ignore them. Windows/macOS runtime execution and device/power-cut testing
must be supplied separately from the Linux process tests.

## Safety evidence

`DirectProcessHost_Tests` covers refcounts, transaction ownership, incompatible
settings, maintenance, concurrent attachments and final-close admission.
`DirectHostSafety_Tests` covers failed opening, fatal storage failures, rollback,
symlink and hard-link policy. `DirectHostProcess_Tests` verifies native exclusion
after unrelated handle closes, Shared reader disposal, replacement, finalization
and process death, with repeated plain/encrypted recovery and indexed reads.
`DirectHostAdmission_Tests` covers first creation, plain/encrypted Direct/Shared
rollback and indexed read-only reopen, managed streams coexisting with native
admission, last-release lock availability, concurrent Shared child admission,
and persistent Unix lock-file identity and symlink refusal.
`DirectColdOpen_Tests` also forces creation through a parent symlink while the
canonical path's bootstrap is held. Bootstrap mutex names canonicalize at entry.
Mapped-test helpers use the engine's canonical path spelling on the same volume;
low-level authority headers and crash-temporary attribution therefore match
Darwin's `/var`/`/private/var` aliases. Windows live-byte assertions use explicit
read/write sharing so they observe the database without denying its existing writer.
The bounded child-process durable liveness cases exercise first open, index
creation, 1/4/8 writers, rollback, checkpoint, final close and two indexed reopens
on every modern-runtime OS, including Windows. Each operation checkpoint must
arrive within 20 seconds; a stalled child is killed during failure cleanup.
This is a correctness guard, not a performance threshold. The original Windows
benchmark's silent warmup timeout does not identify its blocked operation;
warmup progress diagnostics now precede opens and workload stages. Until hosted
Windows evidence distinguishes the failure, it is an unresolved liveness issue,
not evidence that admission's already nonblocking LockFileEx needs different flags.
`DirectHostReadOnlyAdmission_Tests` covers plain/encrypted mode-0444 files,
mode-0555 directories with no preexisting Darwin sibling, Windows ReadOnly
attributes, exact indexed payloads/rollback/sentinel data through repeated
byte-preserving opens, and both directions of cross-process mode exclusion.
`DirectProcessHostLifecycle_Tests` pauses final close while an unrelated database
opens and commits, retains same-file native exclusion, injects a close-checkpoint
failure, and checks both files through repeated recovery. Existing same-file
wait/reopen and finalizer tests remain unchanged.
`DirectProcessHostRekey_Tests` retains a maintenance lease across a completed
core rebuild (a deterministic regression that fails on `45b85dc2e`), attempts
attachment at every native rekey step, and forces second-thread attachment
after the rebuilding facade refreshes its services but before maintenance
releases. Plain/encrypted and canonical/alias cases repeat rebuild, test
completion-exception cleanup, and preserve both writers' acknowledged payloads,
secondary-index results and unrelated data through two cold reopens. Unix uses
a file symlink; Windows and Framework use an equivalent dotted path spelling.
`DirectHostAllocation_Tests` interleaves facade-owned allocations with a peer
header commit, checking commit/rollback, full payloads and indexes through two
reopens and further allocations.
`DirectHostAdmissionStrength_Tests` forces an open between its admission and the
registry while the last host of the file closes, or its rebuild fails: two real
processes that switch from reading to writing never both write.
`DirectColdReplacementProcess_Tests` verifies names and bytes stay unchanged
when admission is refused at three replacement boundaries.

Cold construction retains header/checksum/WAL validation, including rejection of
a converted WAL paired with a legacy header. `StartupHeader_Tests` and
`HeaderJournalFailure_Tests` cover partial reads, failed repair, immutable
read-only recovery and corrupt headers. Cache growth changes volatile allocation
only; `ColdCacheGrowth_Tests` and the existing default cache-limit assertion
preserve the budget floor. No persistent format or commit ordering changes.

These tests cover exceptions, corrupt input and process death. They do not
establish physical power-loss safety. The directory entries of a rebuild are modeled
separately (`RebuildPowerLoss_Tests`). Cross-platform CI is required before integration.
