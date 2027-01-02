# Query planning and execution

Use this for optimizer rewrites, indexes, INCLUDE, replay, LIKE, sort, and vectors.

## Rewrites must preserve results and failures

- Optimizer rewrites must use the execution collation for comparisons that can
  contain strings, including nested BSON values. Do not intersect separate ANY/ALL
  predicates as though they constrained one scalar value.
- Validate the complete pure Boolean shape before pushing bounds into membership
  branches. Separate OR shape validation from value evaluation; preserve leaf
  order and bindings, and avoid temporary branch lists for rejected shapes.
- Empty intervals must still validate subsequent bounds so invalid bindings and
  throwing arithmetic preserve filter fallback. A primary-key candidate must not
  bypass flat empty ranges when that changes residual errors.
- Cache only fixed query-local metadata, never bound values. Sharing Boolean
  results is safe only for plain immutable Boolean `BsonValue`s; projected
  containers and parameter documents stay independent. Keep short circuits and
  required type errors.

## Index identity and scan lifetime

- `CollectionIndex.BsonExpr` is lazy for persisted indexes: ordinary reads use
  canonical text and existing keys. Keep new-index validation eager; maintain
  keys and execute vector expressions through the property.
- The stored text of an index decides its keys, for the first build as for later writes.
  It is the `ExactSource`.
- Both forms of an `ANY` predicate search an index on `Tags[*]` or `MAP(Tags[*] => ...)`, so
  where the path is no array an indexed `Tags ANY = 5` misses a row that a scan finds. An index
  on `MAP(Tags => ...)` has the keys of both forms; for the `[*]` form the predicate stays a
  filter. Every other expression may use only an index with its exact text, apart from the
  letter case of a proven scalar member path (see below). `ORDER BY` on a
  sequence works only through an index that serves it, and returns the documents that have a
  key there: an index on `MAP(Tags[*] => ...)` leaves out those where the path is no array, one
  on `MAP(Tags => ...)` returns them for either form.
- Earlier versions always stored the ambiguous `Source`, and the keys may belong to either
  form. `EnsureIndex` still recognizes such an index, but an expression with a hidden
  conversion elsewhere, such as `COUNT(MAP(Tags => @))`, no longer uses it. Drop the index
  and create it again. `Rebuild` gives it the keys of its text, the `[*]` form; on a unique
  index those can collide, and then writes and `Rebuild` fail until the index is dropped.
  An old index on `a - -1` was stored as `a--1`, which reads as `a` and a comment: after a
  `Rebuild` it is an index on `a`, and ensuring it by name fails.
- `EnsureIndex` accepts an existing index on the other form, unless the call asks for a
  unique one and the index has a new, exact text: that index guarantees nothing about the
  other form. An index with the text of the `[*]` form is accepted even then, because it may
  come from an earlier version. To have both guarantees, name both indexes yourself.
- A vector index on the other form gives a query only its metric, not its entries: the
  query measures every document. (The entries of an index that an earlier version stored
  count as those of its text, right or wrong, until `Rebuild`.) A query without any index would
  measure cosine distance.
- Set `Index.SingleKeyPerDocument` only after matching a scalar IR expression
  or a canonically escaped scalar root-field path to the stored definition.
  Raw member names may resemble multikey or computed expressions; use the
  shared path formatter.
- Case-insensitive identity requires a proven scalar MEMBER_PATH chain rooted
  in the document, literal member names, and bounded depth. Root-only lookups
  still require canonical escaping. Never compare arbitrary expression text
  ignoring case: computed expressions can contain case-sensitive string literals.
- Multikey and unproven scans need document-address deduplication. Every scan of a
  write snapshot needs it, for scalar, unique and primary keys too: a write between
  two rows can move a returned document into a later scan interval. Decide by
  `Snapshot.Mode`, not `Query.ForUpdate`: a plain query gets the write snapshot when
  its transaction already wrote to the collection or a write call consumes the query.
  Read snapshots never change, so their one-key scans stream without an address set.
  Vector queries and index creation need no filter: the first collect or sort all hits
  before returning a row, and no caller code runs while the second scans.
  Test key-moving updates, read order, duplicate keys, page release, and rollback for
  new access paths.
