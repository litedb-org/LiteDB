# Vector query semantics and file compatibility

Fixes [upstream issue #2881](https://github.com/litedb-org/LiteDB/issues/2881).

## Query planning

Ordinary predicates, projections, grouping, and ordering consider only ordinary
skip-list indexes (`IndexType == 0`). Vector indexes have their own access path.
`VECTOR_SIM(field, target)` and `field VECTOR_SIM target` both evaluate cosine
distance `1 - dot(a, b) / (length(a) * length(b))` through the ordinary SQL pipeline.
Scalar cosine predicates stay separate from
API metric thresholds even when combined with an explicit vector query. API
arguments select the vector index and target; scalar predicates remain residual
filters and prevent premature ANN candidate truncation. Explicit `WhereNear` and `TopKNear` calls
continue to use the selected vector index's metric (including minimum similarity
for dot product).

SQL vector expressions use the ordinary query planner, including bounded ordering
queries. Ordinary WHERE indexes remain eligible; a vector index does not override
them. SQL never uses HNSW, including `ORDER BY VECTOR_SIM(...) LIMIT k`, and SQL
`EXPLAIN` never reports `VECTOR INDEX SEARCH`. This is a behavior change: ANN is
available only through the explicit `TopKNear` and `WhereNear` APIs. Sorting uses
the existing temporary-file sorter.
They preserve documents with missing, invalid, zero-length, or dimension-mismatched
vectors and use the scalar expression's null distance and normal null ordering.
SQL predicates remain in the normal pipeline so null comparison rules are
identical with and without an index. Adding an index does not remove these rows.

Explicit `WhereNear` / `TopKNear` queries may use approximate HNSW top-k search
when they have a finite limit, no offset, residual filters, includes, or grouping,
and their complete ordering is provided by that search. This remains approximate:
the graph's candidate search does not guarantee exact nearest-neighbor recall.
With a matching vector index, these APIs search valid vector hits and do not
synthesize undefined neighbors. Without a matching index, they use ordinary scalar
cosine evaluation, including null distances and normal null ordering. That fallback
can return documents with undefined vectors.

Indexed vector queries with residual operations, offsets, or no finite limit
evaluate all valid vectors through the collection's primary index. They do not
inherit HNSW's default 32-candidate ceiling. Queries apply filters, grouping,
requested sorting, offset, and limit in the normal pipeline. Sorting is removed
only when bounded ANN supplies the complete requested ordering.
Descending order, secondary keys, and an independent vector target retain their
requested sort. Explicit vector APIs reuse the index metric score for matching
primary keys, including Euclidean and dot-product ordering with secondary keys.
`WithScore` preserves those metric scores through complete evaluation, includes,
projection, and sorting. Scored query snapshots retain the same API predicate
identity as their copied WHERE terms, so scoring preserves both metric thresholds
and eligibility for bounded ANN. Computed index expressions retain their canonical
expression source, including expressions such as `COALESCE($.Embedding, [0,1])`.
Expression matching preserves string-literal case while allowing field-name case
differences, so computed expressions selecting different vectors cannot share an
index or replace each other's ordering.
For hand-built `Query` objects, an unparseable `VectorField` selects no vector
index; ordinary predicates and ordering still execute. Public vector API overloads
continue to validate their expressions when the query is constructed.

A query supports at most one `WhereNear` predicate. Combining it with `TopKNear`
requires the same expression and target, in either call order. A repeated
`WhereNear` or a mismatched combination throws `InvalidOperationException` before
changing the query. This avoids silently evaluating an earlier API threshold as
scalar cosine. Matching `TopKNear` calls retain the threshold; an ordinary scalar
`Where` predicate remains a separate cosine condition.

Exact vector evaluation streams projected documents, retains only the current
row's score, and sorts keys and addresses through the existing temporary-file
sorter. Sorted documents are reloaded by address. It does not retain an entire
collection of documents in memory. A selective projection still reads the vector
field needed for scoring. Exact scans require O(N) distance work and sorting can
require O(N log N) work and temporary disk space. Simple bounded top-k queries
retain the existing ANN performance characteristics. Equal-distance neighbors
have no specified relative order unless the query supplies a tie-breaker.

## HNSW graph connectivity

