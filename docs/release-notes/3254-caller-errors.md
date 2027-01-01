## Errors of the caller no longer stop the database

An `IOException` from the caller's own document source or read transform, an external
`$file` that cannot be read and a pragma value of the wrong type each stopped the engine
until it was reopened. Now the operation fails and the database stays usable. As for every
failed write, an explicit transaction is rolled back as a whole, with its earlier writes, and
has ended. A failure of the database's own files still stops the engine.

The same goes for such an error inside `$query(...)`.

An operation whose document source ends the operation's transaction (it calls `Rollback`,
or swallows the error of another write) now fails with an error. Before, it reported
success for documents that were rolled back, or stopped the engine. What the source writes
after that rollback is stored on its own, as before.

`DeleteMany` with a condition no longer runs the read transform, which could change the id of
the document to delete.

`Commit` is refused while a write operation of the same transaction runs: a source could store
half of it. In shared mode, `Commit` and `Rollback` outside an explicit transaction still return
false and do nothing. A write that lost pages, because the log failed during a query of its
source, is no longer committed without them.

`BeginTrans` or `Commit` beside an open query of the same transaction, and a refused `Commit`
in a source, report error code 143 (`TRANSACTION_IN_USE`). The transaction goes on. Before, a
refused `Commit` in shared mode dropped it.

A pragma value is checked as it is stored: `CHECKPOINT = '-5'`, `TIMEOUT = 0.4`,
`TIMEOUT = '0'` and `TIMEOUT = false` were accepted and are now refused. The longest
`TIMEOUT` is 2147483 seconds. Every write failed with a longer one. A file that has a
refused value stored opens and rebuilds with the nearest valid one. A `CHECKPOINT` of
262144 pages and more no longer checkpoints after every commit. A database that is larger
than its `LIMIT_SIZE`, or has just reached it, can be rebuilt: the limit is raised to the size
of the rebuilt file where it has to be.

`$dump` or `$page_list` beside a transaction that has added pages stopped the engine as well.
Now they succeed and the transaction goes on. They leave out pages that their own snapshot
cannot see, such as those that another transaction has added.

In shared mode, a query that a document source runs outside an explicit transaction can still
miss what the running write has stored, when its result is large or a read transform is set.
File storage calls in a source do see it.
