# Shared one-file linger

## Design (P5-SHARED-LINGER)

The owner chose default-on linger on 2026-11-09. Until the final slice of the
linger design (v2, slice S8) `SharedLinger` defaults to `0` (off) on
`EngineSettings` and `ConnectionString`; a positive value in milliseconds, or
`shared linger=<ms>`, opts in. This WIP is not integration-qualified; exclusive
handoff is a later slice. No performance measurement or qualification is claimed.

## Containment (slice S1)

A participant lingers only while its database is clean: the WAL is empty or
absent, no writer tenure or recovery owner is set and the fence is even, and the
data file carries the checksummed header marker. A write request therefore closes
synchronously, as with `shared linger=0`, until the idle checkpoint (S2) exists.

Entering idle records a stamp: data-file identity, length, modification time,
change time (Unix `st_ctim`, Windows `ChangeTime`),
the first 16 KiB of the file (the plain header page, or an encrypted file's
preamble and encrypted header page; the header holds the WAL salt every
truncation rotates), `-shm` identity, and the content words (committed version,
structural, reuse and reset epochs). The checksum marker is read from the
logical header, through the decrypting stream for encrypted files. Every reuse
of an idle participant and its drain compare the files at the path with the
stamp. A moved content word is a coordinated mismatch: the participant drains
through the existing final close and the opener bootstraps fresh. The writer
epoch and fence are not compared, so another process attaching or holding
tenure without committing does not end the idle state. Any other difference, a
non-empty WAL, or a probe that fails is a foreign mismatch: the drain disposes
caches and releases mapping and admission without opening storage or retiring
the authority, and the opener bootstraps from the files as they are now. A drain
whose stamp still matches opens no storage either: like a read-only participant's
final close it only retires the authority under exclusive DMS, so a zero-length
`-log` present at idle is left for the next writable close to remove.

The stamp is taken when the last reference is released, so a change to the files
made while a `LiteDatabase` was still open (before `Dispose`) is part of the stamp
and is not detected; changing files under an open database is unsupported.

A same-process Direct or legacy-family open waits up to 5 s for a close that
began from idle, before it takes any process-wide or admission lock; a close that
began from an ordinary last release is still refused at once, as before linger.

The process participant moves from active to idle after its last facade and
escaping result release, then to closing when the timer expires, then closed.
An eligible open atomically cancels idle expiry and reuses the participant.
Closing cannot be cancelled: same-file openers must wait for storage and native
admission teardown before constructing another participant. Timer callbacks,
explicit release, process exit and reopen race through one lifetime gate.

Idle retention keeps the participant, authority mapping and native admission.
Retaining an engine is a separate lifetime edge: an idle read cache may survive
only under its existing invalidation protocol; a writable engine cannot be
transferred between facade owners without transferring and validating ownership.
Writer tenure must obey the existing pressure/hold rules, including while idle;
linger must never reserve cross-process WRITE for its full interval. Retaining
only the mapping is an intermediate implementation, not the full performance
objective. Commit acknowledgement still requires a covering sync when durable
commits are enabled. Linger changes no durability promise.

Expose `SharedLinger` in milliseconds on `EngineSettings` and `ConnectionString`
(`shared linger=0` disables it). Apply only to ABI-2 physical-file Shared;
legacy/caller-stream/fallback paths stay unchanged. Read-only participates using
its existing byte-preserving rules. Incompatible settings may evict an idle
participant, but must still reject a mismatch against active facades/results.
Capture settings before publishing the participant; never reuse facade callbacks.

`LiteDatabase.ReleaseIdle(filename)` and `ReleaseAllIdle()` synchronously release
idle participants. Process exit performs the same best-effort cleanup. Release
must run the existing final-close checkpoint, including pending WAL work, before
closing mapping and admission. Preserve uncertain fences and recoverable WAL on
failure. Timer exceptions cannot escape to the runtime. Explicit release must
not silently hide an unexpected teardown failure.

Cross-process exclusive requests must use the mapped wake/request protocol,
with a renewable bounded request, and wait at most TIMEOUT. Direct open,
maintenance/Rebuild, offline upgrade, final close and exclusive DMS conversion
must request release from idle peers before claiming exclusivity. A request is
only a hint to relinquish idle resources; it never grants native admission or
storage access. Active owners/results remain authoritative. Native admission
must not wait for a timer that needs the same process gate; bootstrap/main/DMS
lock order must also allow a releasing peer to finish final-close work. Process
death expires requests and releases OS locks; stale requests must not reserve
access. Existing ABI-2 peers without linger continue to work.

Phase4 handles retain the same ownership that they do today. Neither a live
handle nor a cursor counts as idle. Completion/rollback must precede idle
publication. Same-thread foreign-facade error 141 remains unchanged. Merge into
phase4 only after handle/cursor/disposal interleavings are tested there.

On Windows the file can remain open briefly after Dispose. Before immediate
File.Delete, replacement or external offline work, call ReleaseIdle(filename)
after disposing every owner, or use shared linger=0. Test helpers must do this
explicitly; do not loosen deletion/recovery assertions.

## Qualification gate

Before enabling a nonzero default or merging into phase3: failing-first reuse
(identity/counter), expiry, zero, mismatch, read-only and each release trigger;
real-process Direct/Rebuild handoff, exit and crash/recovery; pending-WAL final
checkpoint; live cursor/handle and 141 tests; request/expiry/reopen forced races.
Run the request harness pinned at 93464f2c1 before/after on all three OSes with
1/4 processes, then full CI, both P1 safety workflows and Shared stress on the
exact phase3 head. Preserve both parents' safety-registry leaves on merges.
Missing safety evidence blocks default enablement and upward integration.

## WIP implementation status (P5-LINGER-CORE)

Retention and the public settings/release API now compile in production. Both
ProcessExit and AssemblyLoadContext unloading release idle participants best
effort. Local Direct and legacy-family opens synchronously release idle mapped
participants before acquiring native admission. Active participants remain
exclusive to their existing family.

Read engines reuse the participant cache, retaining its existing version/storage
fence checks and generation leases during use. An idle writable participant with unavailable
read status or a remaining remote writer owner is released before a fresh
protected bootstrap; retained bootstrap state cannot certify recovery after a
peer dies. Read-only-first bootstrap does
not certify writable recovery: its buffered read engine can instead be retained
under main and reused under main only if writer tenure, control sequence and
structural/reuse/reset epochs are unchanged. No caller streams or ReadTransform
targets enter either shared cache. Expiry closes caches before the existing
final-close checkpoint and admission teardown. Final close verifies the physical
file identity before opening writable checkpoint storage, so a POSIX-unlinked
file stays deleted and a replacement database remains byte-for-byte unchanged.

Writable cores still close before their writer tenure ends. They bind immutable
tenure state and facade-owned storage handles; transferring those cores requires
additional ownership work and is not claimed here. Engine reuse evidence covers
read engines. Phase4 handles are absent from this phase3-based checkout; handle
interaction remains unqualified until integration into Phase4.

The focused tests and evolving results are recorded in
`/tmp/litedb-proto/phases/p5-linger-core.md`. No complete-suite, cross-platform,
performance or cross-process exclusive-handoff qualification is claimed before
the corresponding evidence passes. Do not integrate this WIP while those gates
remain open.
