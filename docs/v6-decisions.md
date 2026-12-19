# LiteDB v6 decision register

Every product decision made while preparing the v6 stack: the five stacked PRs [#3131](https://github.com/litedb-org/LiteDB/pull/3131), [#3132](https://github.com/litedb-org/LiteDB/pull/3132), [#3146](https://github.com/litedb-org/LiteDB/pull/3146), [#3147](https://github.com/litedb-org/LiteDB/pull/3147) and [#3174](https://github.com/litedb-org/LiteDB/pull/3174).

Each entry records:
- **who decided:**
  - *owner*: the maintainer decided explicitly;
  - *delegated*: the maintainer asked the orchestrator to pick.
- **why**;
- **what would change our mind**.

Change an entry by editing it and adding a dated line under "History".

## Open, decided by delegation on 2026-12-18 (review these first)

| ID | Decision | Why | Revisit when |
|---|---|---|---|
| D-01 | One-file Shared stays the default on qualified platforms **if** the namespace split (two processes on one host using different `-shm` files for the same database, for example through per-container bind mounts) is detected and refused. If the fix can't make that split fail closed, one-file becomes **opt-in on Linux** for v6, and stays the default on Windows and macOS. | It is the safe, fast protocol for the common single-host case. The split only happens with per-namespace `-shm` files (containers, bind mounts), and must never fail silently. | User reports from container deployments. (The condition is met: the split is refused; see History.) |
| D-02 | Shared linger stays **on by default (1000 ms)**. | It is what brings Shared reads and inserts to parity with 5.0.21 or better. The costs are documented: `File.Delete` fails on Windows during the interval, `ReleaseIdle` must be called before copying the bare `.db`, and with non-durable commits the `.db` is completed at release. | Issue reports about delete/move failures or surprise file locks. If they are common, switch to 0 and make linger opt-in. |
| D-03 | Checkpoint modes **2 and 1 are experimental**. Choosing them requires an explicit experimental opt-in; mode 4 stays the only default. | Mode 2 is as safe as mode 4 against power loss, but weaker against media damage, and older pre-release v6 builds mishandle an interrupted mode-2 copy. Mode 1 is only safe against a process crash. | After a device-level power-cut campaign (D-09) and one release of field use. |
| D-04 | Non-durable inserts with `shared linger=0` are slower: 6.3x Linux and 3.9x Windows against 5.0.21, previously 3.7x and 1.4x. **Accepted.** | `linger=0` means "Dispose closes everything now", so completing the `.db` at close is the correct meaning. Skipping it would silently change that contract. | If users need fast non-durable inserts without linger, add an explicit opt-in (D-05). |
| D-05 | `Checkpoint On Close=false` (keep the WAL at close, checkpoint by size only) is **not added in v6**. | It adds another durability-adjacent setting while defaults are still being settled (issue [#3180](https://github.com/litedb-org/LiteDB/issues/3180)). Linger already removes most close checkpoints for Shared. | Feedback on [#3180](https://github.com/litedb-org/LiteDB/issues/3180), or Direct-mode open/write/close loops reported as slow. |
| D-06 | Adaptive parking (stop parking after repeated voided parks when two processes alternate non-durable writes) is **deferred** to after v6. | It is niche: non-durable writes with several processes alternating. The trade-off against single-process gains (Linux 3.9x to 1.9x, Windows 1.5x to 0.8x) is already positive. | Reports of multi-process non-durable write workloads. |
| D-07 | [#3154](https://github.com/litedb-org/LiteDB/issues/3154) (data pages carry no database identity): **narrow the v6 threat model.** Substituting or splicing files by an operator or attacker is out of scope; crash and torn-write recovery stays in scope. Real page or WAL identity needs a format change, so it moves to v7. | A sound fix needs a format change. v6 keeps 5.0.21 file compatibility. | Planning the v7 format. |
| D-08 | Performance gating: add a **v6-durable regression gate** (v6 durable against the previous v6 durable baseline) as a follow-up. The comparison with 5.0.21 stays non-durable against non-durable. | Gating durable against 5.0.21 compares unlike things (see D-12). A regression gate stops durable speed from silently getting worse. | When the follow-up lands. |
| D-09 | Device-level power-cut testing, such as a Linux dm-log-writes/dm-flakey replay campaign, is a **follow-up after v6**, not a merge blocker. | Hosted CI cannot cut power. The existing simulated power-loss and fault suites cover the protocol. | Before marking checkpoint modes 2 and 1 non-experimental (D-03). |
| D-10 | Transaction handle `Close()` is **bounded like Dispose**: 10 s, then the overdue event. If no safe bound exists, the unbounded wait is documented instead. | It makes Dispose behave the same everywhere, and a hung callback must not hang shutdown forever. | Implemented in phase 4 ([#3147](https://github.com/litedb-org/LiteDB/pull/3147)): Dispose returns at 10 s and raises event 5 (see [lifetime.md](transaction-handles/lifetime.md)). Disposing a caller-owned engine directly still drains without a bound, as documented there. Revisit on reports of hangs in that path. |
| D-11 | The **independent maintainer review** stays a merge requirement. Agent reviews are evidence, not approval. | External review recommendation. | Never. |
| D-23 | A Direct file open is **not refused because of the filesystem or the CPU architecture**. On storage or a platform that native admission does not qualify (FUSE, NFS, SMB, 9p such as WSL `/mnt/c`, virtiofs such as Docker Desktop, ZFS, exFAT/FAT, 32-bit ARM, x86 Linux, other Unixes), Direct opens as dev and 5.0.21 did: without native admission or a process host, keeping only the runtime's best-effort file-sharing locks, the path a custom `DataStream` engine already takes. `$database.nativeAdmission` reports `off`, with the reason in `nativeAdmissionOff`. Legacy Shared keeps its named mutex without native admission there; Shared one-file still requires qualification (an explicit request refuses, the default falls back to legacy). Guarantees on qualified storage are unchanged. A refusal that remains names another process only for a real lock conflict, and a refused create leaves no file. | 5.0.21 and dev open these files; refusing them broke upgrades with no opt-out (final review FR-FA F1). Native admission's guarantees need OFD/LockFileEx semantics only qualified platforms and local filesystems provide. | Reports of corruption from two writers on unqualified storage, which native admission would have refused; then consider an explicit opt-in to refusal or a warning event. |
| D-24 | **Read-only Direct openers in different processes coexist**, as in 5.0.21. They are still refused while a writable Direct or a Shared participant holds the file, and they refuse both: read-only Direct shares the admission byte and probes a Shared-participant byte (admission + 5) that only Shared participants hold; writable Direct holds admission exclusively. | Several read-only processes on one database (reference data, reporting tools, second instances) worked in 5.0.21, and refusing them protected nothing (FR-FA F2). | A need for read-only Direct next to a writer, which this keeps refused. |

## Earlier owner decisions

| ID | Date | Decision |
|---|---|---|
| D-12 | 2026-12-16 | Performance against 5.0.21 compares like with like: v6 non-durable (`DurableCommits=false`) against 5.0.21. Durable cost is reported separately. |
| D-13 | 2026-12-16 | The `bulk_insert_100k` gate limit is 1.20x (was 1.10x). Every other gated limit is unchanged ([#3145](https://github.com/litedb-org/LiteDB/issues/3145)). |
| D-14 | 2026-12-16 | Sign-off on the stack. Nothing merges to dev or main until the owner says go. |
| D-15 | 2026-12-17 | Checkpoint protocol choice 4 / 2 / 1 syncs. 4 is the default (see D-03 for experimental status). |
| D-16 | 2026-12-17 | Durable-by-default goes to a call for participation ([#3180](https://github.com/litedb-org/LiteDB/issues/3180)). The current default stays durable until that is decided. |
| D-17 | 2026-12-17 | Q1: a non-durable writer repairs its own opted-out fence at the end of its tenure. Q2: linger with a synced, non-empty WAL. With non-durable commits, the last leaver's `.db` completion moves from Dispose to the release of the lingering participant. Document `ReleaseIdle` before copying or moving the bare `.db`. |
| D-18 | 2026-12-17 | Open/close at about 2x of 5.0.21 on Linux and macOS is accepted. The remaining cost is safety re-checks. |
| D-19 | 2026-12-17 | v6 ships as one release; it is not split into smaller releases. |
| D-20 | 2026-11-07 | [#3134](https://github.com/litedb-org/LiteDB/issues/3134) option B (4 to 3 syncs, a recovery-format change) is deferred to a later v6.x. |
| D-21 | (phase 3) | Legacy Shared protocol is kept in v6 and removed in v7: "Keep legacy for v6 but yeet in v7". |
| D-22 | (phase 4) | Q1 "Throw 141" for conflicting same-thread legacy ownership. Q2 "Reserve writer" for the whole lifetime of a Shared handle. Async/await is out of scope for v6. |

## Orchestrator decisions during release prep (non-blocking, recorded for traceability)

| ID | Decision |
|---|---|
| O-01 | The Windows early WAL flush (perf round 2) was dropped. It was unnecessary at the 1.20x limit and regressed Windows single insert. |
| O-02 | Mode 2's weaker handling of media damage (next to H0 or the final header) is accepted and documented. See D-03. |
| O-03 | The two-process non-durable alternation regression (Linux 3.15x to 3.59x) is accepted as inherent to Q2. See D-06. |
| O-04 | A stack update on 2026-12-18 was promoted despite an intermittent failure in `SharedLingerOptedOutLog_Tests`. The same code was already on phase 5. Triage found a test race, not a product defect: the test assumed its participant's drain was the only one leaving, while a peer with `shared linger=0` could leave in the same window, which the linger contract permits. The test now waits for the peer to exit before the participant evaluates its idle state. |

## History
- 2026-12-18: register created. D-01 to D-11 decided by delegation.
- 2026-12-18: D-01 kept the one-file default, because the namespace split is now refused (namespace split fixed: an opener using a different `-shm` file for the same database is refused, and on Linux so is a per-file mount of `-shm`, `-log` or `-lock`). D-10 implemented (event 5).
- 2026-12-18: D-23 (no refusal for unqualified filesystems or platforms) and D-24 (read-only Direct processes coexist) decided by delegation after the final reviews.
- 2026-12-19: recorded, no decision changed. A database created by 5.0.21 on read-only media (squashfs, a read-only share, an ISO) opens in v6 only with `legacy index scan=true`; without it v6 refuses ("Database index ordering/collation requires migration"), because it cannot migrate the file there. This comes from dev's index-collation migration, not from native admission, so D-23 does not change it. It is documented in the [migration guide](migration-v6.md). Files created by v6 open on read-only media without the option.
