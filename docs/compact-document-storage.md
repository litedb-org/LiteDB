# Compact document storage

Issue: https://github.com/litedb-org/LiteDB/issues/2920

`CompactStorageMode` controls writes in `EngineSettings`, `ConnectionString`, and
`RebuildOptions`. `Auto` is the default: new databases use **format v12** and
compact writes when beneficial. `Legacy` always writes BSON. `Compact` also
uses compact writes, but a new empty database starts at v11 until its first
beneficial compact write. Connection strings accept `Auto|Legacy|Compact`;
the Boolean aliases still select `Compact` and `Legacy`.

This feature is stacked on v10 checksums and v11 index ordering. Writable v8/v9/v10
opens perform those earlier migrations first. Read-only opens requiring index
migration reject without changing bytes. A v11 file does not promote merely
because it is opened: its first beneficial compact write durably publishes v12
through the checksum header recovery journal before schema or compact document
pages enter the WAL. Interrupted publication is recoverable. Promotion is
monotonic through rollback, replay and checkpoint; a rolled-back compact write
can leave a v12 file containing only BSON. Older engines reject unsupported
versions. Concurrent access by different engine versions is unsupported.

All modes read BSON and compact documents. Changing the mode does not scan or
rewrite existing documents. Public `BsonSerializer` continues to produce BSON.

