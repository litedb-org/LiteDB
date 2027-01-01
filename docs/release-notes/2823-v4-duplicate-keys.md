## v4 files with duplicate keys can be upgraded

`Upgrade=true` no longer fails when a v4 file holds an `_id` twice, or keys that are equal in the collation of the new
file. One copy is imported and every other copy is reported in `_rebuild_errors`, with its content if it differs. A
unique index on another field that has duplicates becomes an ordinary index, and a call such as
`EnsureIndex(x => x.Email, unique: true)` then fails until the repeated keys are removed and the index is dropped. See
[duplicate keys in a v4 upgrade](../v4-upgrade-duplicates.md).