**Limitation: files above 8,192 pages.** Deleting or updating a vector first
certifies that no other node still links to it, with a census of the data file's
pages that gives up above 8,192 pages (64 MiB at 8 KiB per page, counting every
collection and free page in the file, not only the vector index). In a larger
file the first delete or update of an indexed vector therefore cannot be
certified: the document mutation succeeds, the index is flagged, and from then on
every vector query on it, including bounded `TopKNear`, is answered by an exact
scan of the documents. Results are correct; the index gives no speed-up.
Inserts do not flag it. To detect the state, read `vectorRepairDeferred` in
`$indexes` or look for `VECTOR EXACT SCAN (REPAIR DEFERRED)` in the query plan; a
trace warning is queued when it is entered. `Rebuild()` clears the flag and
restores approximate search, and the next delete or update in a file that is
still above the limit sets it again. Decision: this is accepted for this change
because it replaces silent graph corruption with correct, visible, slower
queries; it is not the intended end state. Removing the dependency of deletes on
a file-size-bounded census is a requirement in
[issue #3156](https://github.com/litedb-org/LiteDB/issues/3156).

New construction preserves a connected, reciprocal level-zero graph.
Construction applies the [HNSW diversity heuristic (algorithm 4)](https://arxiv.org/abs/1603.09320)
to the construction candidates. At level zero, an existing link is pruned only
when a two-hop path already replaces it; if all links may be bridges, an isolated
new node subdivides an existing link. Local deletion repair preserves all existing
survivor edges and bridges split components using spare neighbour slots.
This addresses [issue #3141](https://github.com/litedb-org/LiteDB/issues/3141).

The node layout, eight neighbours per level, metadata lengths, and file versions
are unchanged. Existing indexes remain readable, including disconnected graphs
made by older releases and connected graphs that already hide vectors from search.
Opening a file does not repair its graph, and neither opening nor querying detects
or flags a hidden vector: finding one costs a query per stored vector. An explicit
`Rebuild()` regenerates vector indexes from preserved documents and repairs those
graphs; it uses the existing rebuild recovery protocol and is not forced on open.
Until rebuilt, such a graph can still omit neighbours from bounded `TopKNear`;
complete evaluation (no finite limit, an offset or a residual filter) reads every
valid vector and is not affected. **Stop all
old-version writers before running Rebuild**: they can reintroduce disconnected
graphs even after a new-version rebuild. Old binaries parse the same bytes but do
not enforce the deferred-repair signal described below; do not use them on an
index awaiting repair.

Deletion repair uses a branching-proportional budget B, each node with M=8 links.
The base allowance is 1,024 expanded nodes. B is the base multiplied by the
integer average of (former neighbour degree - 1), with a minimum multiplier of
one: 1,024..7,168 nodes for M=8. Sparse paths keep the original base limit; wider
neighbourhoods get more connectivity-proof work, independently of collection size.
It verifies reciprocal paths (at most M additional reverse-link reads per
expanded node). Degree zero needs no search; degree one checks its backlink.
Multi-source BFS stops when former neighbours meet, or bridges fully exhausted
components to the one remaining frontier. It need not exhaust a large surviving
component. Before mutation it verifies enough spare endpoints exist. Asymmetric
links or insufficient spare endpoints defer repair instead of throwing. Existing
component edges are preserved; at most 2*(M-1) bridge endpoints are written.
Connectivity planning uses O(B*M) address memory and O(B*M) link work, with
bounded owner bookkeeping for M seeds. Finding a document's vector node and
selecting a new root retain their pre-existing O(V+E) worst-case reads.

Connectivity is not enough for search. A best-first search abandons a path once its
result list (32 candidates by default) holds only closer vectors. Former neighbours
that stay connected only through a long detour are therefore never returned again,
not even for their own value, although every link is valid and reciprocal. Deletion
checks for that. Every former level-zero neighbour is queried for its own vector
before the removal: root descent, then the default 32-candidate level-zero search.
The query finds it when its results contain the node, or eight candidates at least
as close (equal vectors, or larger dot products): a bounded top-k of up to eight can
then legitimately return those instead. The neighbours found are the witnesses. They
are queried again when the whole mutation is done: after the removal for a delete,
and after the insert of the new vector for an update, because that insert can drop
links too (#3156). Before #3156 only neighbours the pair analysis called *exposed*
were checked, and an update checked them before its insert; a new root or the insert
then hid unchecked ones. A witness found before and hidden afterwards is linked the
way insertion links a new node: to the closest candidate its own query reaches, with
the insertion rules for full neighbour lists. Each such link is checked by the
query, because making room in a full candidate can drop the link the query reached
it through; an attempt that does not make the neighbour findable is undone,
including the links dropped for it, before the next candidate is tried. A re-link
can still drop a link another witness was found through, so a pass that re-linked
anything is followed by one more, and the count is taken at the end. Each witness
costs one query before and one after (at most M = 8 of each), a re-link at most 32
candidates with two link attempts and one query each. This work is outside the
connectivity budget.
Measured on hosted runners against the same code without this check (64
dimensions, median per operation over five rounds of 100): deletes and updates
are 5% to 34% slower at 10,000 vectors and 7% to 71% slower at 1,000; at 2,000
vectors of 2,048 dimensions, 17% to 42%. Decision: this cost is accepted. Those
figures predate #3156, which queries every former neighbour (up to eight queries
before and eight after) instead of only the exposed ones; they have not been
re-measured.

This maintains one property: **a delete or update does not hide a neighbour of the
removed vector that a bounded query found before.** It is not a promise that every
stored vector is returned for its own value. Neighbours that were already hidden,
and vectors hidden by an insert or by construction, are left as they are; see
[issue #3156](https://github.com/litedb-org/LiteDB/issues/3156). If no candidate
can take a link to a hidden neighbour, the mutation still succeeds and the index
keeps answering from its graph, which is valid, reciprocal and connected. Repair is
**not** deferred for this: lower recall for one vector does not justify exact scans
for the index. Such a vector stays stored. Complete evaluation returns it, and so
does every query after `Rebuild()`; a bounded `TopKNear` can miss it until then.

The transaction collects these vectors and publishes them only when it commits; a
rollback discards them. `$indexes` then reports `vectorRelinkFailures` for each
index: the vectors that committed deletes and updates left hidden since this
engine opened. One trace warning per index is queued for the transaction, with
its count (`... could not re-link N vector(s) hidden by deletes in one
transaction; bounded queries can omit them until Rebuild()`). The count is kept in
memory only: it is not persisted, restarts at zero on every open (so it stays at
zero for connections that open the engine per operation) and is lost with the
process, as is a warning not yet delivered. Hosted measurements on uniform random
64- and 2048-dimension data saw 0 to 3 such vectors per 1,000 deletes and updates.

Before freeing any node, a separate reverse census checks every allocated vector
node in the collection at all four levels. An incoming-only edge, or a census
that cannot finish within 8,192 physical database pages, retains the deleted
node as a tombstone and defers repair. This includes references from disconnected
components and prevents slot reuse while any uncertified reference survives.
The census scans physical page ownership, including full pages missing from free
lists; it adds up to 8,192 page reads plus bounded node/link inspection per page.
The cap applies to the whole file, so unrelated collections and free pages can
also cause conservative deferral. Connectivity-proof and dirty-page bounds above
do not bound total delete reads.

If repair cannot be certified within the budget, the document mutation still
succeeds. Its transaction sets bit 7 of the existing `CollectionIndex.Reserved`
byte before any graph mutation, retaining the old tree. While deferred, **all
public vector queries, including bounded `TopKNear`, scan current documents
exactly** using the index metric, thresholds, filters, scores and normal sort /
limit pipeline. They never dereference stale graph document pointers. This
costs O(N*D) scoring plus the query pipeline's sorting work (potentially spilling
to temporary storage), rather than ANN traversal. Applications can inspect
`vectorRepairDeferred` in `$indexes`, or `VECTOR EXACT SCAN (REPAIR DEFERRED)` in
the query plan. A best-effort trace warning is queued once when a transaction first enters
deferred state, not for each query or retry; an aborted transaction can therefore
have emitted a warning too. Applications must configure a Trace listener to
capture it. Listener delivery runs on another thread without the writer's execution
context, so listeners cannot reenter an incomplete document mutation. Direct internal ANN searches still refuse with error 142 and a
message derived from `ConnectivityRepairBudget`; the public planner uses scans.

Each later vector write retries a bounded reconciliation from every physically
allocated vector page in the collection and current primary-key documents. It
never reads retained stale DataBlocks. The physical census must fit within
1,024 database pages. The retry input allowance is separately 1,024 units: one
per allocated vector node (including disconnected nodes) and M per current
document per vector index. It reconstructs at most 128 current vectors across
all vector indexes with normal HNSW construction. The legacy format records
collection ownership without per-index node ownership, so reconciliation also
reconstructs sibling vector indexes instead of guessing which index owns an
orphan full page.
Successful reconstruction, old-node reclamation and signal clearing share the
write transaction. The input is bounded independently of N; normal reconstruction
has additional bounded construction work, worst-case quadratic in that small
input, and vector storage cost proportional to its dimensions. It is not a
1,024-total-read bound for reconstruction. Attempts that do not fit make no graph
changes and retain exact-query mode. There is no durable progress cursor or
background worker: each retry restarts its bounded scan. **Large retained graphs
do not have guaranteed incremental convergence**; `Rebuild()` guarantees complete
reconstruction and signal clearing. This is an open owner design question for
PR #3142, not a promise of background convergence. Until repair / rebuild / drop,
retained stale vectors consume space. Commit, rollback, WAL recovery, checkpoint
and reopen preserve the graph / document / signal transaction atomically.

Dropping a vector index performs an unbounded physical census and releases every
collection vector node and external payload, then reconstructs surviving sibling
vector indexes from current documents in the same transaction. This can require
additional temporary space, materializes surviving sibling vectors in memory
(O(total sibling vectors * dimensions)), and evaluates the sibling expressions;
failures roll back the drop. Dropping the collection releases all vector pages once without
reconstructing siblings. Empty roots and disconnected full pages are included.

No node or metadata length, reserved-byte position or file-version changes, and
no forced legacy rebuild. Older engines preserve but ignore the bit; stop old
writers before repair or Rebuild and do not use them on a deferred index.

Approximate recall with an exploration budget below the graph size remains
approximate. Equal-distance neighbours retain unspecified relative order.
Search quality beyond the property above (construction, recall on high-dimensional
data, vectors hidden by inserts) is tracked in
[issue #3156](https://github.com/litedb-org/LiteDB/issues/3156) and is not changed here.

Level sampling uses one process-wide generator. Each engine call creates its own
index service, and a generator per service repeats its first draw whenever two are
seeded alike; .NET Framework seeds from the tick count, so single inserts within
one tick all got the same level.

`LiteDB.Fuzz` separates structure from quality. The raw integrity verifier checks
structure exactly, including that every node is reachable from the root at level
zero and that the root is on the highest level. It also replays the search for
every stored vector's own value (an evenly spaced sample of 2,048 beyond that
size) and reports the vectors it does not return as `vectorHidden` in the run
metrics; that count never fails the integrity verdict. A flagged index is not
replayed: its retained graph is no longer maintained. The `vector` target runs the
verifier every 25 steps and asserts what the index can hold: results are live,
unique, correctly scored and ordered; a query whose exploration factor
`max(4k, 32)` covers every live vector returns the exact top-k; a delete or update
hides a neighbour of the old vector that a bounded query found before only when it
counted that vector in `vectorRelinkFailures`; and the index is never flagged at
these sizes. Each of these checks has a self-test that fails on the injected
violation. It no longer asserts a recall floor for queries that explore fewer
candidates than there are vectors (#3156).

## Legacy v8/v9 migration and vector format 11

BSON-only databases use **format v11** and Auto compact databases **v12**. Both protect vector pages and the
persisted comparison changes described in [index compatibility](collation-runtime-compatibility.md).
Writable opens of v8/v9 files migrate indexes automatically; read-only opens that
need migration request a writable open first. Simple member-path vector indexes
retain their graph and metadata. Computed vector indexes are regenerated because
comparison changes can affect their expressions. Existing v7 `Upgrade=true`
rebuild and read-only upgrade semantics remain available.

The v11 boundary is durably written before migrated pages enter WAL and cannot
be lowered by rollback, replay, or checkpoint. Encryption and caller-stream
wrappers forward durable flushes. Released v8/v9 readers reject v11, including
ordinary databases. Unknown versions report `UNSUPPORTED_FILE_VERSION`. Do not
change the version byte to bypass this protection.

## Validation

`Issue2881_VectorPlanning_Tests` compares indexed results with a full-scan cosine
reference, including more than 32 documents, filtering, offsets, strict bounds,
grouping, descending ordering, and distance ties.
`Issue2881_UndefinedVector_Tests` covers missing/invalid/zero/non-finite vectors,
null ordering, bounded and composite sorts, SQL predicates, and grouping. The initial test-only commit
also corrects an existing test that asserted the broken removal of secondary sort.
Its focused run had 22 failures and 9 passing regressions before the fix.

`Issue2881_VectorExecution_Tests` covers ordinary filter-index selection, metric
ordering with includes, parser arity, and projected exact queries spilling sort
keys to temporary storage. Its initial execution tests had four failures and one
passing regression before the query follow-up fix.

`Issue2881_VectorFormat_Tests`, `Issue2881_VectorPromotion_Tests`, and
`Issue2881_VectorPromotionFailure_Tests` cover version gating, unchanged ordinary
files, the current format through commit/rollback, older WAL headers, encryption, shared
connections, concurrent writes, failed writes/flushes, and vector rebuild. These tests now include the v11 index-migration boundary. Existing
recovery fixtures run with their original version headers.

Run `python3 scripts/test-vector-compatibility.py` for the cross-version check.
It uses separate processes for the current library and NuGet LiteDB **5.0.21**.
The current engine migrates ordinary legacy files and retains their contents.
The old engine then refuses read/write/rebuild/upgrade without changing the data
file. Current files with vectors or empty vector indexes remain readable by the
current engine. This runs for plain and encrypted files, along with vector rebuild
checks, in Linux CI. Run `scripts/test-index-compatibility.py` for the persisted
ordering and unique-collision migration matrix.

`Issue2881_VectorPredicate_Tests` distinguishes scalar cosine predicates from API
thresholds, index selection, targets, and candidate limits. Together with
`Issue2881_DurablePromotion_Tests` and `Issue2881_ReadOnlyUpgrade_Tests`, the review
reproduction commit had 12 failures and 3 passing regressions before the fixes.
Durability tests track the underlying file's durable flush and inject failures
there for plain/encrypted promotion; v7 upgrade tests use existing fixtures and
verify backups and read-only access. Header savepoint coverage verifies that
restoring an older buffer retains the promoted version.

`Issue2881_VectorComposition_Tests` and the bounded scored-query sort-spill test
cover Euclidean/dot-product parity, projection, snapshot reuse,
computed expressions, ANN eligibility, and rejected API combinations. The separate
review reproduction commit has 18 failing cases before the fixes.

`Issue2881_VectorAggregate_Tests` covers repeated aggregates over included documents
for threshold and top-k queries, with and without included-field filters. Its
separate test-only commit reproduces four failures. Aggregate replay reapplies
includes after reloading each document by address, preserving the bounded document
memory usage of exact vector execution.
The aggregate replay fix also applies to ordinary queries. `AggregateIncludeReplay_Tests`
covers an ordinary secondary index with repeated `FIRST` and `SUM` expressions,
including filters on referenced fields and sorted/unsorted execution. No vector
data or index is involved in that fixture.

`Issue2881_VectorExpressionIdentity_Tests` covers literal-sensitive index selection,
API composition, scalar ordering, and field-name casing. Its test-only commit
reproduces eight failures and retains one passing field-name control.
`Issue2881_QuotedVectorField_Tests` adds eight regressions for quoted member names,
including computed expressions and both API composition orders. Quoted path
identifiers retain case-insensitive matching; quoted values remain case-sensitive.

## Durable flush cost

Durable flush requests now reach the underlying file through the encryption and
caller-stream wrappers. This changes promotion, checkpoint, recovery-marker
writes, and stream initialization where that helper is used. Checkpoints on
previously soft-flushed encrypted/custom file streams now include a real disk sync,
so their latency depends on the storage device. WAL commit still uses parameterless
`Flush()` in `WriteLogDisk`; the change does not add fsync to every commit.
`DiskService`'s other header flush is `MarkAsInvalidState`, not the WAL commit path.

Run `dotnet run --project tools/VectorFlushProbe -c Release -p:TestingEnabled=false`
for a small production-build probe using real data and WAL files through caller
streams. It warms the stream pools, disables automatic checkpoints, performs
1,000 separate ordinary transactions, checkpoints, and promotes before vector
commit. A local Linux/.NET 8 sample produced:

| Mode | Phase | Time (ms) | Data durable flushes | WAL durable flushes |
| --- | --- | ---: | ---: | ---: |
| Plain | 1,000 commits | 99.788 | 0 | 0 |
| Encrypted | 1,000 commits | 110.359 | 0 | 0 |
| Plain | Checkpoint | 24.230 | 1 | 0 |
| Encrypted | Checkpoint | 34.024 | 1 | 0 |
| Plain | Promotion before commit | 5.960 | 1 | 0 |
| Encrypted | Promotion before commit | 5.163 | 1 | 0 |

These are single local timing samples; filesystem caching, encryption, and storage
latency affect them. The flush counts establish the operation boundaries; a
production throughput comparison needs repeated runs on representative storage.