- `UpdateMany`, `DeleteMany` and `ForUpdate` loops change the document that a scan just
  returned, which frees all its entries in a multikey index. On a write snapshot take
  the next address from `IndexService.GetFollowing`, which skips that document, before
  returning a row, and never go back to a node chosen before an earlier row. Skip only
  for returned rows: after a key that does not match, the next entry of the same
  document still counts.
  Look no further than the end of the scan, or a query that seeks many values gets
  quadratic. A loop guard on such a scan must use the current page count and allow
  for both the old and the new entries of the changed documents.
- Any other change under an open query goes through `OpenRows`. Before a write call changes, deletes or
  inserts a row, or drops an index, it calls `Snapshot.BeforeUpdate`, `BeforeDelete` or
  `BeforeInsertOrDropIndex`, before it holds a page. Unless only the returned row changes, each open query
  of that write snapshot then reads the rest of its result as data-block addresses, after its filters,
  offset and limit (a sorted one has them already). So membership, order and window are those of the start.
  Groups and aggregates are computed to the end instead. A new way to change rows or indexes needs this
  call; a new query stage that keeps addresses or loads rows late needs `OpenRows`.
- A row read ahead is left out if it was deleted (its address may belong to a new row) and tested again
  if it was updated. The conditions of the index are tested at the update, with the document as its keys
  are made from it (`WithStoredDates`: the caller's dates can be of another kind), the filters when the row is reached. Both
  use a copy of the parameters. If an included collection changed, every later row is tested again, for a sorted query
  also when its own collection is on a read snapshot. See `Issue3195_Model_Tests`.
- Errors of the query wait for the loop; storage failures prevent the change. Exception types do not tell
  them apart: code that reads or decodes a file marks what it throws with `ReadFailure`.
- Deduplication and range rewinding must agree with the active collation.
  Distinct source values can still seek the same collation-equivalent key.

## INCLUDE and replay

INCLUDE can replace stored members, including reference metadata supplied by the
referenced document. Do not consume a filter or ordering with an index on an
affected path; retain indexes for proven disjoint paths. Apply the same dependency
test to Boolean ranges and common-guard candidates. A leading common guard is only
necessary, so retain the original OR filter if it still reads resolved references.
Resolve parent references before nested children and preserve these semantics in
projections, scored queries, and aggregate replay.

Replay addresses are loader-specific: `IndexLookup` uses an index-node position, which `OpenRows`
turns into a data-block address before another row changes, because index nodes can go;
`DatafileLookup` uses a data-block address. Keep `RawId` consistent with the loader
that receives it during sort/aggregate replay.

## LIKE and temporary sorting

LIKE compares one UTF-16 code unit at a time using the execution collation.
Do not replace comparisons with ordinal checks or absorb neighboring surrogate
or combining characters. Consume the whole value, distinguish literal NUL from
pattern exhaustion, and make input progress on wildcard retries. Terminal `%`
accepts the remainder immediately. Compare changes against the independent test
reference, including `_` after `%` and repeated trailing characters.

Only ordinal collations keep all keys with a LIKE prefix next to each other. Walk them
in index order from the end where the scan starts: a descending scan starts at the last
key with the prefix, which can exist when no key equals the prefix. .NET sorts half a
surrogate pair at the end of a text before every whole pair when it ignores case, so
never seek with one.

Temporary sort keys use the extended string/binary headers from index pages.
Decode with `ExtendedLengthHelper`: lengths count UTF-8 bytes, can exceed 255,
and must preserve full non-length type codes, including vectors. During multi-block
merge ties, retain the active block first, then original block order. Test actual
spill and merge boundaries, not only in-memory order.

## Vector query composition

Keep scalar `VECTOR_SIM` semantics separate from API thresholds using an index's
metric. Copy vector filter identity and score/projection metadata when cloning a
query. Preserve computed expressions and quoted paths during index selection;
validate conflicting API calls before mutating the query. See
[vector scores](../vector-search-scores.md) and
[vector compatibility](../vector-query-compatibility.md).

Use `tools/QueryOptimizationBenchmarks` for per-change end-to-end measurements.
