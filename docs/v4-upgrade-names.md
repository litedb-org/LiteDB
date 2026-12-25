# Names in a v4 upgrade

LiteDB v4 accepts names, fields and index keys that the current version refuses or reads differently. `Upgrade=true`
imports all documents of such a file (duplicates of an `_id` have [their own rules](v4-upgrade-duplicates.md)). Each change below, except where noted, has a row in `_rebuild_errors`.

## Collections

A dash, or another character that is not allowed, becomes an underscore. A name that starts with a digit gets an underscore
in front.

| v4 | after the upgrade |
| --- | --- |
| `my-data` | `my_data` |
| `my-data`, if `my_data` exists too | `my_data_2` |
| `2019` | `_2019` |
| `-files` | `_files_2`, because `_files`, `_chunks` and `_rebuild_errors` have a meaning of their own |

Valid names never change. The same file always gives the same names. Change the names in your program, or call
`RenameCollection` after the upgrade.

## Indexes

- **Name:** only the letters a to z and digits stay, at most 32, as in the names that `EnsureIndex` creates from an
  expression. This has always been so and is not reported. New, and reported: if two names become equal, the index
  whose name did not change keeps it and the other one gets a number (`Address.City` and `AddressCity` give
  `AddressCity_2` and `AddressCity`). A name that starts with a digit gets an underscore in front, and a name of which
  nothing stays becomes `index`.
- **Field with a dash:** v4 reads `$.first-name` as one field. The index is created on `$.["first-name"]`, so it has the
  same keys as in v4. This is not reported. In your queries, write `$.["first-name"]` too.
- **Keys:** if an imported document has a key that an index cannot hold any more (`MinValue`, `MaxValue`, or a function
  fails), the index is left out. The documents are complete.
- **Expression:** an index is left out if its expression is not valid any more (for example `ALL(...)`), or if the file
  could not store it as it is. An expression with more than 300 symbols, or with `LPAD` or `RPAD`
  whose length is not a plain number below 1000, is left out too, because a damaged file could make it run for minutes. The same applies if the indexes of a collection need more space than its page has, which
  takes many long expressions.
- **Not reported:** v4 ignores the rest of an expression behind its first complete part, so an index on `$.a = 1` or
  `$.a && $.b` is created on `$.a`. A second index on `$._id` is left out, because the `_id` index does the same. Functions and operators
  follow the rules of the current version, so an index can have other keys than in v4 (`$.date + 1`, `STRING($.long)`).

Tests: [Issue2823_Names_Tests](../LiteDB.Tests/Issues/Issue2823_Names_Tests.cs).
