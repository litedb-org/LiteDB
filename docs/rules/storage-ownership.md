# Storage, transactions, and ownership

Use this for WAL/rebuild, cursors, locks, FileStorage, buffers, and disposal.
Apply [data safety](data-safety.md) first: preserve consistency through failures,
stop unsafe continuation, and make detected corruption visible.

## Transaction and cursor lifetime

- Reader cursors can outlive their opening thread. Retain the actual `Thread`
  identity for admission, lookup, cleanup, and completion guards. Managed thread
  IDs can be recycled; use them only for diagnostics.
- A foreign thread disposing a query must release that query's lease without
  committing, rolling back, or disposing the caller's independent transaction.
  Guard failures must leave the owner's transaction intact.
- Distinguish a transaction created by an operation from one it joined. A failed
  `BeginTrans`/join result or an occupied shared mutex alone does not establish
  explicit-transaction ownership. Include transparent public engine decorators.
- User callbacks (lazy inputs, ReadTransform, custom streams) run inside the
  ownership of their call or streamed result. A new blocking Shared acquisition
  path must check the thread's executing frames (`SharedCallFrames`) before it
  waits, so a callback cannot wait on ownership only its own return releases.
  Work outside a public call that can reach user code under the mutex (result
  disposal, pin and owner-exit cleanup, dispose checkpoints) needs a frame too.
  Refuse only for frames that execute; idle owners stay waitable (#3073).
- Keep publication, ownership handoff, and cleanup ordered. Cleanup after releasing
  a lock must not erase the next owner's state. Check abandoned-owner paths as
  well as ordinary completion.
- Decide a one-time handoff with an `int` or `long`, never by comparing the reference
  that `Interlocked.CompareExchange` returns when it stores `null` or a constant. On
  ARM64 without LSE atomics (Native AOT for Linux and Windows) a collection can make a
  successful swap look failed, and nobody releases the resource (#3206).
- Cursors retain all snapshots they use, including referenced collections through
  INCLUDE. Upgrading a collection snapshot for writing must not dispose a snapshot
  still reachable by an active cursor or replay pipeline.
- A transaction's dirty-page map is keyed by page ID, and freed page IDs are reused
  across collections. Only its write snapshots may resolve pages through it; a read
  snapshot always reads the version it pinned. The one exception is the "$" page
  view behind `$dump` and `$page_list`: it is not a collection snapshot and shows the
  transaction's own pages.
- A transaction's snapshots are per collection, each from its first use, so a commit that
  changed two collections can lie between two of them. Code that reads documents which
  belong together in two collections sets `Query.InStateOf`, as the FileStorage reader does.
  A `ForUpdate` query ignores it: a write snapshot always has the newest state.
- Whatever a transaction adds to the header page at its commit needs its space reserved
  before (`HeaderPage.TryReserveCollection`), counting other open transactions: a commit
  that fails there stops the engine.
- `$transactions` and `$snapshots` read transactions of other threads while those run
  and end. Such code must not use a member that checks owner state: its `ENSURE` stops
  the engine and marks the file. Copy collections with `UnsynchronizedCopy`, read only
  plain fields and never a page buffer, and add no lock to the transaction (#3202).

Read [explicit transactions](../explicit-transactions.md),
[reader ownership](../issue-2991-reader-ownership.md), and
[regression coverage](../transaction-regression-coverage.md).

## WAL, rebuild, and FileStorage

- Treat the data file and its WAL as one recoverable state. A restore that makes
  old data live while stranding its acknowledged WAL-only commits is incomplete.
  Exercise failures in both restore orders and repeated recovery attempts.
- Do not delete backups or replacement candidates until a complete usable state
  has been established. Distinguish corruption from transient I/O failure before
  repairing or discarding pages. Preserve the original failure and recovery data.
- File-backed opens check the rebuild recovery marker before upgrade, automatic
  rebuild, or database creation. Create and flush it before installation renames;
  clear it only when a complete original data/WAL pair or completed replacement
  is confirmed live. Repeated recovery failures must block direct and shared opens,
  including when the live file is missing. Preserve the original exception and
  rollback errors; synchronize retained engine settings if the replacement remains
  live. See [rebuild recovery](../rebuild-recovery.md).
- Changes to transaction-ID allocation, checkpoint, or WAL reuse need tests for
  abandoned/unconfirmed pages, live snapshots, and crashes between publication
  steps. Reusing bytes must not resurrect an older transaction's pages.
- FileStorage metadata and chunks must remain consistent through upload, delete,
  append, metadata updates, throwing streams, rollback, and explicit transactions.
  Include incremental `OpenWrite` and active cursors. Lock-order analysis must
  include locks already held by the caller, not only the helper's local order.
  A replacement stages its chunks under negative indexes and publishes them with
  the file record in one transaction: whatever fails before that keeps the old file.
  An open writer has a marker in the chunks collection. Every write checks the marker
  in its own transaction, and every other writer and a deletion remove it: several
  can have the same file open.
- Code of the caller that runs inside an engine operation (document sources, read
  transforms, external `$file` data) goes through `EngineState.CallerFailures`. Its
  errors roll the operation back and must not stop the engine, not even an
  `IOException`. A storage failure still stops it, also inside such code. The record
  of an error ends with the operation that reports it: storage can throw the same
  exception object later. Such code can also end the transaction it runs in, so
  check the transaction before reporting success.
- Do not hide transactional side effects inside an enumerable that assumes a
  decorator will consume it once, lazily, and only after acquiring a lock.
- For file-ownership changes, test aliases and sidecar identity, read-only sharing,
  rebuild/reopen, caller streams, platform fallbacks, and crash cleanup of scratch
  files. Lexical path normalization alone does not prove physical-file identity.
  Shared connections must bind the data/WAL/temp paths, mutex and reader registry
  to the same construction-time absolute filename across every reopen. Retain
  degraded durability diagnostics across those reopenings without suppressing
  future device-sync attempts. See [shared-mode safety](../shared-mode-safety.md).

## Buffers and cleanup

Every pin, pooled buffer, cursor, and underlying stream needs a clear owner and
release path for completion, early termination, exceptions, and repeated disposal.
Disposal admission must be atomic; lazy resource publication must coordinate with
concurrent disposal. Logging/callback failures must not skip cleanup or replace the
original error. Respect caller-stream ownership.

Borrowed views cannot outlive the page/buffer that backs them. `byte[]` storage
marshalled into structs may contain only unmanaged data; keep managed references
in GC-visible storage. Do not remove cache lifetime synchronization as a mechanical
performance tweak. See [memory lifecycle audit](../memory-lifecycle-audit.md).

Abandonment cleanup roots must contain only callback-free resource state. A cursor,
engine, settings object, caller stream or release delegate can indirectly refer to
its escaping wrapper through request state; rooting that graph defeats the wrapper's
finalizer. Root page storage and native lease files separately, and transfer built-in
reader finalization to the cleanup owner before publishing the result. Keep cursor
disposal before lease release, with a non-blocking publication-only finalizer and
retryable normal-thread dispatch. See `SharedReaderCleanupCycles_Tests` alongside
the existing abandoned-reader, blocked-release and dispatch-failure guards.
Every Shared result that escapes with a cursor needs that owner, including one
served from a connection's cached snapshot (`SharedCachedAbandonedReader_Tests`).
The worker disposes a cursor away from its transaction's thread, so whatever that
disposal touches in the transaction (its open-cursor list) must be synchronized.
