# Mapped Shared ownership transitions

Mapped and legacy Shared use the same native data admission as Direct; see
[Direct native admission](direct-process-host.md#native-admission), including the
restricted Darwin read-only fallback. Both Shared modes publish shared admission
before checking the Unix read-only Direct marker at admission + 2. Only then do
they claim their family byte (+ 1 legacy, + 3 mapped) and probe the opposite
family. This permits compatible Shared peers while excluding Direct and mixed
Shared families. The mapped family must never occupy the read-only marker byte.
Stop all participants before switching protocol families. The first writable
default open can retire recognised offline legacy sidecars; see
[default and upgrade rules](shared-one-file-prototype.md).

The Direct host registry and its per-host lifecycle gate own Direct facade
cleanup, maintenance and final storage close. Mapped Shared keeps its separate
per-identity participant gate; internal cores bypass Direct host attachment.
Final participant release closes retained results/cache and mapping/slot/DMS
before native admission. A closing participant cannot be replaced until its
actual teardown completes. Neither registry holds a global publication gate
while waiting for final teardown of one file.

The mapped identity key cannot currently change while a participant is live:
explicit rebuild and file-replacing upgrade/auto-rebuild are refused before
replacement. Enabling those operations requires stable admission-entry registry
keys and a participant maintenance gate before any replacement can be published.
Legacy Shared has no retained core registry: main serializes rebuild with peer
operations, and idle peers reopen the current files rather than reusing a stale
core. Native admission retains the same entry across replacement for those peers.
`SharedOneFileRekey_Tests` checks all four legacy native rekey stages, repeated
plain/encrypted rebuilds, live peer visibility and cold indexed payloads; it also
checks every mapped replacement refusal without data/WAL mutation.

The participant-local transaction lease, named main mutex and native WRITE byte
have nested lifetimes. Main orders every writable core, including recovery and
teardown. WRITE protects the entire writable core tenure, not just its explicit
transaction. A pin may keep that core after a transaction finishes; its holder
can drain independently of the calling thread. A committed leased snapshot owns
its exact reader generation and can continue without main or WRITE.

The transaction transition is:

1. **Idle → reserved.** `BeginTransCore` reserves a generation-tagged local lease
   before waiting for native main. The reservation stays in that call's local
   variable. It is not published in the facade that an old holder is cleaning.
   A repeat Begin on the same actual `Thread` borrows the active reservation.
2. **Reserved → active.** After native acquisition and a successful core Begin,
   publish the reservation with the transaction's actual `Thread` and retained
   native recursion or pin hold. A false Begin is a join: it returns the call's
   use and any new reservation, leaving the surrounding transaction intact.
3. **Active → ending.** `EndTransaction` captures the exact lease and native hold,
   clears facade transaction state, then returns the hold. A `finally` returns
   the captured local lease and pulses queued local waiters. Repeated or stale
   disposal cannot release another local generation.
4. **Ending → idle.** The final core use closes storage, publishes a healthy
   fence or leaves an uncertain fence, and releases WRITE in either case. Native
   main remains held through that teardown and only then admits a successor.
   Operations reconcile an inner implicit abort or Stop before returning their
   extra native use, including legacy Shared's same-thread refusal lease and
   native transaction hold. Initial and streamed query failures reconcile too.
   Every end of a facade transaction (completion, reconcile, abandon, dispose,
   pin close) claims its state in one step under one lock, and a reconcile
   checks and claims in that same step, so the hold is returned once whoever
   ends it. On phase 3 the lock is defence in depth (only the owner thread can
   return a hold); it matters for enders that are not the owner thread, such
   as transaction handles that share the pin's hold count. A reconcile claims only where it can return the hold: a legacy
   transaction's hold is its owner's mutex recursion (another thread cannot end
   it), so a result read or released on another thread, including by the
   abandoned-result reaper and inside the owner's Commit, Rollback or failed
   operation, leaves the transaction to the owner. The owner's completion or
   next operation ends it; a Rollback of a transaction the core already
   discarded rolls back nothing. Owner-exit cleanup ends it if the
   owner thread is gone. The former core may already be closed when the call
   fails. Legacy owner-exit diagnostic markers remain until the next opener,
   while their refusal lease is released during owner-exit cleanup.
5. **Abandon.** Ordinary owner-exit and pin-holder cleanup close their core while
   native main is still owned. Both run the same terminal transition in `finally`.
   They have already drained the native use count, so they do not return an
   additional recursion. Local waiters also periodically recheck the retained
   actual `Thread` object; a dead reservation can never depend on a future caller
   entering the gate. Native main and actual WRITE acquisition still precede any
   successor storage access.
6. **Dispose.** Refuse new operations, drain admitted work, close the core and
   WRITE, then release the facade's participant reference and data admission.
   Dispose from a running pinned callback requests a forced drain and transfers
   this entire sequence to the holder. It must not detach `SharedMemoryReaders`
   while the holder still needs its table to release WRITE. Cleanup failures
   cannot skip terminal lease release or the remaining facade resource releases.
   Reentry from an executing teardown callback refuses before changing state.

Retained streaming results extend call admission through every `Read`, including
transforms executed after `Query` returned. A pinned holder waits for these reads
before closing its core, independently of transaction/result holds that a forced
dispose can invalidate. Dispose invoked inside an ordinary admitted callback
defers cleanup to that thread's outermost call exit. A pinned callback transfers
cleanup to its holder. In both cases the callback and underlying read return
before teardown starts. Stale results fail their native generation/pin check and
cannot enter a successor core. Holder teardown waits only for retained reads;
unrelated facade calls may already be waiting for that holder to release main.

<a id="what-dispose-guarantees"></a>
**What `Dispose` guarantees.** With Shared linger on (the default, 1000 ms) the
last connection's `Dispose` parks the participant instead of closing it: it
returns after the writable leaver's checkpoint, with no writer tenure, main
mutex or WRITE lock held, and the final close below runs when the participant is
released (end of the interval, `LiteDatabase.ReleaseIdle`/`ReleaseAllIdle`,
process exit, or another process's request; see
[Shared linger](shared-one-file-linger.md)). The rest of this section describes
the final close itself; it is what `Dispose` waits for with `shared linger=0`,
and what `ReleaseIdle` waits for otherwise. When the last connection's
`Dispose` returns with linger off, within its bound, the participant's final
close has finished on the calling thread: checkpoint and retirement as the
final-close rules allow, then slot, DMS, mapping, native admission and every
handle released. Dispose gets there by
waiting, under one bound (`DisposeCallWait`, 10 s), for the connection's own
writer work on other threads:

- every pin of the connection whose close has started, including a writer tenure
  that ended on its own (for a waiter, on its limits) and is still releasing on
  its holder thread: that holder releases main first and its participant
  reference afterwards;
- every operation of the connection still waiting for the writer on another
  thread, at the connection's own ownership gate (behind another thread of the
  connection, including the disposer's own open transaction), at the turnstile
  or at main. Its wait gives up (polled every 20 ms) and the call fails with
  `ObjectDisposedException`, as any call after `Dispose`; its writer request and
  ticket are withdrawn and the turnstile is released, so no writer keeps yielding
  to it;
- calls admitted before `Dispose` started.

A `Dispose` made from inside one of the connection's own calls or callbacks is
completed by the outermost call: that call returns only after the close. A second
`Dispose` on another thread returns only after the first has finished. Not
waited for: a pin holder's own thread (code running there cannot wait for
itself); a `Dispose` inside the holder's teardown frames is refused
(`InvalidOperationException`, as any reentry there). A second `Dispose` does not
wait for the first where the first may be waiting for it: from a thread still
acquiring the writer for this connection (a caller stream callback while a pin's
core opens) or from inside one of the connection's core teardowns (a result's
close checkpoint); it returns at once. Both Shared families
behave the same; the lease-file family's pins hold no participant reference, so
only the deferred and waiting-operation cases apply there.

