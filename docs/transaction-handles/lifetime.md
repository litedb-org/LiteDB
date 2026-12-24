# Synchronous handle lifetime

A live LiteDatabase retains every active handle. Dropping a handle reference or
ending its creator thread does not roll it back. Dispose the handle or database
for deterministic release; an abandoned handle can otherwise reserve the writer
indefinitely (including read-only Shared handles).

When the complete database/handle graph becomes unreachable, file-backed Direct
facades enqueue host cleanup and Shared facades enqueue holder cleanup from their
finalizers. Normal threads roll back storage and release native admission; the
finalizer thread never waits on the native mutex. GC/reaper cleanup has no
promptness guarantee. Caller-owned streams retain their existing ownership
contract: explicit database disposal is required.

Database close refuses new ordinary and handle calls, cancels pending begins,
rolls back idle handles, and drains executing calls before releasing storage.
Close from the handle's own callback throws before changing close state.

The wait for executing calls, pending begins and idle-handle rollbacks is
bounded like the final close of a Shared connection: 10 s
(`TransactionHandles.CloseCallWait`, the same value as `DisposeCallWait`). An
application callback that never returns (a lazy input, a custom stream) therefore
cannot hang `Dispose`, and neither can an idle handle's rollback that waits for a
commit blocked in such a callback.

When any handle or pending begin is registered, `Dispose` settles them on a close
owner thread ("LiteDB transaction handle close") and the disposing thread only
waits for it within the bound. Idle-handle rollbacks therefore run on that thread,
even when they finish well within the bound: a caller-supplied stream or log
callback that such a rollback triggers is invoked on the close owner thread, not
on the thread that called `Dispose`. Thread-affine streams and thread-local
diagnostics must not assume the disposing thread. With no handle and no pending
begin registered, no thread is started. Past the bound `Dispose`
returns without an error and raises the `LiteDB.Shared` warning event 5
`DisposeHandleCallOverdue` (file name, milliseconds waited), for every connection
type. No call is abandoned: the engine stays open under it, and when it returns
a background thread rolls its handle back and releases the engine as `Dispose`
would have. Until then the files stay open, so an exclusive open of the same
file is refused, and a failure of that later close reaches no caller. A later
`Dispose` waits for that thread within the same bound and raises event 5 again
if it is still waiting. Disposing a caller-owned engine directly
(`disposeOnClose:false`, then `engine.Dispose()`) still drains its executing
handle calls without a bound: closing storage under a running call is not safe.

A database that waits for its handles first ends its own ordinary transactions
(`BeginTrans`). Their threads can no longer complete them, and an executing handle
call may be waiting for a lock that one of them holds. From then on it
starts no new one: ordinary reads and writes of that database are refused.

A begin published before close
is owned and settled by close; a begin still pending when close wins, and a begin
after it, throws LiteException 137 in Direct mode and ObjectDisposedException in
Shared mode, after releasing its acquisition. The handle itself and its bound
objects throw ObjectDisposedException once their database is closed, in both modes. Bound readers are
invalidated and drained before rollback. With disposeOnClose:false, database
handles still roll back while the supplied engine remains caller-owned.

Maintenance never rolls back a handle to gain exclusivity: it times out or
refuses unsupported recursion/multiple Direct facades. Final native admission
retirement follows resource cleanup. A process kill releases OS ownership;
next open discards unconfirmed spilled WAL and retains committed indexed rows.
This is a process-death contract, not a model of power loss.

Closing a caller-owned Direct engine also refuses and drains its executing
handle calls before storage release. Its detached operation registry outlives
transaction unregistration during terminal cleanup, without retaining public
handles. Idle handle locks are released before waiting for executing calls.
A later call on a handle whose engine was closed fails and detaches that handle.
