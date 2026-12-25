# Explicit transaction thread ownership

`BeginTrans`, all operations in the transaction, and `Commit` or `Rollback` must
run synchronously on the same managed thread. Do not put `await` inside that block.
A nested `BeginTrans` returns false and joins the existing thread transaction;
it does not create an independent transaction or savepoint.

When the calling thread has no transaction while another thread has an active
explicit transaction, `Commit` throws a descriptive `LiteException` and leaves
the owner's transaction untouched. `Rollback` returns false in that situation:
it belongs in `catch`/`finally` blocks, where throwing would replace the error
being handled. With no transaction anywhere, both methods continue to return false.

A failed operation rolls back the calling thread's explicit transaction. That
thread then legitimately has no transaction, so its next `Commit` or `Rollback`
returns false even while other threads have explicit transactions open. A later
`Commit` without a new `BeginTrans` is treated as foreign again.

This guard cannot distinguish two logical tasks that reuse a thread which already
owns a transaction. It does not make explicit transactions async-safe. Keep the
whole block synchronous, use a dedicated thread when necessary, or rely on the
per-operation automatic transactions. A [transaction handle](transaction-handles.md)
(`BeginTransaction()`) is not bound to a thread.

In shared mode, if the owner thread exits and abandons its named mutex, the next
operation on that instance rejects the abandoned transaction and discards its uncommitted state.
The database can then be disposed normally. Foreign completion while the owner
is still alive preserves that owner's transaction: `Commit` throws, `Rollback` returns false.

`Dispose` on another thread rolls the open transaction back. Its owner's `Commit` then throws
(`ObjectDisposedException` or `LiteException` 137), also while that `Dispose` is still running and
also when it is repeated. It never returns `false` for that work (#3212); `Rollback` may.
In Shared mode the owner's thread is free for another database of the same file only once that
`Dispose` has returned. Until then the other database refuses it, also after `Rollback` returned `false`.

## A storage failure that discards the transaction (Shared)

An I/O failure that stops the engine discards every uncommitted write of the
transaction, also when it happens in a read of the transaction's streamed result
on another thread, or in its `ReadTransform`. On a Shared connection:

- `Commit` on the owner thread throws that failure (`IOException("Engine closed
  after an I/O failure ...")`), whether the result was disposed before or after,
  and whichever thread ran the failing read. It never returns `false` for lost
  work. The loss is reported once; the next `Commit` without a new `BeginTrans`
  returns false.
- `Rollback` returns false: nothing is left to roll back, and it does not replace
  the error a `catch` block is handling. LiteDB 5.x, and Direct connections, throw
  the engine's stop failure from `Rollback` instead.
- The transaction's writer ownership ends with it, on the owner thread: at the
  owner's `Commit`, `Rollback` or next call, when it disposes the failed result,
  or when the owner thread exits. Another thread's read never ends it.
