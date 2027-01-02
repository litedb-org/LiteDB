# Shared one-file linger

A one-file Shared connection **lingers** after the last `Dispose` of its process:
for `shared linger` milliseconds, **1000 ms by default**, the process keeps its
participant (the `-shm` mapping, native admission and, on Windows, its open file
handles) and one parked connection. The next `LiteDatabase` with the same
settings in that interval adopts the parked connection instead of attaching from
scratch, so applications that open, work and dispose per request stop paying the
attach each time. The owner decided "linger, on by default"; this page describes
the behaviour and the evidence. Design: `p5-linger-design-v2.md` (v2.3), slices
S1–S8.

## At a glance

- **Only a clean database lingers.** `Dispose` of the last writable connection
  first checkpoints and empties `-log`; a participant whose WAL still has content
  closes at once, as with `shared linger=0`. One exception (Q2, owner decision
  2026-12-17): a connection with `DurableCommits = false` that committed lingers
  next to a small WAL its tenure synced and published, and the participant's
  release completes `.db` ("Opted-out connections" below).
- **No ownership survives `Dispose`.** Writer tenure, main, WRITE and the storage
  core end at `Dispose`; the parked connection keeps settings, mutex handles,
  native admission and cached file handles only.
- **Nothing is trusted blindly.** Every reuse validates the files at the path
  against a stamp taken when the participant went idle: data-file identity,
  length, modification and change time and its first 16 KiB, the `-shm` identity
  and the content words; with WAL content (opted-out connections), also the WAL's
  identity, length, times and its first and last 8 KiB. The stamp does not read
  the rest of either file ("What the stamp compares" below).
- **An idle process does not stay in anyone's way.** A commit by another process
  or a waiting exclusive requester ends the idle state at the next 20 ms tick.
- **Opt out** with `shared linger=0` (`SharedLinger = 0` on `ConnectionString` or
  `EngineSettings`). Legacy Shared, caller streams, memory and temporary
  databases, and .NET Framework or netstandard2.0 builds never linger.

## Configuration

| Setting | Value |
| --- | --- |
| Connection-string key | `shared linger=<milliseconds>` |
| Properties | `ConnectionString.SharedLinger`, `EngineSettings.SharedLinger` |
| Default | 1000 (`SharedProtocolDefaults.LingerMilliseconds`); rendered by `ConnectionString.ToString()` only when it differs, so an explicit `0` round-trips |
| `0` | close synchronously at `Dispose` (the behaviour before linger) |
| Negative | `ArgumentOutOfRangeException` |
| Applies to | qualified one-file (ABI-2) Shared on physical files, .NET 8 and later |
| Reserved | `shared linger checkpoint` (see below) |

The interval is part of the settings fingerprint: a parked connection is adopted
only by an opener whose settings, `SharedLinger` included, are all equal.

## Releasing an idle participant

An idle participant closes, and its files are released, when any of these happens:

| Trigger | When the files are closed |
| --- | --- |
| the interval ends | at the next tick (20 ms) after the deadline |
| `LiteDatabase.ReleaseIdle(filename)` | before the call returns; active participants are left open |
| `LiteDatabase.ReleaseAllIdle()` | every idle participant of the process, before the call returns |
| process exit, `AssemblyLoadContext` unloading | best effort, on the exiting thread |
| a Direct or legacy-family open of the file in the same process | before that open takes native admission |
| another process commits (content words moved) | at the next tick; the drain finishes that process's commits when it is alone |
| another .NET 8+ process needs the database alone: Direct open, legacy-family Shared open, `Rebuild` or upgrade maintenance, offline upgrade of legacy coordination files | at the next tick; the requester waits up to 5 s. A process in use is never asked, and the refusal then stands at once ("Exclusive handoff" below) |
| a ninth database goes idle in the process | the one idle longest leaves the idle state at once and drains on the worker (at most 8 idle participants) |

## What a user sees after the last `Dispose`

| Action | Outcome |
| --- | --- |
| Copy or back up `.db` alone | complete when the last connection to leave was writable; check `-log` when a read-only process may have been the last. With `DurableCommits=false`, the last writer's changes reach `.db` when the lingering participant is released: call `ReleaseIdle(file)` before copying, moving or deleting the `.db` file |
| Check whether that is true | `-log` absent or empty means `.db` alone is complete. A non-empty `-log` means a checkpoint failed, did not run, or another process is still attached; the cause is on the `LiteDB.Shared` event source (event 1 `IdleCheckpointFailed`, event 2 `IdleCheckpointSkipped` with a reason; with linger off only a failed close is reported, as event 7 `CloseFailed`). To be certain, call `Checkpoint()` before `Dispose`, which throws when it fails, and still check `-log`: beside a reader or another writer it can keep content without a failure |
| Copy `.db` and `-log` together | `-log` is empty or absent. Nothing changes the files later, unless another process committed in the meantime; then the idle process finishes that work within a tick. With `DurableCommits=false` call `ReleaseIdle(file)` before this copy too: `-log` can hold the last commits, and the release at the end of the interval moves them into `.db` and empties `-log`. A copy of `.db` made before that and of `-log` made after it misses them |
| Overwrite in place, restore, template reset | works on Linux and macOS, also `File.Copy(..., overwrite: true)` and `File.Create`, which .NET refuses while another stream holds its lock on the file: an idle participant keeps no such lock ("What an idle participant holds" below); on Windows see `File.Delete` below. The next open sees the new content, encrypted or not: the replacement changes the identity, the length, the first 16 KiB or the modification and change time, so the stamp mismatches and the idle participant is dropped without touching storage. An external rewrite that keeps all of these is not seen ("What the stamp compares" below). With `DurableCommits=false` call `ReleaseIdle(file)` first: a lingering non-durable writer's `-log` holds commits not yet in `.db`, and the next open would replay them over a restore of the same WAL generation, and is refused beside any other file ([D-44](v6-decisions.md)); after a killed holder, open the database once and call `Checkpoint()` before restoring |
| Delete and recreate | the next open sees the new file. With `DurableCommits=false` call `ReleaseIdle(file)` first: beside a `-log` that still holds commits, the next open is refused ([D-44](v6-decisions.md)) |
| Replace or delete while a connection is still open | that connection throws, see [replacing the file](shared-mode-safety.md#replacing-the-file-of-an-open-connection) |
| Move or rename, also over another database, or move the folder (Linux, macOS) | the next open under the new name works at once in the process that lingered. While another process lingers on the file, the new name is refused for up to that process's interval: nothing at the new name leads to it. Call `ReleaseIdle` with the previous name or `ReleaseAllIdle()` there before the move, or set `shared linger=0` there; the message says so. On macOS FAT and exFAT volumes the refusal also applies in the same process |
| Delete a stray `-log` | nothing is lost: it is empty (with `DurableCommits = false` it can hold synced commits until the participant is released: call `ReleaseIdle` first; after a killed holder, open the database once instead) |
| `File.Delete`, `File.Move`, `File.Replace`, exclusive open by another tool, `Directory.Delete` on Windows | can be refused for up to the interval, for at most 8 databases per process: call `ReleaseIdle` or `ReleaseAllIdle` first, or set `shared linger=0` (the Windows side effect below) |
| Exclusive open from another .NET 8+ process | succeeds after at most one tick and a short drain |
| Exclusive open from a .NET Framework or netstandard2.0 process | refused until the interval ends (mixed runtimes below) |
| Process killed between requests | nothing to recover (with `DurableCommits = false` the next opener replays the synced WAL; nothing is lost) |
| A long-lived writer in another process | the idle process leaves at the first tick after that writer's commit |
| `Dispose` after a write | includes one checkpoint, as in 5.0.21; never waits for another process; never throws because of it. With `DurableCommits = false` it syncs the WAL instead and defers the checkpoint of a WAL below 50 pages to the participant's release |
| `CHECKPOINT = 0` | no linger while the WAL has content, except a `DurableCommits=false` writer, which lingers next to its synced WAL; its release then leaves that WAL as well, by the user's choice |

### Windows: `File.Delete` and other exclusive file operations

This is the documented side effect of the default. A lingering process keeps the
database files open with the sharing modes of an open connection. On Windows,
deleting, moving or replacing `.db`, `-log` or `-shm`, deleting their folder, or
opening them exclusively from other code fails with a sharing violation until the
participant closes, at most the interval after the last `Dispose`. Do this:

```csharp
db.Dispose();                       // every owner of the file disposed first
LiteDatabase.ReleaseIdle(filename); // closes this process's idle participant now
File.Delete(filename);
```

`ReleaseAllIdle()` does the same for every database of the process (test
fixtures, shutdown code). Applications that cannot add the call set
`shared linger=0`. Linux and macOS do not refuse these operations; the next open
validates the files and sees the new state (for a file that was moved, see the
table above). LiteDB's own test helpers (`TempFile`,
`WindowsFileRelease.DeleteDirectory`) release idle participants before deleting.

