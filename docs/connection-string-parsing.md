# Connection-string parsing compatibility (#2211)

Database paths can contain equals signs: `test=1.LiteDB`,
`data/test=1.db`, and `C:\data=1\test.db` are accepted as filenames.
There is no database format change.

The string constructors of `ConnectionString` and `LiteDatabase` use these rules:

- Input without `=` is a filename.
- Input with both `=` and `;` is parsed as connection options. Parsing errors
  propagate; the input never falls back to a filename. A path followed by
  options, such as `data/my.db;readonly=true`, is invalid: write
  `filename=data/my.db;readonly=true` instead.
- A single `key=value` is parsed as an option if its trimmed key matches a
  built-in name, ignoring case: `filename`, `connection`, `password`,
  `index migration limit size`, `legacy index scan`, `initial size`
  (or `initialsize`), `compact storage`, `readonly`, `upgrade`, `auto-rebuild`,
  `reject invalid local time`, `durable commits`, `checkpoint syncs`,
  `checkpoint syncs experimental`, `collation`, `memory profile`, `cache size`,
  `transaction pages`, `shared linger`, `shared one file`, `shared memory size`,
  `shared process capacity`, `shared generation capacity`, or the reserved
  `shared linger checkpoint` (an option name that no build reads).
  `ConnectionStringBareKey_Tests` parses every key in this form and fails for a
  new setting without a row.
- A single unknown `key=value`, including `tenant=acme` or the typo
  `filenam=production.db`, is now a filename. This changes the previous
  custom-option behavior and can select a different database. Multiple custom
  options such as `tenant=acme;region=west` remain available through the indexer;
  they do not supply a database filename.

Set properties to avoid ambiguity for arbitrary paths:

```csharp
using (var db = new LiteDatabase(new ConnectionString
{
    Filename = "password=secret;archive.db",
    Password = "actual database password"
}))
{
    // Use the database.
}
```

Alternatively, explicitly name and quote a filename containing semicolons:
`filename="data/my=1;archive.db";readonly=true`.
Settings-only input remains a connection string with no filename; opening a
database still requires a data source. Recognition of the three memory-setting
names is compatible with the settings added in #2772.

## Rejecting nonexistent local times (#2357)

`DateTime` values are stored as UTC. A Local or Unspecified value inside the
hour skipped by a daylight-saving transition (for example 02:30 on the
spring-forward night) does not exist, and `ToUniversalTime` maps it onto the
following valid hour, so hourly local keys can fail with a confusing duplicate
key error. This remains the default. Set `reject invalid local time=true`
(`ConnectionString.RejectInvalidLocalTime`, `EngineSettings.RejectInvalidLocalTime`)
to make Insert, Update, Upsert and bulk writes throw an `ArgumentException`
instead when a document contains such a value at any depth, including `_id`.
A rejected write inside an explicit transaction rolls that transaction back.
The check uses `TimeZoneInfo.Local`: it never fires on a UTC host, and in zones
that switch at midnight a date-only value can be rejected. Utc, ambiguous,
`MinValue` and `MaxValue` values are accepted and queries are never checked.
The duplicate key error explains this itself when the key is a local time that
collapses with another one around a transition.

Storing UTC values avoids the problem altogether: use `DateTimeKind.Utc` values
and set `db.UtcDate = true` (pragma `UTC_DATE`). Without `UtcDate`, stored
values are converted to local time on read, so UTC keys come back shifted and
look wrong even though they are stored correctly.

## Opting out of durable commits (#2818)

Since 6.0 every committed transaction is synced to the storage device
(`FileStream.Flush(true)` on the log file) before `Commit`, or an auto-commit
write, returns. An acknowledged commit therefore survives power loss and an
operating system crash. This remains the default.

The price is about one device sync per commit. Measured on a local NVMe disk,
200 single inserts take about 210 ms instead of about 7 ms, and 200 single
updates about 210 ms instead of about 4 ms (roughly 1 ms instead of 0.03 ms per
commit); hard disks, network and cloud volumes pay far more per sync. One
transaction that batches 200 inserts, and `InsertBulk`, pay a single sync and
are not measurably slower.

Set `durable commits=false` (`ConnectionString.DurableCommits`,
`EngineSettings.DurableCommits`) to get the behaviour before 6.0 back, for bulk
loads, caches, test suites and other data that can be rebuilt:

- Commits are handed to the operating system and are never synced. They survive
  a crash or kill of the process: reopening the database recovers every
  committed transaction from the log.
- A power loss or operating system crash can lose the most recent commits.
  Checksummed WAL recovery rejects an incomplete transaction and all later
  commits, preserving the preceding valid commits. `$database.recoveryDiscardedWalBytes`
  reports the discarded tail. Do not opt out for data that must survive power loss.