Past the bound `Dispose` returns without an error and raises the `LiteDB.Shared`
warning event `DisposeCloseOverdue` (id 3: file, milliseconds waited). The
participant then stays attached until that work ends, and the final close runs
on its thread. Meanwhile a Shared open attaches to the participant and an
in-process Direct open is refused with a message that names this process.

What the caller can rely on once the last `Dispose` returned with `shared linger=0`,
or once `ReleaseIdle(filename)` returned after it:

- Linux and macOS: this process holds no descriptor, mapping or OFD lock of the
  database files. An in-process or cross-process Direct open, a copy, move or
  delete succeeds.
- Windows: the same for this process; its byte-range locks go when its handles
  close. A process that was killed releases its locks asynchronously after its
  exit, and a third party (a scanner, an indexer) can hold its own handle; the
  engine cannot wait for either. Shared openers wait out a dead process's tail
  where they already wait for a dying holder (DMS, the first opener's WRITE, a
  slot's liveness byte for up to the 500 ms claim deadline). A Direct open does
  not wait and is refused.
- Not covered: with Shared linger on (the default) and no `ReleaseIdle`, the
  participant stays attached while idle by design; the live-pin release wait (`WaitReleased`, a
  forced end of the connection's own live tenure) is not bounded.

Dead-owner handoff can overlap a new reserved call. Cleanup only sees the old
published lease; it cannot erase a successor's pending reservation. The local
generation and native holder generation independently reject stale result/lease
cleanup. Reader ownership and transaction ownership retain `Thread` references;
managed thread IDs are not ownership identities.

Same-thread foreign-transaction refusal belongs immediately before a native
acquisition, including cold pure queries and pin creation. It does not precede
independent mapped snapshot admission or iteration of an accepted committed
snapshot. Another actual thread can wait and resume after completion.

An abandoned main mutex does not establish process death or free WRITE. A
successor must lock the real byte. Every writer retries a held byte for at most
five seconds, with or without an abandonment hint: the owner can have ended while
the system still holds its lock. A byte that stays held still excludes storage
access. Final-dispose checkpoint deliberately defers abandoned recovery to a
later protected open. A timed-out retry owns no WRITE and can be retried after
actual release. A live holder releasing during the window is indistinguishable
from delayed kernel close; this is an exclusivity policy, not liveness proof.

`SharedOneFileSlice7*`, `TerminalTransitions`, `DeferredRead`, `OwnerGeneration`, `ReadOwnership`
and `RetryHandoff` tests discriminate these transitions. `ProductionReuse` kills
real SharedEngine constructors/closures twice at publication, Ready, WRITE and
DMS boundaries; `ReplacementReplay` and `LiveDimensions` cover stale same-path
metadata and live mapping lifetime. See the corresponding SharedOneFile test
classes and the `shared-one-file` contract registry for executable evidence.

The mapped default is qualified on modern runtimes for Windows x64, macOS x64/arm64,
and Linux x64/arm64. These are exception, thread/process death, corrupt-input
and forced-interleaving models. .NET Framework mapped execution remains refused;
these tests do not establish device power loss or whole-path mapped power-loss
fuzz qualification.
Ownership tests must observe the actual native tenure: an ordinary commit or
rollback can leave a healthy mapped core retained. Require and await a real
handoff before asserting WRITE is free or injecting a delayed Stop for a retired
core. Reader-generation oracles cover both transformed protected reads and the
default warm-cache path; enabling warm admission does not relax exact snapshot,
index or unrelated-data assertions.

Transaction handles and supported cross-thread completion are Phase 4 work;
legacy explicit transactions still complete on their creating Thread.

## Phase 3-A writer tenure

A writable mapped facade uses a dedicated native mutex holder from its first
writable open, including legacy BeginTrans. While alone, it retains main, WRITE
and the same core between calls. After 100 ms without an operation, an explicit
transaction or an open result it gives them up unasked, as the pin of the unmapped
path does. The next write opens a core again. Only a running holder thread can
answer a request, so a tenure without an end would let a process that is paused
while idle (a debugger, a frozen container) keep the writer from all others for as
long as it is paused. The limit is far above the pause between two commits of a busy
writer, which keeps its tenure, and it grows with the cost of opening the core (a
large WAL): an owner never spends more than about half its time on reopening. Its
holder thread, which looks for contention every 20 ms, ends with the tenure, so an
idle connection does no periodic work for the writer. A process that is paused within
these 100 ms, or in a transaction, still holds the writer. An idle tenure can move to another
application Thread; a running call, explicit transaction or retained reader still
belongs to its actual Thread. A sibling facade requests a boundary handoff through
the participant; facade callbacks/settings and stale-result generations stay
isolated. The unmapped path retains its previous scoped/pinned behavior.

The existing pin gate serializes operation entry and handoff. It counts at most
eight completed outer operations (therefore no more than eight transactions) or
one monotonic millisecond after observing contention. `SharedWriterTenure`
contains the internal budgets. Contention is a participant that asked: a local
queued caller, an unexpired request record of another process, or a waiter the
holder found queued at the turnstile. An attached process that asked for nothing
is not contention; a busy writer next to idle peers keeps its tenure exactly as a
writer alone does. Reads from the cache make room only for a participant that asked
(a writer request), not for the tenure that is merely there, which can be their own. The budget starts no earlier than the moment the tenure's
core is open and counted: contention seen while the owner is still reopening
the engine starts it then, so a reopen longer than the budget cannot spend it
before the first operation. An owner that has had no operation and no hold for
the whole time budget hands off as soon as contention is seen, instead of
letting the budget run out unused. A budget never interrupts a transaction or a
stream still retaining the writable core. New top-level calls stop entering at
exhaustion; the holder closes under main, ends WRITE exactly once, then releases
main. Mapped tenure close does not checkpoint, including a newcomer wake: the
committed WAL remains authoritative. Storage teardown and healthy/uncertain fence
publication still precede WRITE/main release. Recovery replays the WAL under the
successor's ownership; per-commit checkpoints and the exclusive-DMS final-reference
checkpoint remain unchanged. Stopped cores request forced drain before returning the failing operation;
their odd fence remains until independent protected recovery. Durable group
publication, structural/reuse fencing and reader admission rechecks are unchanged.

Request records use reserved ABI-2 process-block bytes 80 (ticket) and 88 (expiry),
with a shared sequence at control+1032. Each participant serializes local native
acquisitions with a FIFO request queue. A ticket belongs to one process request,
never to the number of local callers. Its transitions are:

1. **Queued:** the call owns a local queue node and a participant reference, but
   publishes no ticket and cannot enter native acquisition.
2. **Published:** the head allocates a fresh global ticket, publishes its 100 ms
   expiry, then wakes holders. One timer renews this request every 25 ms. Younger
   local calls cannot borrow its ticket or pass its native admission.
3. **Admitted:** after observing no older unexpired Ready process request, the
   head rechecks its own expiry after the peer scan; an expired head renews its
   record and scans again. A still-live head enters the native
   turnstile/main wait. The advisory record stays alive
   until that native acquisition returns; only main plus real WRITE permit storage.
4. **Retired:** successful acquisition, refusal, exception or cancellation removes
   this node and clears its record, independently of outstanding local callers.
   The next head publishes its own fresh ticket. A releasing holder queues a new
   request; it cannot reuse a waiting caller's priority.
5. **Expired/renewed:** while its record is expired a request reserves no turn,
   so younger requests may be admitted then. Renewal or a resumed waiting call
   finding its expiry passed renews the record with the request's own ticket: a
   request whose renewal ran late (a starved thread pool, a paused process)
   keeps its place ahead of younger requests that are not yet admitted. Only the
   ticket still stored in the process's own block is renewed; a request takes a
   ticket only at publication, and a retired request's ticket is never reused. A
   dead requester never renews, so its record stays expired. Renewal failures
   withdraw the record and report through the waiting caller, rather than
   escaping a timer callback.

Expiry validation loads the peer expiry before sampling the current upper bound;
normal renewal after the caller's earlier clock sample cannot invalidate an older
request. Expired, dead, not-Ready and genuinely out-of-range records reserve no
turn. Liveness assumes scheduled requesting threads and renewal, and bounded
transactions/retained results. A stalled head cannot authorize younger local
writers. Native turnstile scheduling after advisory admission is still OS owned.
Abandonment always requires actual native WRITE acquisition.

A callback already operating the current core's transaction joins nested
BeginTrans before reserving a new local transaction lease. A pending reservation
may itself be waiting for that callback to release main; waiting behind it would
form a cycle. Sibling facade callbacks still refuse before waiting, and a false
Begin join owns no new explicit lease or completion responsibility.

Every new pinned operation (including nested writes, Begin and retained-core
queries) passes the facade admission under its disposal lock. The pin operation
is taken first to protect that check from teardown and is returned on refusal.
An already admitted call may finish after its callback invokes Dispose; that
permission does not admit another call. Reused write pins also validate the live
mapped authority before touching the core, matching ordinary writable opens.
Disposed mapped participants refuse before native acquisition rather than following
a cleared table reference. Explicit rollback after disposal retains
its existing harmless no-transaction behavior. New pin publication admits under
the same lock. While waiting for local/request priority, facade disposal cancels
admission and unwinds the request's mapping reference even if an older remote
request renews continuously. Native main waits already admitted before disposal
retain the existing drain policy; no cancellation of an OS mutex wait is claimed.

Linux uses shared `FUTEX_WAIT`/`FUTEX_WAKE` on the low aligned 32 bits of
control+1024. Request publication increments the mapped wake sequence before
waking the holder. The holder samples the word, rechecks pressure and waits on
that sampled value, so publication racing wait cannot lose the wake. A 20 ms
maximum wait checks application-owner death; under contention it waits at most
1 ms. This is a scheduling/liveness bound, not a real-time OS guarantee: a
Windows or macOS timed wait can take most of a scheduler tick longer. Local
forced drain wakes the same futex, and so does an operation that ends its own
tenure at a boundary, so the release does not wait for the holder's timer.
At most once per 20 ms the holder also probes the turnstile on its own thread,
as the unmapped pin does. A queued waiter is contention for the rest of the
tenure whether or not its request record is live. A record is renewed by a
thread-pool timer in the requesting process, so it lapses after 100 ms when
that timer does not run (a starved thread pool, a stopped process); the
waiter is then visible only at the turnstile. Every wait for main except the
sole participant's final close passes the turnstile and holds it until it owns
main: operations, cold reads, writer tenures, the first opener, and an attaching
participant from the moment it has claimed its slot and released bootstrap. A stopped or
starved waiter still holds it, so no timer in the waiting process has to run;
a dead one leaves it abandoned, which the probe does not count. The attach
has one limit, counted from its claim, for its request's turn, the
turnstile and main together (see [How long an open waits](#how-long-an-open-waits));
refused, it retires its request. So it is
contention only while it attaches: once validated, an attached participant
that asks for nothing is not. A record republished by renewal after it lapsed
wakes the holder as its first publication did.
The full mapping stays pinned through native holder release and request lease disposal;
both edges retain their own participant reference, independently of facade disposal.

Windows uses an auto-reset named kernel event scoped by the validated authority
UUID, in the `Global\` namespace and open to every account like the named mutexes,
so accounts and sessions of one machine share it. `SetEvent` after sequence publication and `WaitForSingleObject` between
predicate rechecks provide the same retained wake semantics; `WaitOnAddress` is
not a cross-process substitute. macOS uses an authority-scoped POSIX named
semaphore (`sem_open`/`sem_post`/`sem_wait`) with a bounded monotonic timer;
Darwin's inconsistent `sem_timedwait` availability is not assumed. Both signals
are recreated by authority UUID and never rely on unlinking while participants
are live. The signals are only hints. Where the system refuses the named object to an
account (macOS reduces the mode of a semaphore by the umask of its creator, so
usually only the creating account may open it), that process opens the database all
the same and uses an event of its own in its place: it wakes the holder for
requests of its own process, and the holder sees a request of another process at its
next poll, at most 20 ms later. .NET Framework continues to refuse mapped mode. The macOS timed wait
posts the semaphore from a thread-pool timer in the holder's process, so on macOS every
holder-side bound above that relies on the timed wait (the 20 ms un-pressured
wait, hence the probe cadence and a record published without a wake, and the
1 ms pressured wait) lasts until that process's thread pool runs the timer or a
real wake arrives. A publication, a renewal after expiry, a boundary end and a
refused operation all send a real wake.

### How long an open waits

`new LiteDatabase` waits for other processes at two places. Both use the operation
timeout of the database, its `TIMEOUT` pragma (60 seconds unless it was changed),
and end in `LiteException` 120 (`LOCK_TIMEOUT`) with a message that says what was
waited for. An opener does not know the pragma yet: once a wait lasts longer than
250 ms it reads the value from the header page of the data file. If it cannot (a
file that is being created, a wrong password), 60 seconds count.

1. **For a process that opens, closes or rebuilds the database.** It holds the
   bootstrap mutex, or exclusive DMS where its named mutexes live in another store.
   It may be converting a large file of an earlier version, recovering a large log or
   writing its last checkpoint, which has no upper bound. So the limit counts from the
   last visible change: once per second the opener compares length and write time of
   the data file, the log, and the temporary files of sorting and rebuild. While they
   change it goes on waiting; a process that hangs or is suspended ends the wait
   after `TIMEOUT`, unless another process, attached already, writes to the database
   meanwhile: its changes count too. A 200 MB file of 5.0.21 converted in 37 to 44 seconds here, with
   pauses of up to 3.6 seconds between two changes. Pauses grow with the file: raise
   `TIMEOUT` before the upgrade of a file of several gigabytes, or open it once alone.
2. **For the writer** (the request's turn, the turnstile and main), when another
   connection holds a transaction or one long write. This is a plain limit.

A process with an earlier v6 prerelease keeps its own limits: it gives up after five
seconds at either place. A process that ends while another waits for it releases its
mutexes and locks through the system, and the waiter goes on at its next look.

### Fairness and liveness properties

These are the bounds a participant may rely on. "Operation in flight" is never
bounded by tenure: a transaction or a retained streaming result is not
interrupted. Times are nominal; OS timer granularity and scheduling add to them.

| Property | Bound | Enforced by |
| --- | --- | --- |
| An idle tenure ends unasked | 100 ms after its last operation, or the cost of opening its core if that is more; seen by the holder within one wait (20 ms) | `SharedWriterTenureIdle_Tests.An_idle_tenure_ends_without_being_asked_and_the_next_write_starts_one`; `A_process_that_is_paused_while_idle_stops_nobody` |
| Constant reads from the cache do not keep a writer of another process waiting | A writer request slows them down (seven parts pause to one part work) | `SharedWriterTenureIdle_Tests.Constant_reads_leave_the_writers_of_other_processes_their_turn`; `Reads_do_not_wait_for_the_idle_tenure_of_their_own_process` |
| An attached participant that asked for nothing does not end a tenure | Any number of operations keep one pin, one core and one WRITE acquisition | `SharedWriterTenurePressure_Tests.Attached_idle_peer_does_not_end_a_busy_writer_tenure` (never read, read once, open cursor) |
| A participant that publishes a request ends a busy tenure | At most 8 completed operations or 1 ms of the owner's work after the request is seen, then the operation in flight and the close | `SharedWriterTenurePressure_Tests.Published_request_ends_a_busy_tenure_within_the_operation_budget`; `SharedWriterTenure_Tests.Transaction_budget_and_time_budget_are_independent_and_reset_when_alone` |
| The budget is not spent by the reopen | Budgets count from the ready core | `SharedWriterTenureLiveness_Tests.Budget_runs_from_a_ready_core_not_from_the_first_look_at_pressure`; `Pressured_tenure_completes_its_operation_budget_after_a_slow_open` |
| A tenure that ends at an operation boundary is released at once | No wait for the holder's timed wake | `SharedWriterTenureLiveness_Tests.Boundary_end_wakes_the_holder_instead_of_waiting_for_its_timer`; `Boundary_end_wakes_the_holder_for_a_remote_requester` |
| A request whose wake was lost is still served | Seen within one un-pressured holder wait (20 ms), then the budget | `SharedWriterTenureLiveness_Tests.Request_published_without_a_wake_is_seen_within_one_idle_wait` |
| A waiter whose request record lapsed (or that has none) is still served | Seen by the turnstile probe within two un-pressured holder waits (20 ms each), then the budget | `SharedWriterTenureLiveness_Tests.Waiter_without_a_request_record_is_seen_at_the_turnstile` |
| An attaching participant is served, and is contention only while it attaches | As any requester: its request is seen at once, or, once the record lapsed, at the turnstile within two un-pressured holder waits; then the budget, the operation in flight and the close. All of it, including the wait for its request's turn behind older requests, within one limit counted from its claim, the `TIMEOUT` pragma; past it the open fails with `LOCK_TIMEOUT` (120) and leaves no request behind. Once attached it is not contention | `SharedWriterTenureAttach_Tests.Attacher_whose_request_lapsed_is_served_by_a_tenure_that_began_after_its_claim` (a real process whose renewal stops); `SharedWriterTenureLiveness_Tests.Attaching_participant_without_a_live_request_is_pressure_only_while_it_waits`; `SharedWriterTenureAttachLimit_Tests` (the limit with only the request's turn, and shared with the turnstile and main; an abandoned turnstile is the attacher's own) |
| A request record that nobody renews (dead, stopped or starved requester) stops counting | At its expiry, at most 100 ms after its last renewal; an expiry further ahead is not trusted; a dead turnstile waiter is not counted. A waiter the holder saw while it was alive costs at most one more handoff | `SharedWriterTenureAttach_Tests.Request_record_that_nobody_renews_stops_counting_at_its_expiry`; `Requester_killed_while_waiting_does_not_keep_the_holder_yielding` |
| An idle owner hands off without spending its budget | An owner with no operation and no hold for the whole time budget (1 ms) ends the tenure at the holder's first look at the contention | `SharedWriterTenureLiveness_Tests.Owner_idle_for_the_whole_time_budget_hands_off_at_once` |
| Several requesters are served in ticket order; the releasing owner queues behind them | FIFO by request sequence among the requests already visible: two requests published at the same moment are not ordered between themselves (a sequence number is taken before its record is stored), and both then meet at the turnstile. A request keeps its ticket when its record lapses and is renewed late; while lapsed it reserves no turn | `SharedWriterTenurePressure_Tests.Requesters_are_served_in_the_order_of_their_tickets`; `SharedWriterTenurePressure_Tests.Requester_whose_renewal_ran_late_keeps_its_ticket_and_is_served_first`; `SharedWriterTenureRequestSafety_Tests.Expired_live_request_keeps_its_ticket_ahead_of_an_already_published_successor`; `SharedWriterTenureProcess_Tests.Three_contending_processes_each_make_progress_and_preserve_every_commit` |
| A reader that needs main after a peer's commit gets it and sees that commit | No read returns data older than the last commit acknowledged before the read began, including directly after a handoff | `SharedWriterTenurePressure_Tests.Cold_reader_gets_the_writer_to_yield_and_never_reads_older_than_the_last_commit` |

Why a wake cannot be lost beyond the 20 ms wait. Pressure is level-triggered:
it is the request record, which stays published while the requester's renewal
timer runs, and the requester's place at the turnstile, which it keeps until its
native acquisition returns or it dies; the wake only shortens the holder's
sleep. A requester publishes its record, then increments the wake sequence,
then signals. A holder samples the sequence, rechecks pressure, then sleeps on
the sampled value. A record published before the recheck is seen by it. A
record published after it is followed by an increment the sleep observes: the
futex wait refuses a changed word, and the Windows event and the macOS
semaphore keep a signal that arrives before the wait. Only a record with no
wake at all (a requester stopped between publishing and waking) and a waiter
whose record lapsed rely on the timed wait, which is the 20 ms bound above (on
macOS, the holder's thread-pool timer, see above). Request expiry compares
`Environment.TickCount64` across processes, a system-wide monotonic clock; processes in
different Linux time namespaces would see every record as expired or far ahead and ignore it,
leaving only the turnstile probe (liveness kept, ticket order lost). That configuration is not
supported. One
holder waits at a time, because only the owner of main does, so no other
waiter can consume the signal.

Native reference semantics: [Linux futex](https://man7.org/linux/man-pages/man2/futex.2.html)
uses an aligned shared 32-bit word; [Windows WaitOnAddress](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-waitonaddress)
wakes only within one process. Native execution remains a qualification requirement.

## Phase 3-C maintenance and final close

Mapped replacement takes main and WRITE as ordinary writer tenure does, then a
canonical-path admission mutex and bootstrap. Bootstrap is tried without waiting:
attach can already be requesting main. Under bootstrap, an atomic DMS conversion
must establish that this process is the only participant, including not-yet-Ready
attachers. More than one local facade or any retained reader generation also
refuses. Admission remains exclusive through replacement and rekey; a peer must
close before retrying. `SharedOneFile` defaults to true on qualified targets; explicit false opts out
to frozen legacy coordination, removed in v7.

A checkpoint empties the WAL although other processes are attached; see
[WAL truncation next to attached processes](#wal-truncation-next-to-attached-processes).
`WalIndexService.Clear`, checksum conversion, rebuild and final close still try
bootstrap and exclusive DMS, and legacy WAL format conversion holds that lease
across drain and reinitialization, even for an initially empty WAL: they replace
more than the WAL. An outer exclusive bootstrap, maintenance or final-close scope
is borrowed without downgrading it. No public option is added.

### WAL truncation next to attached processes

What a truncation needs is that **no reader generation of any live process is
published while the structural fence is open**. The checkpoint of the tenure
holder (main and WRITE held) opens the fence (publication sequence and structural
epoch odd, recovery owner set), then scans the generations of every live process.
A warm reader publishes its generation, issues a full barrier and reads the
sequence again; the writer stores the odd sequence and then scans. So a reader is
either seen by the scan or finds the fence moved before it touches a frame, and
withdraws. A cold reader and an attaching process need main. An idle attached
process publishes nothing: its cached snapshot and its cached Windows handles are
used again only after the structural epoch, which every checkpoint attempt moves
by two, and the version compare equal. Nothing maps the WAL.

Steps, in order:

1. Engine exclusive lock; the fence; the scan. The scan skips a slot whose block
   word is 0 before it probes the slot's liveness lock: such a slot is free, being
   claimed (the word is stored last) or being released (after its last generation).
2. A commit over the `CHECKPOINT` threshold tries at once and returns if a lease
   is visible. A *waiting* attempt (an explicit checkpoint, or a commit when the
   back-off allows one) keeps the fence and repeats the scan until the leases it
   saw have ended, up to a drain deadline. No lease can start meanwhile.
3. With no lease left: validate the WAL, write and sync the header recovery
   record, copy the pages, sync the data file.
4. Try the bootstrap mutex once. Busy (a process is attaching, a final close or a
   sweep is probing): the attempt ends as a complete backfill and the next commit
   tries again. It is held only for step 5, so a process can attach, and claims
   its slot, while steps 1 to 3 run.
5. Rotate the WAL salt, set the log's length to 0, publish version 0 and close
   the fence.

A later close of the writable engine deletes an empty log only if it gets the
bootstrap mutex and exclusive DMS without waiting, and it holds both across the
delete. Next to an attached or attaching process the name stays: zero bytes, or
the 8 KiB preamble of an encrypted log. `EngineSettings.SharedLogIsEmpty` is the
one definition of an empty log (logical length 0). The last process to leave
removes it.

Lock order is bootstrap, then DMS, then main for an opener, which is the only one
that waits for bootstrap. The checkpoint and the close run under main and only
*try* bootstrap (and DMS) once, so they cannot close a cycle. Between two tries for
DMS an opener holds none of it. Processes whose named mutexes live in different
stores have no common bootstrap mutex, and two of them can meet at a map that is
not Ready: each lets go of shared DMS before it waits, so one of them gets it
exclusively and becomes the first participant, and the other one attaches to its
Ready map. An earlier v6 prerelease keeps shared DMS while it waits; next to it the
new opener gives way. An opener
cannot be waiting for DMS under bootstrap while the truncating writer is attached,
because nobody can hold DMS exclusively or retire the map next to its shared DMS.

A writer killed at any step leaves the files of a truncation with nobody
attached at the same step, an odd fence and a recovery owner; the next owner of
main and WRITE, in any process, recovers them. A process that was waiting for the
bootstrap mutex inherits it abandoned.

**The drain deadline and what readers see.** The deadline is 10 ms while the WAL
is below two thresholds and grows with the square of its size in thresholds
(64 ms at four) to 250 ms from eight. While an attempt drains, a read that
*starts* is not admitted warm and queues for main like a cold read; it is served
when the writer's operation ends and then reads an empty or small WAL. It sees
no error and no stale data, only latency of at most the deadline plus that
attempt's checkpoint work. Reads already running are what the drain waits for.
After a waiting attempt that left the WAL in place, the next one comes no sooner
than nine times its duration, so waiting attempts take at most a tenth of a
writer's time.

**Bound.** With `T` the checkpoint threshold in bytes of logical WAL, `X` the
largest transaction, `R` the write rate, `B` the interval between waiting
attempts (the back-off of 50 ms doubling to 1 s while attempts keep failing, or
nine times the last attempt's duration, whichever is longer) and `L` the lifetime
of one reader generation:

| Readers | Logical WAL at most |
| --- | --- |
| None visible at a commit over `T`, any number of attached processes | `T + X` |
| Leases up to 10 ms, overlapping without a gap | `T + X`: the first waiting attempt outwaits them |
| Leases up to `l` <= 250 ms, overlapping without a gap | `w * T + X + R * B`, `w = ceil(sqrt(l / 4 ms))` <= 8: the first waiting attempt whose deadline covers `l` |
| One lease longer than 250 ms | `T + X + R * L`, plus one commit; `R * B` more if other leases are visible at every commit after it ends |
| Leases longer than 250 ms that overlap without a gap, or a reader that never ends | not bounded |

The number of attached processes does not appear. `R * B` is large for a tight
write loop (about 125 MB for one second at 25 KB per commit and 0.2 ms per
commit) and applies only while a lease is visible at every single commit.
The deadline is capped because every new read of every process waits while an
attempt drains; without the cap one long cursor would stop them for as long as
it lasts.

**A reader that never releases its snapshot** (a cursor that is never disposed, a
process stopped while it reads) keeps the WAL; it grows at the write rate.
Writers continue, commits stay durable and visible to new readers, partial
checkpoints keep backfilling and reclaiming what that snapshot allows, and the
first attempt after the reader ends, or after its process dies, empties the WAL.
The application is told by event 4, `WalHeldByReader`, of the `LiteDB.Shared`
event source (level Warning; `fileName`, `walBytes`, `checkpointBytes`,
`heldMilliseconds`, `processId`): raised by a waiting attempt that still found a
snapshot open once the WAL holds four thresholds, then again when the WAL has
doubled or a minute has passed. `heldMilliseconds` is how long this process has
seen the same oldest snapshot, a lower bound of the reader's age (the mapping
stores no time). It is raised inside a database call: a listener must not use
the database from its callback.

`SharedOneFileTruncate*`, `SharedOneFileEmptyLog_Tests` and
`SharedOneFileWalHeld_Tests` cover the rule: truncation in both directions next
to an attached process; a remote truncation before and after a reader's lease is
published and at each admission load, with the negative control that skips the
reader's recheck; leases released during, and outliving, the drain; three
processes whose leases overlap; the writer killed at each step with an idle and
a reading process attached; a process attaching during the backfill and during
the reset, and one inheriting the abandoned bootstrap mutex; the close-time
delete against a process at each attach stage; version reuse after truncation;
plain, encrypted and legacy-format files. `EngineSettings.SharedTruncateWithPeers`
(internal) switches the rule off: the checkpoint then requires exclusive DMS as
before 2026-12, and the same suites assert that too.

The existing rebuild installation/rollback protocol retains the original data/WAL
pair and completed candidate. ABI-2 extends its guard with a checksummed immutable
record of the exact paths and file identities. A pending record is flushed and
renamed to the guard; its directory is synced before any installation rename.
Each rename is followed by a directory sync. A death before guard publication
cannot have changed the original pair. An offline protected mapped opener can
recover a valid guard by restoring the identified original pair, syncing each
rename, validating identities again, then removing the guard last. Recovery can
itself be interrupted at every move. Unknown, partial, damaged or inconsistent
records remain guarded with `REBUILD_INCOMPLETE`; they are never guessed empty.
Direct/legacy opens retain the existing conservative guard refusal. See
[rebuild recovery](rebuild-recovery.md).

After replacement, native data admission follows the live inode. While DMS is
still exclusive and the structural fence remains odd, both mapped envelopes are
invalidated and rewritten with a fresh authority UUID and the live identity,
retaining dimensions. The process block follows the new UUID, and the recovered
read version resets its publication epoch before readers can return. Canonical
path registry keys remain stable through the replacement; native admission still
validates physical identity and refuses alias namespaces. The participant's
password/collation settings follow a completed replacement, including rollback
which leaves the replacement live. Upgrade and AutoRebuild enter this same
maintenance scope only when actually replacing a file. When AutoRebuild cannot enter it
because the file is in use, the marked file is opened as it is and keeps its mark.

The last reference includes facades, reader generations, queued writer requests
and native holders. At zero references, the cache closes, bootstrap excludes new
attachers and an exclusive DMS conversion determines whether this is also the
last process. Only then may final close acquire main and WRITE, independently
recover/sync a healthy core, and checkpoint according to the persisted CHECKPOINT
rules (zero still disables automatic close checkpoints). A stopped/uncertain
fence is left for the next ordinary opener rather than published by disposal.
A live remote reader retains DMS and its exact WAL floor; writer disposal cannot
retire that mapping or truncate away its view. Which process completes the data
file then depends on access, not on who leaves last:

- A read-only participant never writes the database files. When it leaves last
  it opens no core and does not checkpoint, so it cannot complete the data file.
  It is read-only only while no writable connection of its process has joined it;
  once one has, its final close completes the data file (W1-14-1).
- The contract "the `.db` file alone holds every acknowledged commit when
  `Dispose` returns" therefore belongs to the **last writable leaver**. A leaver
  with `DurableCommits = false` and a small WAL of its own opted-out commits meets
  it when its idle participant is released instead (Q2, docs/shared-one-file-linger.md,
  "Opted-out connections"). The exact
  rule, with Shared linger on (`SharedLinger > 0`; orchestrator decision after
  review r-linger-onp5): any writable leaver (a process's last writable connection;
  read-only connections of it may remain) whose `-log` is not empty completes `.db` when every other attached
  process is idle, leaving (`Leaving`, process block +112) or has read-only access
  (`ReadOnlyAccess`, +104, set by a read-only participant until it asks for the
  writer), whether or not the leaver committed. It checkpoints through the writer
  tenure it holds, or takes the tenure again in one attempt bounded at 250 ms when
  it has none (a read-only process's read ends the writer's tenure). That backfills and syncs every commit up to the oldest
  version a reader lease of any process still holds, and empties the WAL where
  truncation is allowed (alone, or next to attached processes under the rules of
  "WAL truncation next to attached processes": fenced lease scan, one bootstrap try).
- While a remote reader holds a lease on a version older than the writer's last
  commit, the commits after that version stay only in the WAL when the writer's
  `Dispose` returns. When the lease ends, a read-only process still writes
  nothing; the next writable open and close completes the data file. With linger
  on, the read-only process reports that lapse as it leaves
  (`IdleCheckpointSkipped`, reason `read-only-last-leaver`).
- What remains as a lapse (the main ones; docs/shared-one-file-linger.md lists all,
  each reported with its true reason): an **active writable peer** (attached, in
  use, not read-only: no checkpoint next to a possible writer; `peer-attached`; the
  duty is its own when it leaves only if it runs `SharedLinger > 0` on a build with
  this rule, otherwise it lasts until the next writable open), a **held lease** as
  above (`lease-held`), and the reacquisition not getting main within 250 ms
  because a writable process holds the writer (`no-tenure-not-alone`). The trigger
  is the process's last *writable* connection, so read-only connections of the same
  process that remain do not delay it. A read-only process or connection is never
  made to write.
- With `SharedLinger = 0` nothing of this runs: the writer's close completes the
  data file only when it is the last process attached.

Healthy final close disables admission and clears Ready while preserving valid
envelopes and dimensions for P2-G reuse. It releases WRITE after storage close,
then main, then its slot, mapping and DMS. The next first opener still validates
actual DB/WAL independently before publishing Ready. A kill at any close edge
leaves either a fenced recovery or a reusable retired mapping; neither admits
unvalidated storage. Managed I/O/flush failures preserve recovery evidence.

### A coordination file that was left behind

`<database>-shm` stays after the last close, so an opener can find one from
another path, another file or another build. One rule decides
(`SharedMemoryEnvelope.Leftover`):

- **The opener is alone** (bootstrap and exclusive DMS). Every participant of ABI
  major 2 keeps a shared DMS lock on this file for its whole life, under any path
  name, so exclusive DMS proves that nobody is attached. The file is then only
  leftover state: it is used again when both envelopes are equal, valid, of this
  database, path and mutex name strategy, and declare the actual length and the
  requested dimensions. Anything else is reset: a folder that was moved, copied or
  mounted at another path, a changed name strategy, a replaced data file, another
  length, lower ABI major or capability word, reserved fields, a wrong checksum,
  two different envelopes, and every partial image that a kill or a power loss can
  leave inside a bootstrap or a rekey.
- **Somebody is attached.** Every difference is refused and nothing is changed.
- **Never touched, also when alone:** a file that no build of this ABI major wrote.
  That is a file with other bytes where a magic belongs, or with content behind an
  envelope (`-shm` of SQLite, a database that has this name), and a file of a
  newer ABI major, whose processes may lock other bytes. The message names the file
  and the remedy: delete or move only that file, never the log.

A reset cannot lose committed data. The map holds three kinds of words: records of
live processes (slots, reader generations, requests, owner), which mean nothing
without the process; fences and epochs that order those processes; and the
committed version, which is computed from the log. The first opener validates and
recovers the data file and the log itself before Ready, after a reset as after a
reuse, and the result is the same as with a missing `-shm`.

A copied `-shm` carries the authority id of its original, which may be open. The
reset gives the copy a new id, so the two never share a wake name, and it removes
the name of the old id only when the file belongs to this path. A database that was
moved after its last process was killed therefore leaves one unused semaphore name
on macOS until the next restart. The mutexes are named after the path. On Unix a
path that differs only in case has the same mutexes, as in 5.0.21, so two such
databases take turns; a first opener waits at the turnstile like every other
operation, so a writer of the other database lets it in.

`SharedOneFileMaintenance*` and `SharedOneFileFinalClose*` cover sole/peer admission,
rekey, indexed payload preservation, encrypted files, installation and repeated
recovery death cuts, directory-sync errors, guard damage and warm remote readers.
The fault model is Linux x64 process death with surviving OS cache, injected I/O
failure and corrupt metadata. The guard protocol also has a finite exhaustive
directory-durability model: see [rebuild recovery](rebuild-recovery.md) and
`SharedOneFileRebuildPowerLoss_Tests`. Directory barriers rely on qualified local
atomic-rename/fsync semantics. This is not device-reset or whole-storage-stack
modeled-power-loss qualification.