Explicit rebuild regenerates useful compact shapes and schema catalogs through
the temporary-file/backup process protected by rebuild recovery (#2978).
`Rebuild(new RebuildOptions { CompactStorage = CompactStorageMode.Legacy })`
produces BSON in a v11 file, retaining checksums and current index ordering.
It does **not** make the file readable by released v8/v9 engines. `Auto` rebuilds
into v12. A null rebuild option retains the engine policy; explicit options retain
the existing password/collation semantics. Reopen with `Legacy` if subsequent
writes must also remain BSON. A database in a stream, `:memory:` or `:temp:` is not rebuilt: there every
`CompactStorage` value throws ([rebuild recovery](rebuild-recovery.md#databases-without-a-file)).

## V1 layout

All integers are little-endian. DataBlock layout is unchanged. Root payloads are:

| Field | Bytes |
| --- | ---: |
| Magic `0xC14C4442` (negative Int32, never a legal BSON length) | 4 |
| Codec version `1` | 1 |
| Reserved flags `0` | 1 |
| Total encoded length, including header | 4 |
| Encoded document | variable |

Every encoded document begins with a UInt32 schema ID. ID zero means inline
fields: UInt16 count followed by (UInt16 UTF-8 name byte length, name bytes,
typed value) pairs. A nonzero ID is followed by the UInt64 schema fingerprint,
a presence bitmap of `ceil(schema fields / 8)` bytes (least-significant bit
first), then typed values for the present slots in schema order. Unused bitmap
bits must be zero. Inline documents support arbitrary nested shapes without
allocating catalog entries.

Values retain a one-byte LiteDB `BsonType` tag. Arrays use Int32 count followed
by typed values, without BSON's numeric CString keys. Documents recurse into
the document layout. Strings/binary use Int32 byte length and bytes. Guid and
ObjectId retain the public serializer's byte order. Decimal uses four Int32
parts, dates use BSON milliseconds and its min/max sentinels, and vectors use
UInt16 dimensions plus Single components. Other scalars retain their existing
width. Missing slots differ from present Null values. Field order and casing
are preserved, including `GetElements()`'s `_id`-first convention.

Collection bytes 52–67 hold `LDC1` magic, UInt32 root page, UInt32 tail page,
and UInt32 schema count. Reserved bytes in v8/v9 collections have no meaning
without this explicit marker. A Schema page (page type 6) has the normal page
header and links; byte 32 starts `SCH1`, UInt16 used payload bytes, UInt16 entry
count, and entries. An entry is UInt32 ID, UInt64 fingerprint, UInt16 field count,
and length-prefixed UTF-8 names. The fingerprint is FNV-1a-64 over the ordered,
length-prefixed definition beginning at field count. It detects mapping damage;
it is not an adversarial checksum or a checksum of document values.

## Admission and limits

An existing schema can represent an ordered, case-exact subsequence, so optional
fields reuse a superset and changing value types does not create schemas. A new
shape must be observed in two documents before admission (updating the same
document does not count as a second observation). Candidate history is only a hint:
collisions may admit a shape sooner but can never assign values to other names.
Document identity hashes can conservatively delay admission on collisions.
Candidates are bounded and survive individual transactions within one engine;
a fresh SharedEngine operation may need a bulk write to establish a new schema.

Limits are 256 schemas per collection, 128 fields per schema, 512 UTF-8 bytes per
schema field, 4096 bytes per schema entry, and 64 levels of compact nesting.
Thus persisted definitions are bounded by 1 MiB per collection (plus page
packing overhead). Admission history is bounded to 2048 hashes per engine.
Documents below 64 BSON bytes skip compact preparation. Dynamic scalar shapes
with no reusable schema skip value encoding; after 16 unsuccessful attempts a
write snapshot skips 128 scalar documents before sampling again. Large scalar
documents whose field names account for less than 10% of their BSON size also
skip preparation. A compact result must save more
than eight payload bytes; otherwise writes remain BSON and no tentative schema
is persisted. Existing logical BSON and physical document-size limits both
apply. Unused committed schema IDs are never reassigned; rebuild regenerates
only definitions needed by live documents.

Schema definitions and document pages use ordinary snapshot visibility and WAL
transactions. Write snapshots own tentative catalog objects. Only read snapshots
populate the shared catalog cache, keyed by collection page and read version.
Checkpoint clears it before read-version numbers reset. It retains at most 32
catalogs with an 8 MiB conservative accounting budget; in-flight snapshots can
also retain their own catalogs. No shared cache contains page-buffer references.

Documents are read in place: one bounded cursor walks the stored blocks, and a
value is copied only when it becomes a `BsonValue` or crosses a block boundary.
Filters, sort keys, group keys, scalar projections and counts evaluate the stored
bytes as they do for BSON, and a read that needs only some root fields skips the
others. Skipping decodes nothing but still validates everything, including text and
field names as strict UTF-8, duplicate names, counts, depth and the exact payload
length. A damaged compact document is therefore refused by every query that reads
it, whichever fields the query uses. This is stricter than BSON, where text is
checked only when it is read: a query can pass over a damaged BSON document that
its filter rejects, or report the damage, depending on how it reads the documents
at that point. It never returns a document that it could not decode completely,
unless the query needs only some of its fields. If a damaged BSON document holds a
field twice, the document has the last value, but a query that reads only some fields,
such as `Count` with a filter, takes the first one, so `Count` and `Find` can differ
for it. A write encodes into one rented buffer. The write plan
owns that buffer and returns it whether the write succeeds or fails.

Decoders bound lengths/counts before allocation, enforce nesting and schema-chain
limits, and validate markers, page ownership, IDs, fingerprints, fields, and
bitmap padding. Normal compact failures throw `LiteException.CORRUPT_DOCUMENT`
with collection, schema ID, and document address. Rebuild reports/skips damaged
compact documents under the existing recovery policy; it never guesses another
schema. Public BSON and unrelated engine metadata retain their existing codecs.

## Validation and measurements

Run `python3 scripts/test-compact-compatibility.py` for generated v8, mixed-v12,
array-only-v12, and encrypted fixtures, old-engine rejection in direct/shared
modes, and a BSON rebuild validated by the current engine and rejected by LiteDB
5.0.21. Both plain and encrypted BSON rebuilds must persist v11 without compact
schema pages. Run the existing vector compatibility
script too. Focused tests are selected with `FullyQualifiedName~Compact`.

The benchmark harness is `tools/CompactStorage`. See the immutable
[measurement artifacts](https://github.com/litedb-org/LiteDB-Artifacts/tree/d0451a8d4854ffccc65becbad5135938307edbd1/pull-requests/2937-compact-document-storage)
for each implementation stage, raw runs, methodology, storage savings, and
remaining throughput costs. The
measurements predate the `Auto` policy and compare explicit compact and legacy
writes.
