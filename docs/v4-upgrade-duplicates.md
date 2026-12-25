# Duplicate keys in a v4 upgrade

A LiteDB v4 datafile can hold keys that a v5 file cannot hold twice:

- the same `_id` more than once (#2405);
- keys that v4 keeps apart and the collation of the new file does not, for example `azAZ09` and `azaz09` in the
  default case-insensitive collation (#1740).

`Upgrade=true` upgrades such a file. No document disappears silently: it is imported, or it is in `_rebuild_errors`.
The original file stays byte for byte as `<name>-backup.db`.

To keep keys that differ only in case, upgrade with a case-sensitive collation, for example `Collation=en-US/None`.

## Which copy is kept

- **`_id`:** the copy that v4 lists first (`FindAll` order) is imported. If a damaged index does not reach a copy,
  it comes after all others. The same file always gives the same result.
- **Stored files:** the same rule selects the entry in `_files`. Chunks are imported only if they belong to exactly the
  file id that was kept, so two files are never mixed. All chunks of the other file are reported.
- **Unique indexes on other fields:** documents with different `_id` values are different records, so none is dropped.
  The index is created without the unique option and the report names it. `EnsureIndex(..., unique: true)` then leaves
  it as it is. To restore it, remove the repeated keys, drop the index and create it again. An index with several keys
  per document is treated the same way, because v5 cannot make it unique.

## The report

Each row of `_rebuild_errors` has the usual fields and `collection`. A row for a document also has:

| Field | Content |
| --- | --- |
| `documentId` | the `_id` of the copy that was not imported |
| `keptId` | the `_id` of the imported document; absent for a chunk that was left out with its file |
| `document` | the complete copy; absent if it is identical to the imported document |

A document nested deeper than 100 levels is stored in `document` as BSON bytes (`BsonSerializer.Deserialize` reads
them), because a row could otherwise exceed the nesting limit.

A rebuild of a v5 file is unchanged: a new collation that makes two keys equal fails and leaves the database as it was.