### What an idle participant holds

| Handle | Why it stays | What it refuses |
| --- | --- | --- |
| native admission on the data file (a descriptor with LiteDB's own byte-range locks) | keeps Direct and the other Shared family out while this process still has mapped state, and pins the file's identity: a new file cannot get the inode of the one the stamp describes | other LiteDB opens in another mode; no other program on Linux and macOS |
| the `-shm` file, its mapping and slot | the words other processes use to see this process, to ask it to leave and to tell it that content changed | the same |
| the read streams of the last snapshot on `.db` and `-log` | speed only: the next open reads without opening the files | nothing on Linux and macOS: .NET takes an advisory lock (`flock`) with every `FileStream`, which makes `File.Copy` over the file and `File.Create` fail, so the participant gives that lock up when it goes idle. It takes it back before it compares the stamp for a reuse; if somebody has the file open exclusively at that moment the snapshot is not used. On Windows the open handles themselves refuse a delete, a move and an exclusive open (above) |

### Mixed runtimes

The words a requester uses to ask a lingering process to leave live in the mapped
`-shm` file, and the whole mapped stack exists only in .NET 8 and later builds. A
.NET Framework or netstandard2.0 process cannot ask: its Direct (exclusive) open
of a database that a .NET 8+ process lingers on is refused until that interval
ends, in every release. Mixed-runtime deployments set `shared linger=0` on the
.NET 8+ side, or call `ReleaseIdle` there before the other process opens the file.

That is for a process that opens the file in Direct mode. When a .NET Framework,
netstandard2.0 or 32-bit process and a 64-bit .NET 8+ process both use
`connection=shared`, set `Shared One File=false` in the .NET 8+ process. Without it they
use different coordination files and refuse each other ("Incompatible Shared
coordination ABI family"), with any `shared linger`. That connection then does not
linger.
Whether those builds get a requester is open (design Q8).

### Reserved key: `shared linger checkpoint`

The name is reserved for a possible opt-out from the idle checkpoint, that is,
lingering with WAL content. Durable connections never linger with WAL content;
connections with `DurableCommits = false` do since Q2, without this key. No
build reads it: today it is an unknown key with no effect, so a later
implementation cannot change the meaning of a key someone already uses. Do not
use it as a custom option. Applications that need write speed keep one
`LiteDatabase` open instead of opening one per request.

## Choosing the default interval

Measured on hosted runners only (`tools/SharedRequestBenchmarks` on the scratch branch
`v6/wip-p5-linger-s8-measure`; .NET 8, tiered compilation off). Each OS ran three jobs,
each two repetitions of three interleaved rounds: 18 paired samples per cell. Ratios
are paired medians [p25, p75]; 5.0.21 is the NuGet package on the same runner, in the
same round. A request is: open a `LiteDatabase`, one point read (or one insert, or ten
reads and one update for `mixed`), dispose.

**The gate: per-request read, one process, against 5.0.21 (limit 1.5x).** Candidate
83937fe2c (S7 plus reuse by canonical path), run 49382839497:

| Config | Linux x64 | Windows x64 | macOS ARM64 |
| --- | --- | --- | --- |
| `shared linger=0` | 10.35x [10.13, 10.48] | 9.39x [9.14, 10.45] | 25.18x [20.62, 31.24] |
| linger 100 ms | 0.70x [0.68, 0.71] | 0.80x [0.74, 0.84] | 0.86x [0.74, 1.20] |
| linger 250 ms | 0.72x [0.70, 0.74] | 0.80x [0.77, 0.83] | 0.94x [0.78, 1.46] |
| **linger 1000 ms (default)** | **0.71x [0.68, 0.72]** | **0.80x [0.73, 0.83]** | **0.92x [0.71, 1.03]** |
| one `LiteDatabase` kept open | 0.24x | 0.07x | 0.14x |

A confirmation run on the head that switches the default (dd2d7ec4b, run
49386356768, the same product code) measured linger 1000 ms at 0.70x (Linux), 0.77x
(Windows) and 1.08x [0.81, 1.39] (macOS).

The first S8 run on the S7 head (49358853226) met the gate on Linux (0.69x) and
Windows (0.57x) but measured 5.4-5.7x on macOS, confirmed by a repeat (49366818435,
4.8-4.9x). The cause was connection reuse comparing `Path.GetFullPath`: the macOS temp
directory is a link (`/var` -> `/private/var`), so every open re-attached and evicted
the parked connection. Reuse now compares the canonical path ("Connection reuse"
below). On Windows that costs one `GetFinalPathNameByHandle` per open (open 0.26 ms
against 0.03 ms on Linux), which is why Windows moved from 0.57x to 0.80x.

**Writes are reported, not gated** (per-request insert / mixed against 5.0.21, linger
1000 ms; linger 0 in brackets): Linux 4.64x / 1.87x (7.08x / 2.56x), Windows 2.86x /
2.32x (3.76x / 3.01x), macOS 4.85x / 2.52x (7.06x / 3.66x). Every write request pays
the idle checkpoint at `Dispose` (the contract of the last writable leaver) and a
writer tenure; linger removes the attach, not those.

**A writer next to a per-request peer** (process W keeps one `LiteDatabase` and times
2,000 single inserts; process P opens, reads once, disposes and sleeps 50 ms, in a
loop). The criterion is that linger on is within noise of linger off (`request-linger`
against `request-linger0`; orchestrator's restatement in S8): on Windows a per-request
peer costs the writer about 1.35x of W alone whether linger is on or off, so the peer,
not linger, is what the comparison with W alone measures. S7 head, run 49358853226,
W's median insert (the confirmation run on the switch head measured linger 1000 / linger 0
at 1.00x, 1.00x and 0.97x):

| Ratio | Linux | Windows | macOS |
| --- | --- | --- | --- |
| peer with linger 1000 / peer with linger 0 | 0.99x [0.97, 1.01] | 1.00x [0.95, 1.08] | 0.98x [0.91, 1.06] |
| peer with linger 0 / W alone | 1.02x | 1.34x | 1.02x |
| a `LiteDatabase` held open idle / W alone | 1.02x | 1.00x | 0.97x |

**Two processes taking turns** (report only; confirmation run 49386356768 on the
switch head): reads with linger cost 0.13-0.16x of linger 0 on every OS; inserts
0.95-0.98x (Linux), 0.81-0.83x (Windows) and 0.99x (macOS). Four processes (report
only, S7 head): reads 0.01-0.08x of linger 0; inserts 0.94-1.05x.

**Reuse validation** (the two probes of the files, 4.2) costs 0.20-0.27 of one 5.0.21
read request on every OS.

**Why 1000 ms.** The sweep could not tell 100, 250 and 1000 ms apart on any cell: a
request that follows within the interval adopts the parked connection, and the
measured loops never paused long enough to separate them. 1000 ms is the owner's
original value and also covers sparser request patterns (a request every few hundred
milliseconds). What it costs is that a lingering process holds the files for at most
one second after its last `Dispose`; on Windows that is the delete effect above, and
an exclusive opener in another .NET 8+ process asks it to leave anyway (orchestrator's
decision, S8).

## How it works

The sections below describe each mechanism as built, with the slice that added it.

### Only a clean database lingers (slice S1)

A participant lingers only while its database is clean: the WAL is empty or
absent (or, for an opted-out connection, synced and stamped: "Opted-out
connections" above), no writer tenure or recovery owner is set and the fence is
even, and the data file carries the checksummed header marker. A write request reaches that
state through the idle checkpoint (slice S2, below); when that checkpoint cannot
run or leaves WAL content, the request closes synchronously, as with
`shared linger=0`.

Entering idle records a stamp: data-file identity, length, modification time,
change time (Unix `st_ctim`, Windows `ChangeTime`),
the first 16 KiB of the file (the plain header page, or an encrypted file's
preamble and encrypted header page; the header holds the WAL salt every
truncation rotates), `-shm` identity, and the content words (committed version,
structural, reuse and reset epochs). The checksum marker is read from the
logical header, through the decrypting stream for encrypted files. Every reuse
of an idle participant and its drain compare the files at the path with the
stamp; no other bytes of the data file are read (see "What the stamp compares"
below). A moved content word is a coordinated mismatch: the participant drains
through the existing final close and the opener bootstraps fresh. The writer
epoch and fence are not compared, so another process attaching or holding
tenure without committing does not end the idle state. Any other difference, a
non-empty WAL, or a probe that fails is a foreign mismatch: the drain disposes
caches and releases mapping and admission without opening storage or retiring
the authority, and the opener bootstraps from the files as they are now. A drain
whose stamp still matches opens no storage either: like a read-only participant's
final close it only retires the authority under exclusive DMS, so a zero-length
`-log` present at idle is left for the next writable close to remove. A stamp that
covers WAL content (an opted-out connection, Q2) is the exception: its drain opens
storage and completes the data file, as the deferred idle checkpoint would have. That close
compares the content words with the stamp once more after it has become
exclusive: a process that committed and left in between could not truncate next
to this one, so its WAL is checkpointed and truncated here instead of being
retired over. A difference the probe finds while a coordinated writer holds the
tenure, or after the content words moved, is a coordinated mismatch, not a
foreign one.

#### What the stamp compares

| File | Compared | Not read |
| --- | --- | --- |
| data file | identity, length, modification time, change time (Unix `st_ctim`, Windows `ChangeTime`), the first 16 KiB (plain header page, or an encrypted file's preamble and encrypted header page) | every page after the first 16 KiB |
| `-shm` | identity | its bytes (the content words are read from the mapping) |
| `-log`, empty stamp | that it is still empty or absent | nothing else |
| `-log`, stamp with WAL content (Q2) | identity, length, modification time, change time, the first and the last 8 KiB of the file | every byte between them |
| mapped content words | committed version, structural, reuse and reset epochs | the writer epoch, the fence and the writer owner (checked only as "no writer now") |

Coordinated peers cannot change the files without moving a content word: a commit
publishes a new committed version, a checkpoint or other structural change moves
the structural epoch, a slot reuse or an opted-out repair moves the reuse epoch,
and a lower version (recovery, rebuild) moves the reset epoch. A writer still at
work holds the tenure or an odd fence, which validation treats as a coordinated
mismatch. So a coordinated peer never leaves a stale idle participant behind,
whatever bytes it changed.

The residual is an **external, uncoordinated rewrite**: a process outside the
protocol, a restore tool or a fault that rewrites a page after the first 16 KiB
of the data file, or WAL bytes between its first and last 8 KiB, keeping the file
identity and length and the compared pages, within one tick of the file system's
timestamps (or restoring both times afterwards; Windows lets a caller set
`ChangeTime`). That change is not detected, and the idle participant is reused
with caches from before it. It is an external-mutation or corruption case, of the
same class as changing files under an open database, which is unsupported, not a
coordinated-peer case. Page and WAL checksums still detect damaged
bytes when a page is read from storage, and substituting files is out of scope
for v6 (D-07, [page and WAL checksums](page-and-wal-checksums.md#threat-model)).
Call `ReleaseIdle(file)` before replacing or restoring a file in place.

### Opted-out connections (Q1 and Q2, owner decision 2026-12-17)

A connection with `DurableCommits = false` acknowledges commits from the OS cache.
Mapped Shared never advertises such a commit, so it fences the publication; before
Q1 only the next protected opener could repair that fence, and every write request
left its WAL unsynced for the next open to sync and re-read.

- **Q1, self-repair.** The fence records its reason. A fence set only by opted-out
  commits is repaired by the writer that set them at the end of its tenure: it syncs
  the WAL and its directory entry, then publishes as the protected opener does
  (docs/shared-one-file-prototype.md). Any other reason stays fenced for protected
  recovery. The last opted-out close therefore completes `.db` as 5.0.21's close did.
- **Q2, linger with a synced WAL.** Clean-idle rule 1 ("`-log` absent or empty")
  has one exception. The last writable connection of a process, when it has
  `DurableCommits = false`, its participant made opted-out commits since it last
  became active, and the WAL is below the close threshold (`CLOSE_CHECKPOINT_PAGES`,
  50 pages), defers the idle checkpoint (stage `skip:deferred`). Its tenure ends with
  the Q1 repair, so the fence is quiet and the WAL synced when it parks. The stamp
  then also records the WAL: identity, length, modification and change time, and its
  first and last 8 KiB (every frame trailer carries the WAL salt). Every reuse and
  drain compares them as well; any difference in them is a mismatch, as for the
  data file, and the opener bootstraps cold. The bytes between them are not read
  ("What the stamp compares" below). A WAL at the threshold is checkpointed at `Dispose`
  as before, so the WAL an adopted request re-reads stays small.
- **Completion moves to the release** (accepted by the owner, 2026-12-17). With `DurableCommits=false`, the last writer's changes reach the `.db` file when the lingering participant is released (interval, process exit, another process's commit or exclusive need, or `LiteDatabase.ReleaseIdle`). Call `ReleaseIdle(file)` before copying, moving or deleting the `.db` file, also when `.db` and `-log` are copied together: a release between the two copies moves the commits from `-log` into `.db`, and the pair then misses them.
  The release completes `.db` when this process is then the last one attached and `CHECKPOINT` is above 0. Otherwise the WAL stays, synced, for whoever completes it next: another process still attached (a writable one completes the file when it leaves; after a read-only one the next opener replays the WAL), files that no longer match the stamp (foreign: storage is not touched), the main mutex not available within 2 s, an exclusive requester elsewhere (it opens the files itself and replays the WAL), or a killed holder (the next opener replays the WAL).
  Before restoring or overwriting the `.db` file in place, call `ReleaseIdle(file)` too: the `-log` of a lingering non-durable writer holds commits that are not in `.db` yet, and the next open would replay them over a restore of the same WAL generation. After a killed holder `ReleaseIdle` cannot help: open the database once and call `Checkpoint()` before restoring.
  In that case `.db` is complete at that release for that connection, not when
  `Dispose` returns: the drain of a participant that went idle with WAL content opens storage
  and checkpoints, as the final close of the deferred step would have. Before Q1 the
  same connection never completed `.db` at all (its fence refused every checkpoint
  until the next protected opener). Durable connections, requests that committed
  nothing and WALs at the threshold keep the S2 contract below unchanged.
- **Settings.** `DurableCommits` is part of the settings fingerprint: a durable
  opener never adopts such a parked connection; it reuses the participant and its
  own `Dispose` completes `.db` (`SharedLingerOptedOutLog_Tests`).
- **Crashes.** The WAL an idle participant lingers next to is synced and published,
  so a killed holder loses nothing: the next opener replays it.

### Idle checkpoint and truncation duty (slice S2)

Contract: when the last `LiteDatabase` of a process is disposed, **that
connection is writable**, and no other process has the database open, every
acknowledged commit is in the data file and `-log` is empty or absent, unless a
checkpoint failed. A last writable leaver with `DurableCommits=false` and a small WAL
of its own opted-out commits is the one exception: it meets the contract when its
idle participant is released ("Opted-out connections" above). `Dispose` never throws because of this and never waits for
another process or thread because of the checkpoint.

**The contract belongs to the last writable leaver.** A read-only participant
never writes the database files: no checkpoint, no truncation, no sweep. A
participant is read-only only while no writable connection of its process has
joined it: once one has (phase 3, W1-14-1), its final close, sweep and report
follow the writable access, not the settings of the connection that opened it. It may be
read-only because the file or the volume is, or because the application must not
modify the database; phase 3 behaves the same way.

**The rule** (orchestrator decision under the owner's delegation, after review
r-linger-onp5 and its second round): any **writable** leaver, that is the last
writable connection of a process (read-only connections of the same process may
remain), whose `-log` is not empty completes `.db` when
every other attached process is read-only, idle or itself leaving, whether or not
the leaver committed anything. A tenure it lost to such a peer (a read-only
process's read takes main, so it ends the writer's tenure) is no excuse: `Dispose`
makes one attempt, bounded at 250 ms, to take the tenure again, then runs the
step, with its own tenure and core: a read-only connection never pins a writable core.
A read-only process or connection is never made to write. So a copy of the data file alone
taken after the last writable leaver's `Dispose` returned holds every commit, for
example for a reporting tool next to a service that has just written and exited.
What still leaves the data file incomplete when that `Dispose` returns:

- **an active writable peer**: another process that is attached, in use and not
  read-only may still write, so the step is not attempted next to it (no
  checkpoint next to a possible writer, and no wait; reason `peer-attached`); the
  duty is that process's when it leaves, by the same rule, only if it runs
  `SharedLinger > 0` on a build with this rule. With `shared linger=0` or an older
  build it never runs the step, and the lapse lasts until the next writable open
  and close;
- **a held lease**: a reader of another process holds a lease (an open result or
  snapshot) on a version older than the leaver's last commit: the checkpoint
  backfills only up to that version (reason `lease-held`), and the read-only
  process that leaves last writes nothing, so the rest waits for the next writable
  open and close;
- a result of the process is still open when its last writable connection leaves
  (reason `not-attempted`);
- the one reacquisition does not get main within 250 ms (a writable process took
  the writer in between), `Dispose` is called from inside one of the connection's
  own calls, a recovery is pending when the step starts (a stopped core's
  uncertain fence or a dead writer: no attempt is made then; a writer that dies
  during the 250 ms attempt is recovered by the reacquired pin's ordinary open, as
  by any opener), `CHECKPOINT = 0`, or the checkpoint fails.

The lapse is observable: `-log` is not empty, the leaver's own `Dispose` raised
`IdleCheckpointSkipped` with its true reason when the step did not complete it, and the
read-only process, when it has `SharedLinger > 0`, raises it with reason
`read-only-last-leaver` as it leaves while `-log` still has content. Content that
is already applied but could not be truncated next to the read-only process is
reported the same way, although the data file is complete.

**Idle checkpoint.** `SharedEngine.Dispose` runs it on the disposing thread, before
the connection is marked disposed, and only when all of these hold:

- `SharedLinger > 0` and the connection has a mapped participant;
- the dispose is not made from inside one of the connection's own calls;
- the disposing connection is writable and the participant's last writable
  connection (read-only connections of this process may remain), and no streaming
  result of this process is open (otherwise the decision is `not-attempted`);
  whether this process committed does not matter. A read-only connection never
  runs the step and leaves the last writable connection's decision as it is;
- `-log` is not empty by WAL truncation's one definition
  (`EngineSettings.SharedLogIsEmpty`: absent, zero bytes, or an encrypted log no
  longer than its preamble);
- no other process that may write is attached and in use: no other slot is marked ready
  with its lock held, an idle marker of zero, no read-only access word (process block
  +104) and no leaving word (+112). This is attachment, not writer pressure, so it does not
  change with tenure policy. Peers that are all idle, draining from idle, leaving, or in use
  with read-only access only do not prevent the step: a read-only process never writes, so
  this is the last writable leaver and the contract is its own. The words are trusted only
  for a slot that is ready and live; a build without them never sets them, so such a process
  always counts as a possible writer in use. A read-only participant sets its word after it
  opened and clears it before its first writer request (a writable facade joined it), with
  any `SharedLinger`. A writable last connection sets the leaving word as its step begins
  (before this check), and a connection that attaches to the participant clears it: two
  writers that dispose together cannot both see the other in use, so at least one runs the
  step. Inside one process each writable connection marks itself as leaving, under the
  participant's gate, before it asks whether it is the last: of several disposed at the same
  time exactly one, the last to mark itself, runs the step;
- the connection holds a writer tenure that is idle and can be entered without
  waiting (`SharedMutexPin.TryEnterIdle`: one monitor, no nesting), or it has none (it ended,
  or it never took one) and takes one again in one attempt bounded at 250 ms: the ordinary pin
  start (writer request, turnstile, main mutex, then the `<db>-lock`) inside one isolated wait
  budget. A live tenure busy on another thread of the connection is not taken over, and no
  attempt is made while a recovery is pending;
- the `CHECKPOINT` pragma is above zero.

It then validates the mapped authority and calls the engine's explicit checkpoint
inside that tenure. Alone, this truncates the WAL and rotates its salt; the
tenure's ordinary close removes the empty `-log`, and the participant goes idle
with a stamp taken after the truncation. Next to peers that are only idle or
read-only the checkpoint follows WAL truncation next to attached processes
(docs/shared-one-file-ownership.md): it backfills every page no reader lease of
any process still needs and syncs the data file, so `.db` alone is complete when
`Dispose` returns unless a reader holds a lease on an older version (then the
later commits stay only in the WAL until the next writable open and close; the
read-only process reports `read-only-last-leaver` as it leaves). With no lease
left in its fenced scan and the bootstrap mutex won in its one try, it also empties
the WAL next to them (the name stays while they are attached). Otherwise the WAL
keeps its content, this participant does not linger, and its sweep or the idle
peers' drains empty it: the commit moved the content words, so each idle peer
leaves at its next tick and whoever detaches last truncates. If any condition fails, nothing is
attempted (or the attempt timed out) and the close is the one without linger, which
checkpoints when the process is alone.

`Dispose` returns only after the connection's own writer tenure has released its
participant reference, also when that tenure ended on its own shortly before
(another connection or process asked for the writer): its holder thread releases
the main mutex first and the reference afterwards, and if `Dispose` did not wait,
the final close could run on that thread after the last `Dispose` had returned.
This is the wait `Dispose` already has for a tenure it ends itself, on a thread of
this process (`SharedEngine.AwaitPinsReleased`, with linger on or off). A `Dispose`
called from inside one of the connection's own calls does not wait; the call that
carries it waits when it completes the `Dispose`. The wait is bounded by the 10 s
`Dispose` gives calls of other threads. At the bound `Dispose` does not throw: it
raises the warning `DisposeCloseOverdue` (event 3) and returns; linger adds no skip
reason for it. The participant is then still attached
through the holder thread's reference, the WAL is authoritative, and the final
close runs on that thread when it gets there; any open in the meantime, in this
process or another, reads the committed state through the WAL.

What the step can wait for: the one tenure reacquisition (250 ms, only without a
tenure), the engine's exclusive lock against local readers
(10 ms), the checkpoint's own I/O, and, next to attached processes, the drain of
reader leases its fenced scan found (at most `MAX_DRAIN_MILLISECONDS`, 250 ms):
a peer seen idle can start a read before the scan. The truncate lease (bootstrap
mutex, and exclusive DMS when alone) is a try without a wait.

**Failures.** The whole step is one `try`. Any exception means "not clean": the
participant does not linger, the WAL stays authoritative and the next opener
recovers it. A caller that has to know calls `Checkpoint()` itself, which throws
when it fails, and checks `-log` after its `Dispose`. There is no setting to turn the idle checkpoint off;
`CHECKPOINT = 0` disables it as it disables close checkpoints, and then nothing
lingers while the WAL has content.

**What is reported.** The exact signal is a non-empty `-log` after the last
`Dispose`. The cause is one event per close on the `EventSource` named
`LiteDB.Shared`, raised only with `SharedLinger > 0`. Event 7 `CloseFailed` can come as
well, when a connection failed to close its own engine before
([release notes](release-notes.md#a-failed-close-3047)):

| Id | Event | Level | Payload | When |
| --- | --- | --- | --- | --- |
| 1 | `IdleCheckpointFailed` | Warning | file name, exception type, message | an exception ended the idle checkpoint, the final close or the sweep |
| 2 | `IdleCheckpointSkipped` | Informational | file name, reason | nothing failed, the close is over, and `-log` still has content that was this participant's to finish: it committed, its writable last connection's step was due, or it was the last to leave |

Event 2 follows the outcome, not the skip: a skipped idle checkpoint whose
ordinary close then completes the file reports nothing. The state of `-log` when
the close and its sweep are over decides, not what any step believed: a process
that was the last to leave, directly or because its sweep ran alone, and still
finds content there always reports, whether or not it committed, with the reason
of the close that left it (`checkpoint-disabled`, otherwise
`final-close-declined`; an error is event 1). Its reasons are a closed set:

| Reason | Meaning | Who completes the file |
| --- | --- | --- |
| `peer-attached` | another process that may write (attached, in use, not read-only, not leaving) was there at `Dispose`; no checkpoint was attempted. On Windows this can name a process that has just died and whose locks the system has not released yet | that process when it leaves, **only if it runs `SharedLinger > 0` on a build with this rule**: then it completes the file next to read-only or idle peers, unless a lease is still held. With `shared linger=0`, or an older build (which sets none of the words and never runs the step), it is a lapse until the next writable open and close; the next open if it died |
| `no-tenure-not-alone` | the connection had no writer tenure it could enter, and its one reacquisition was not possible (a live tenure busy on another thread, a pending recovery) or did not get main within 250 ms (a writable process holds the writer), and its close was not alone | that writable process when it leaves; the next open after a recovery |
| `reentrant` | `Dispose` was called from inside one of the connection's own calls, and the close was not alone | the attached process |
| `sweep-owned-by-other` | the idle checkpoint ran and backfilled every commit (the data file alone was complete at the step; a later commit of another process is that process's to report) but could not empty the WAL (the bootstrap mutex was busy), and the sweep found another process attached | emptying the WAL: that process when it leaves, or the next opener |
| `lease-held` | the idle checkpoint ran but did not backfill up to the last commit: almost always a reader lease (an open result or snapshot, of another process or of a read-only connection of this one) held an older version; rarely the shared reader registry could not be read or the checkpoint ran without exclusivity. The data file misses the later commits | the next writable open and close (a read-only process never completes it) |
| `not-attempted` | the process's last writable connection did not attempt the step: a result of this process was still open when it left (or the WAL had no content yet then) | the attached process if it is writable and runs this rule, otherwise the next writable open and close |
| `sweep-timeout` | the bootstrap mutex stayed busy for the sweep's 2 s bound | its holder, which is attaching or sweeping |
| `checkpoint-disabled` | `CHECKPOINT = 0` (the idle step stopped at the pragma, or the final close found it) | nobody, by the user's choice; an explicit `Checkpoint()` |
| `final-close-declined` | the close (the final close, or the cold close of a sweep that ran alone) was alone and did not empty the WAL: an uncertain image after an earlier failure, the main mutex not available, another file at the path, or content that is simply still there afterwards | the next writable open |
| `read-only-last-leaver` | a read-only participant left last | the next writable open and close |

Next to another attached process that may write, expect event 2 on every writable
last `Dispose` that leaves WAL content, whether or not it wrote; that is why it is
Informational and has its own id. Events are raised on the closing
thread while the participant is closing; a listener must not open the same
database from its callback. Foreign files (a drain that found files it did not
stamp, or WAL content next to an idle participant whose content words never moved)
are reported by neither event: they are not this participant's to finish.
When two threads dispose the same connection at once, the one that arrives second
returns as it always did, possibly before the first has completed the file. When
two connections of one participant are disposed at the same time, the reason of
the event can be the other connection's; an event is raised either way.

**Post-detach sweep.** A final close tries the bootstrap mutex and exclusive DMS
once, without waiting, while it is still attached. Two processes that leave
together can both fail, and then nobody truncates. A writable participant with
`SharedLinger > 0` whose final close was not alone therefore checks once more
after it has detached (slot cleared, mapping unmapped, DMS released, native
admission still held):

1. `-log` empty by `EngineSettings.SharedLogIsEmpty` (an emptied encrypted log
   keeps its preamble): stop.
2. Take the bootstrap mutex, waiting at most 2 s. On timeout stop (reported as
   `sweep-timeout`): the holder is attaching or sweeping.
3. With a descriptor of its own on `-shm`, try exclusive DMS without waiting.
   Failure means another process is attached: stop; the duty is that process's
   when it leaves.
4. Verify that the file at the path is still the one this process was admitted
   to, then open the participant cold and release it at once (it never lingers): the
   existing bootstrap recovers, the existing final close checkpoints, truncates
   and retires.

Detaching means dropping shared DMS, and among processes that leave one drops it
last; its sweep finds nobody attached. A sweep runs on the thread that ran the
final close. It does not run after a foreign drain, after a final close that was
alone (a failed or disabled checkpoint is not retried from `Dispose`), for a
participant no writable connection ever joined, with `shared linger=0`, or in a drain that native admission
starts while a Direct open of the same process holds the process-wide Direct gate
(that opener takes the files exclusively and recovers the WAL itself, or is
refused because another process is attached). The sweep is a cold open and
follows a cold opener's rules: it checks that the path still names the admitted
file, not the idle stamp, so after an in-place overwrite it recovers the WAL into
whatever is at the path, as the next opener would (a WAL of another salt is
rejected).

**Worst case added to `Dispose`.** The idle checkpoint adds one checkpoint, as
5.0.21 paid on every operation. Its cost follows the size of the WAL, not a
constant: one read of the whole WAL to validate it, one data-page write for every
distinct page in it (a core does not remember what an earlier core backfilled),
and three or four syncs. Alone, the `CHECKPOINT` pragma keeps the WAL small and
this is milliseconds. Next to another attached process the WAL is truncated only
when no reader lease and no attaching process stands in the way; while one does it
grows with every commit (measured before truncation next to attached processes
existed: 23 MB after 2,000 single-document inserts, 89 MB after 10,000), so the
first `Dispose` after that has ended checkpoints all of it and can take seconds. That is also what
the final close without linger costs in the same situation, plus a reopen; S2
does not add to it, and does not bound it. `Dispose` does not decline above some
WAL size: declining in the idle step would only move the same checkpoint into the
synchronous close, and declining there too would return with an incomplete data
file and leave the large WAL in place for every later `Dispose`. The bound has to
come from the WAL not growing next to an attached process, which is a tenure and
truncation question of its own.

The sweep adds two lock calls and one mutex when another process is attached, a
cold open and close (the same checkpoint, on the same WAL) when this process is
the last one out, and at most the 2 s bootstrap wait when another process holds
the bootstrap mutex for that long.

**Remaining limits.** Next to another attached process that may write and
is in use no idle checkpoint is attempted. Attachment alone is not writer pressure
(phase 3), but every process that needs main publishes a request, a read-only
process's read included, and that ends the writer's tenure after the 1 ms /
8-transaction budget. A `Dispose` that then finds no tenure takes it again once,
bounded at 250 ms; if a writable process holds the writer for longer the step is
skipped (`no-tenure`) and the duty is that writable process's when it leaves. When the process that leaves last is read-only, or has
`shared linger=0` and closes together with another one, the WAL waits for the next
writable open, however long that takes. A process killed between its detach and
its sweep, or a sweep that times out, leaves the WAL to the next opener, as a
crash does.

### Ticker, drain worker, cap and idle marker (slices S3a, S3b)

**One ticker per process.** Idle participants are watched by one process-wide
ticker, not by a timer each. One lock guards the set of idle participants and
the armed flag: whenever that lock is free, the set is non-empty only if a timer
is armed. The timer is one-shot, due every 20 ms, re-armed at the end of each
tick while the set is non-empty, so callbacks never overlap and a participant
that becomes idle during a tick is seen by the next one. Each participant is
evaluated in its own `try`; one whose evaluation throws is treated as due. A tick
checks the deadline and, since slice S3b, the four content words (committed
version, structural, reuse and reset epochs) against the stamp. A commit,
checkpoint or repair by another process moves at least one of them, so an idle
process leaves at the first tick after it and does not stay next to that writer;
its drain is coordinated and finishes the other process's commits once it is
alone. The writer epoch, the fence and a set writer owner are not triggers: a cold
attach elsewhere moves them without changing content, so processes that only read
keep lingering side by side, with read-only or writable connection strings. Since
slice S4 a moved exclusive sequence (an exclusive requester elsewhere is waiting)
is a trigger too; see "Exclusive handoff". Each idle interval has its own number,
so a tick that copied the set before a participant was reused cannot close it or
its next interval.

**Drains run on a worker.** A due participant leaves the idle state under its
own gate on the timer thread; its drain (validation, final close, and the sweep
of S2) runs on a background thread, never on the timer. There are two lanes,
each served by one thread started on demand that exits when its lane is empty:
drains whose content words still match the stamp (they open no storage), and the
others (they may wait up to 2 s for the main mutex and then sweep). A drain that
waits therefore never delays an unchanged participant's drain. If no thread can
be started, the drain runs on the thread that started it. `ReleaseIdle`,
`ReleaseAllIdle`, a local exclusive open and process exit still drain on the
calling thread.

**At most 8 idle participants per process.** When a ninth becomes idle, the one
idle longest leaves the idle state at once and its drain is queued (on the
unchanged lane when its content words still match), so a `Dispose` never waits
for, or runs, another database's final close. The design asked for an unchanged
oldest to drain on the disposing thread; that thread can be inside another
participant's read-cache gate (an expiring snapshot releases its registration
there), and idle work must not run under a read-cache gate. A drain that has
not finished still holds its mapping, admission and descriptors, so it counts
too: with 8 idle participants and a drain from idle still running, a participant
whose last reference is released does not linger and closes at once, as with
`shared linger=0`. At most 9 participants hold resources for linger at any time.
The lane is chosen from the content words when the drain is queued; a drain
queued as unchanged that finds them moved when it closes, or whose sweep has to
wait for the bootstrap mutex, first hands the unchanged lane to a new thread. On Linux one idle participant holds 6
descriptors on its own files, one mapping (`-shm`) and two descriptors of the
runtime's named-mutex backing files (measured by
`SharedLingerTickerLifetime_Tests.Idle_participants_hold_a_bounded_number_of_descriptors`,
which prints the numbers on every hosted Linux and macOS run).

**Openers and drains.** An opener that finds the participant idle inspects it
(settings, mapped writer state, admission identity, the stamp) before it takes a
reference. A drain may begin meanwhile; its close then waits until the inspection
has ended before it releases the map, admission or files, and the opener goes
cold. The cap's eviction leaves the idle set and counts its drain in one step, so
a concurrent idle entry always sees it.

**Exit and unload.** New idle entries are refused first, so a connection
disposed while the release scan runs closes at once instead of lingering behind
it. Idle participants are then released as before; a drain already running on
the worker is waited for at most 2 s in all. Then the timer is disposed,
unconditionally, also when a release failed, so a collectible load context is
not kept alive by linger. When linger is first used inside another `Unloading`
handler, the registry's own handler is subscribed while the event is raised and
never runs; the ticker then notices at its next tick that the context is
unloading (the runtime's private state, read by reflection in collectible
contexts only, since no public API says so), refuses new idle entries, removes
that late subscription and does the same release on a background thread. If the
runtime field is ever missing, the participant still leaves at its deadline.

**Idle marker.** Each process block of the mapped file has a word at offset 96
(`IdleUntil`): 0 while the process is active, the tick at which its idle interval
ends while it is idle, and the start of its drain from then until the slot is
cleared. Only the owning process writes it. The idle checkpoint reads it (slice
S3b) to tell idle peers from peers in use, only for slots that are ready and
whose lock is held; S4's exclusive requester reads it the same way. The word at offset 104
(`ReadOnlyAccess`, slice S3b) is 1 while the process's participant has only
read-only access and never asked for the writer; same reserved bytes, same
compatibility argument, and a build without it reads as a possible writer. The word
at offset 112 (`Leaving`, fix round of review r-linger-onp5) is 1 from the moment the
process's last writable connection starts its idle step until another connection of
the process attaches; same reserved bytes and compatibility argument. Safety never
depends on these words: a peer wrongly counted as idle, read-only or leaving can only
make another process do a checkpoint that the lease scan, the fence and main keep
safe. The bytes are reserved and zero in ABI 2 (claiming a slot zeroes the
block) and no earlier build reads them, so the layout keeps its envelope, version
and capability bits: a non-zero optional capability would make every existing
ABI-2 peer refuse the map.

The stamp is taken when the last reference is released, so a change to the files
made while a `LiteDatabase` was still open (before `Dispose`) is part of the stamp
and is not detected; changing files under an open database is unsupported.

A same-process Direct or legacy-family open waits up to 5 s for a close that
began from idle, before it takes any process-wide or admission lock; a close that
began from an ordinary last release is still refused at once, as before linger.

**Lifetime.** The process participant moves from active to idle after its last
facade and escaping result release, then to closing when its interval ends (the
process-wide ticker), then closed. An eligible open atomically cancels idle
expiry and reuses the participant. Closing cannot be cancelled: same-file openers
wait for storage and native admission teardown before constructing another
participant. Ticker evaluations, cap evictions, explicit release, process exit and
reopen race through one lifetime gate.

**What is retained.** The participant, its mapping and native admission, and at
most one parked connection without writer tenure ("Connection reuse" below). An
idle read cache survives only under its existing invalidation protocol. Writer
tenure follows the existing pressure and hold rules; linger never reserves
cross-process WRITE. Commit acknowledgement still requires a covering sync when
durable commits are enabled: linger changes no durability promise.

**Scope of the setting.** `SharedLinger` applies only to ABI-2 physical-file
Shared; legacy, caller-stream and fallback paths are unchanged. Read-only
participants linger under their existing byte-preserving rules. Settings are
captured before the participant is published; facade callbacks are never reused.
Incompatible settings evict an idle participant and are still refused against
active facades and results.

**Release.** `LiteDatabase.ReleaseIdle(filename)` and `ReleaseAllIdle()` release
idle participants synchronously; process exit does the same best effort. A release
after a coordinated mismatch runs the existing final-close checkpoint, including
pending WAL work, before closing mapping and admission; a clean one has nothing to
checkpoint. Uncertain fences and recoverable WAL are preserved on failure. Timer
exceptions cannot escape to the runtime, and an explicit release does not hide an
unexpected teardown failure. A cross-process exclusive request ("Exclusive
handoff") is only a hint to give up idle resources: it never grants native
admission or storage access, and active owners and results remain authoritative.

### Exclusive handoff (slice S4)

An operation that needs the database alone and is refused by another process
asks the processes that only linger on it to leave, and waits for them at most
5 s (design Q2, a constant). A process in use is never asked: the refusal stands
at once, as before linger. Four operations ask: a Direct open, a legacy-family
Shared open (one-file off: an explicit override or caller streams), maintenance
in a mapped participant (`Rebuild`, upgrade, auto-rebuild), and the offline
upgrade of legacy coordination remnants. Final close and WAL truncation do not
ask; they yield as before, and an idle peer leaves on its own when another
process commits (S3b). The read-only legacy fallbacks keep their own refusals.

**The request word.** `ExclusiveSequence` at control offset 1040 of the mapped
file is a counter, in reserved bytes that are zero in ABI 2 (no envelope,
version or capability change). A waiting requester increments it; an idle
participant reads it when its idle interval begins (also when it keeps its
stamp) and leaves at the first tick at which it differs. A counter has no clock:
a value left by a dead requester is just the value the next idle process reads.
A drain started by a request opens no storage unless the content words moved
too, and never runs the post-detach sweep: the requester holds the coordination
lock (DMS) or the bootstrap mutex while it waits, and opens and recovers the
files itself.

**The requester.** It first tries the operation as before; success touches
nothing else. On a refusal by another process:

1. A requester that is not a participant opens `-shm` (on macOS also its lock
   file) without creating anything, takes the bootstrap mutex (waiting within its
   deadline through the polling helper on platforms where named mutexes are file
   locks), then shared DMS without waiting, and maps the file at its current
   length. It keeps the map only for a Ready authority with equal, valid
   envelopes and the declared length; otherwise it drops DMS before the bootstrap
   mutex and the refusal stands after one more try. Nobody can reset, resize,
   rekey or retire the map while shared DMS is held, and a Shared opener that
   arrives meanwhile attaches to it as to any live authority. Maintenance is
   already a participant and skips this step.
2. It scans the live slots (Ready and liveness byte held; a marker on any other
   slot is ignored). Any live peer with a zero idle marker: the refusal stands at
   once. No live peer that lingers: the refusal stands.
3. Every live peer lingers: every 5 ms it increments the counter and retries the
   operation. It gives up when a peer is in use again (an opener there won), when
   every live idle peer is overdue (its interval ended, or its drain began, more
   than 2 s ago: frozen or slow), or at the 5 s deadline. The last two throw the
   same exception type as the refusal, with a sentence naming the peer's process.
4. When the last idle peer's slot is gone but the operation is still refused, it
   retries through a release tail: a leaving participant clears its slot and
   drops DMS before it releases native admission, and on Windows a byte-range
   lock outlives its close. The tail is 250 ms, 1000 ms on Windows (unmeasured
   until hosted runs report it); after it, another owner got there first. A
   refusal with no live idle peer also takes the tail when a slot that is no
   longer live carries a marker from the last 5 s and not in the future (a
   leaver's drain start); a future marker (a peer that died while idle, another
   boot's clock in a reused map) does not.
5. It keeps its map and shared DMS until the request ends, unmapping before it
   drops DMS. Success is only ever the native operation succeeding.

Maintenance additionally checks, after a peer was asked, that no other process
still holds native admission (its own shared admission is converted to
exclusive without waiting, and back), because the replacement that follows a
`Rebuild` needs native admission alone. A Direct open runs the request before it
takes the process-wide Direct host registry, so a wait never blocks Direct opens
of other databases in the process.

**After a handoff** the authority is left Ready with no participant: the idle
peer could not retire it while the requester held DMS. The next Shared first
opener takes the reuse path and validates storage independently, as after a
crash.

**What an exclusive opener observes.** A peer in use: refused at once. Peers that
only linger: success after about one tick and a storage-free drain. A frozen
peer or a drain longer than 2 s: refused about 2 s after the peer's deadline or
drain start, at most 5 s. A .NET Framework or netstandard2.0 process cannot ask
(the mapped stack is .NET 8 and later only) and is refused until the interval
ends (design Q8).

Tests: `SharedLingerExclusiveSequence_Tests` (the idle side),
`SharedLingerExclusiveHandoff_Tests` (X1-X5, X8, X9, X12, the legacy-family open
and the offline upgrade, with a requester child) and
`SharedLingerExclusiveRaces_Tests` (X6, X7, the release tail, the deadline,
maintenance and native admission, the Direct registry). The same-process wait
for a close that began from idle (X10) is covered by `SharedLingerContainment_Tests`.

### Connection reuse (slices S5, S6)

A `LiteDatabase` opened from a Shared connection string holds its connection
through a lease (S5). When that database is disposed with no call in flight, the
lease may **park** the connection in its participant instead of disposing it
(`SharedEngine.ReleaseFromLease`, `SharedMemoryReaderTable.TryPark`). One slot per
participant.

**When a connection parks** (design 6.2). The idle step runs first, exactly as in
`Dispose`. Then the connection must be quiescent: no call, retained read, open
result, explicit transaction, phase-4 handle or deferred `Dispose`; native
admission valid; no caller stream or `ReadTransform`. Its writer tenure ends now
(a non-forced end, as at its idle limit), so no main, WRITE, core or holder thread
survives. Last, the participant must enter the idle state with a valid stamp while
this connection's facade holds its only reference. The facade's reference then
becomes the idle reference: a parked connection holds **no** participant
reference, so maintenance's facade count and the final close never see it. Any
refusal closes the connection exactly as `Dispose` would; a stamp the refused park
already captured and refused is not captured twice, and Dispose's one bound covers
the tenure wait of the refused park.

**Adoption** (design 6.3). `ConnectionString.CreateEngine` looks the opener's
canonical path (symlinks resolved, the volume's own case: `DatabaseFileIdentity.CanonicalPath`)
up in the participant registry, whose key is the same canonical path. So every spelling
of one file adopts its parked connection: a linked directory (the macOS temp directory
`/var` is a link to `/private/var`), a linked file, or another case on a
case-insensitive volume. A path that cannot be canonicalized is not reused, and an
alias with a WAL of its own is left to the cold open, which refuses it. Before S8 the
lookup used `Path.GetFullPath`, and a path through a link re-attached on every open.
The opener's settings fingerprint (`EngineSettings.LingerFingerprint`)
must equal the parked connection's: every `EngineSettings` property is compared
(the password in memory, the filename as its canonical path), refuses a fingerprint when
set (a delegate, stream or resource), or only exposes another compared property; a
reflection test keeps that list complete. Then the files are validated as for any
reuse of an idle participant (4.2), plus the identity of the file at the opener's
path against the participant's native admission, and the writable-opener rule
(unreadable fast-read status or a remote writer owner releases the participant).
The adopted connection starts with fresh per-connection diagnostics.

**Eviction.** An opener with other settings reuses the participant and disposes
the parked connection outside every gate. Everything that ends the idle state
(the tick at the deadline, moved content words, an exclusive request, the cap,
`ReleaseIdle`, a local exclusive open, exit and unload) takes the connection out of
its slot (T3) and disposes it before the close releases anything (T4). A parked
connection refuses every call. A later release of the lease that parked it returns
without touching it.

Tests: `SharedLingerParking_Tests` (engine identity for read-only and writable
reopen, the settings matrix, the password, P1 forced and unforced, P4, eviction
before the final close, X9 with a parked sibling, local and remote exclusive opens,
an overwritten file, refusals) and `SharedLingerFingerprint_Tests` (the reflection
test), and `SharedLingerCanonicalPath_Tests` (linked directory in
both orders, linked file, a link retargeted to another file, an alias with its own
WAL, case variants by volume).

### Phase 4 transaction handles (slice S7)

- **Begin through the lease.** `LiteDatabase.BeginTransaction` begins a Shared
  handle through `SharedConnectionLease.BeginHandle`, under the lease's ordering
  rule. A released lease refuses the begin, so it never begins a handle on a
  connection that another database has adopted.
- **An open or abandoned handle blocks parking** (rule 4 of design 6.2). An open
  handle keeps its lease on the connection. A handle whose release failed after it
  left the connection still has its tenure bound to the pin. The park's tenure step
  cannot end that pin, so it refuses at once and the connection closes as `Dispose`
  does, without waiting.
- **`Dispose` always releases the engine** (design 8, D8). `LiteDatabase.Dispose`
  settles its handles (each active one is rolled back) in a `try` and releases the
  engine in the `finally`. When settling threw, the failure surfaces, and the lease
  disposes its connection for real (`DisposeWithoutParking`). The participant is
  released, and a reopen constructs a fresh connection. Closing from inside an
  executing handle operation is still refused before any state changes, and the
  database stays usable (phase 4).
- **Nothing of a handle reaches an adopter.** A kept handle of a disposed database
  has been rolled back and refuses every call. Error 141 lives on the participant:
  the refusal and the rollback are the same before and after adoption.

Tests: `SharedLingerHandles_Tests` (the five tests of design section 8, an
abandoned handle's tenure, and a begin through a released lease).

### Other guarantees

Final close verifies the physical file identity before it opens writable
checkpoint storage, so a POSIX-unlinked file stays deleted and a replacement
database stays byte-for-byte unchanged. An idle writable participant with
unreadable read status or a remaining remote writer owner is released before a
fresh protected bootstrap: retained bootstrap state cannot certify recovery after
a peer died. No caller stream or `ReadTransform` target enters a shared cache.

## Qualification

Default-on was gated on:

- the S8 read gate above, on all three OSes;
- the writer criterion above (linger on within noise of linger off);
- the focused linger suites (`SharedLinger*_Tests`, about 400 tests including
  failing-first regressions for every slice) and the Shared suites with the default on;
  tests that describe the linger-off path pin `shared linger=0` and have a default-on
  twin (`SharedConnectionLease_Tests`, `SharedRequestAdmission_Tests`,
  `SharedOneFileMixedAccessClose_Tests`);
- hosted CI, Full CI with handle and macOS qualification, both P1 safety workflows
  and the P3 Windows mapped stress workflow on the exact head of the switch.

Not qualified: a .NET Framework or netstandard2.0 process cannot ask a lingering
process to leave (design Q8); physical-device power loss is bounded as for the rest
of one-file Shared.