- Checkpoints stay synced: the WAL and header journal must be durable before
  pages are copied into the data file, and the data file is synced afterwards.
  A failed checkpoint sync closes the engine before data is overwritten, even
  when commits previously fell back to OS-cache flushes. Reopen after resolving
  the storage failure. Log storage that rejects sync as unsupported (#2242)
  instead checkpoints without the log sync, as before, with no power-loss
  guarantee. File creation is synced as before.

The setting applies per open and is not stored in the data file: the file format
is the same for either value. Both settings work with `Direct` and
`Shared` connections, encrypted or not. `:memory:`, `:temp:` and non-file
streams cannot be synced and ignore it. `$database.durableLogFlush` reports
`false` while commits are not synced, either because of this setting or because
the storage rejected the sync request (some network shares).

## Same-thread transaction writes

The owner decision for Phase 3 removes the experimental same-thread wait opt-in.
`WaitForSameThreadTransaction` is no longer a `ConnectionString` or
`EngineSettings` property, and `wait for same thread transaction` is no longer a
recognized connection-string setting. The former round-trip and opt-in timeout
tests described a superseded contract; retaining that setting would contradict
the unconditional refusal rule. Cooperative waiting is deferred to Phase 4's
thread-independent transaction handles.

A write through another facade while a legacy explicit transaction is open on the
current thread fails immediately with `LiteException.SAME_THREAD_TRANSACTION`.
Phase 4 will introduce thread-independent transaction handles for coordinated
cross-thread completion. A read there fails immediately too, with
`InvalidOperationException`, unless a Shared connection can use a snapshot it already
holds (see [Shared mode safety](shared-mode-safety.md)). Legacy transactions
still must be completed on the thread that began them.

## Read-only files from 5.x

Writable opens migrate v8/v9/v10 indexes to the v11 ordering (see
[the compatibility contract](collation-runtime-compatibility.md)). A read-only
open cannot, so it scans instead. No setting is needed. This also covers a database
shipped on read-only media, if the connection is Direct; Shared mode needs an empty
`<database>-lock` file beside it there, created beforehand
([details](migration-v6.md#unix-read-only-shared)):

- The file opens without changing any byte of the data file or WAL.
- Queries ignore the unmigrated indexes: every lookup, including `FindById`,
  `Exists`, `Count`, `Min`/`Max`, ordering, grouping and `Include`, scans the
  collection and applies the current comparer to the documents. Results match
  a migrated file; cost becomes linear in the collection size.
  Open the file writable once to get indexed lookups back.
- Reading a stored file (`FileStorage`) looks up every chunk that way, so its cost
  grows with the square of the file size: a 40 MB download allocated 3.5 GB, against
  98 MB after the conversion. Convert a database that serves large files.
- Vector indexes on a plain field do not depend on key order and remain usable; one on a
  computed expression is answered by a scan.
- Rows of a query without an order come in `_id` order. `FindOne`, and `Find` with
  `skip` or `limit`, can therefore return other documents than a converted file does.
- Files that need no migration, or only a rebuild of computed indexes and a correction of
  date keys (6.0 prereleases), are unaffected.

`legacy index scan=false` (`ConnectionString.LegacyIndexScan`,
`EngineSettings.LegacyIndexScan`) makes a read-only open refuse such a file and ask
for one writable open, for an application that prefers an error to slow lookups.
Unset, the option follows `ReadOnly`. Writable opens ignore it and migrate as usual.
Connections of one process may set it differently; each gets its own answer.

**Convert the file before long-running readers start.** While a process holds a
read-only one-file Shared connection to such a file, a writable Shared open in another
process cannot convert it. It fails at once with `LiteException` 120 (`LOCK_TIMEOUT`),
"Cannot convert this legacy database while another connection may still read its log
file", because the conversion replaces the log that the reader depends on. Close the
read-only connections, open the database writable once, and start them again: from
then on readers and writers run side by side, as in 5.0.21.

The same error comes from a writable open next to an open query result or snapshot of the
same process, if the file still has a 5.x log. The writer first waits up to about one second
for open results to end, so short reads on other threads do not refuse it, nor, as a rule,
does a loop that looks up more rows inside. A result that stays open does, always on the
thread that also writes. So can several threads that run such loops again and again without
a pause, because one of their results is then always open. Dispose the result, or pause the
loops, and open the database writable again. A loop over `Find`, `FindAll` or `Query`
disposes its result when it ends. A reader from `Execute` counts until you dispose it, also
when it was read to its end. An idle connection does not count, and neither does a reader
when 5.x closed the file cleanly and left no log.

## Integration with pending parser and serializer changes

[PR #944](https://github.com/litedb-org/LiteDB/pull/944) replaces option parsing.
Keep the path/option classification ahead of that parser and propagate its
errors. Its current rejection of unknown keys conflicts with the custom-option
contract above; integration must preserve custom options or explicitly revise
and document that contract. Run `Issue2211_Tests` with its parsing tests.

[PR #2745](https://github.com/litedb-org/LiteDB/pull/2745) adds serialization.
Serialized options should use explicit keys and quote delimiter-containing
filenames and values. Round-trip tests should include equals signs, semicolons,
passwords, and settings without a filename. Its current early return for an
empty filename cannot preserve settings-only input. Password-redacted output
is for display and must not be used as a lossless connection string.
