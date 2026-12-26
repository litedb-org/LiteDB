# Duplicate keys in a v4 upgrade

A LiteDB v4 datafile can hold keys that a v5 file cannot hold twice:

- the same `_id` more than once (#2405);
- keys that v4 keeps apart and the collation of the new file does not, for example `azAZ09` and `azaz09` in the
  default case-insensitive collation (#1740);
- dates less than a millisecond apart, which v3 keeps apart in the index and stores as the same value in the documents.

`Upgrade=true` upgrades such a file. No document disappears silently: it is imported, or it is in `_rebuild_errors`.
The original file stays byte for byte as `<name>-backup.db` (with a number if that name is taken).

One case is not detected, and also exists in databases of this version: an `_id` that is a document or array with a date in the
last hours of the year 9999, upgraded in a time zone east of UTC. All copies are then imported, and `FindById` does not find
them. Upgrade such a file in UTC.

To keep keys that differ only in case, upgrade with a case-sensitive collation, for example `Collation=en-US/None`.

## Which copy is kept

- **`_id`:** the copy that v4 lists first (`FindAll` order) is imported. A copy
  that no index entry leads to or names, or whose `_id` differs from the key of its entry, comes after all others: the file
  is damaged, or an update in v4 wrote the `_id` in another spelling that v4 calls equal. Dates that v3 cut to the millisecond
  in the document only are no such difference and keep their place. The same file always gives the same result.
- **Stored files:** the same rule selects the entry in `_files`. If two file ids differ only in spelling, the chunks of
  the kept one are imported and those of the other are reported, so the two files are not mixed. If the *same* file id is
  there twice, the ids cannot tell whose chunks they are: each chunk follows the `_id` rule, and the report asks you to
  check the file. Chunks without any entry in `_files` are imported like other documents.
- **Unique indexes on other fields:** documents with different `_id` values are different records, so none is dropped.
  The index is created without the unique option and the report names it. If your program calls
  `EnsureIndex(x => x.Email, unique: true)` or `EnsureIndex("Email", unique: true)` at its start, that call then fails with
  "already exist and is not unique", as it does for every ordinary index. (With a name and an expression,
  `EnsureIndex("Email", "$.Email", true)`, it leaves the index as it is if the upgrade [kept its name](v4-upgrade-names.md#indexes).) To restore the unique index, remove the repeated
  keys, drop the index and create it again. A unique index with several
  keys per document (`$.Tags[*]`) also becomes an ordinary one. It cannot be restored, because v5 has no such index:
  call `EnsureIndex` without `unique: true` for it, otherwise the call fails.

## The report

Each row of `_rebuild_errors` has the usual fields. A row for a document also has:

| Field | Content |
| --- | --- |
| `documentId` | the `_id` of the copy that was not imported |
| `keptId` | the `_id` of the imported document; absent for a chunk that was left out with its file |
| `document` | the complete copy; absent if it is identical to the imported document |
| `part`, `parts` | only for a copy that is split over several rows |

`document` holds BSON bytes, which `BsonSerializer.Deserialize` reads, if a row could otherwise exceed a limit: for a copy
nested deeper than 100 levels, and for one close to the document size limit of 16 MB. The latter is split: join the bytes
of all its rows in the order of `part`.

It also holds the original BSON bytes of a copy with field names that differ only in case (`name` and `Name`), which the
message says. This version keeps one of these fields, and so does `BsonSerializer.Deserialize`. To see both, read the
bytes with another BSON library, or the document in the backup with v4. Such a copy is never called identical.

Rows have numbers as `_id`. If the v4 file already has a collection named `_rebuild_errors`, they get ObjectIds and are
added to it. Its indexes, except `_id`, are then left out and reported, because a report row could have a key that they
refuse.

A rebuild of a v5 file is unchanged: a new collation that makes two keys equal fails and leaves the database as it was.

Damaged v4 files are described in [legacy file validation](legacy-file-validation.md#upgrading-damaged-v3v4-files),
names that v5 does not accept in [names in a v4 upgrade](v4-upgrade-names.md).
