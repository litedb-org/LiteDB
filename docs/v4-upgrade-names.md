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

- **Name:** only the letters a to z and digits stay, at most 32. This has always been so and is not reported. If your
  program calls `EnsureIndex` with a name and an expression, use the new name, or the call creates a second index. New, and reported: if two names become equal, the index
  whose name did not change keeps it and the other one gets a number (`Address.City` and `AddressCity` give
  `AddressCity_2` and `AddressCity`). A name that starts with a digit gets an underscore in front, and a name of which
  nothing stays becomes `index`.
- **Field with a dash:** v4 reads `$.first-name` as one field. The index is created on `$.["first-name"]`, so it has the
  same keys as in v4. This is not reported. In your program, write `$.["first-name"]` too: in a
  query, `$.first-name` is a subtraction, and `EnsureIndex("first-name")` or `EnsureIndex("name", "$.first-name")` fails
  with "already exist with a differnt expression". LINQ calls for a property with `[BsonField("first-name")]` work
  unchanged. In the same way, `&&` and `||`
  in a filter become `AND` and `OR`. If one side is only a field or a calculation and no side is a comparison with a value
  (`@.active && @.shown`), or the condition of `IIF` is only a field, the index is left out, because it would refuse documents without that field.
- **Keys:** if an imported document has a key that an index cannot hold any more (`MinValue`, `MaxValue`, or a function
  fails), the index is left out. The documents are complete.
- **Expression:** an index is left out if its expression is not valid any more (for example `ALL(...)`), or if it belongs
  to v3 and its field is no valid path, such as `First Name`. It is also left out if it starts with `$.` and no field name that v4
  can read follows, such as `$.["name"]`: v4 indexes the whole document then. The same applies if the indexes of a collection need more space than its page has, which
  takes many long expressions.
- **Limits:** a damaged file could hold an expression that runs for minutes or fills the memory. An index is therefore left
  out, and the report names the reason, if its expression has
  - more than 300 symbols;
  - filters nested more than two levels deep;
  - a filter that uses the root (`$.a[@.x > $.max]`), because its value could be as large as the document;
  - more than ten paths, or documents or arrays (`{...}`, `[...]`, `ARRAY(...)`) nested more than three levels deep;
  - `*` as a value, or `ITEMS` unless it is the whole expression or directly inside a function such as `MAX` or `COUNT`;
  - the function `JSON`, separators in `JOIN` that are not plain texts of up to 100 characters together, or lengths in `LPAD`,
    `RPAD` and `FORMAT` that are not plain numbers or not below 1000 together.

  The same applies to the last indexes of a file with very many different long expressions. Create such an index again if you
  need it.
- **Words:** in a filter, v4 ignores the rest behind `AND`, `OR`, `IN`, `LIKE`, `BETWEEN`, `ANY` or `ALL`, which are operators
  now. An index with such a word in brackets is left out and reported.
- **Not reported:**
  - v4 ignores the rest of an expression behind its first complete part, so an index on `$.a = 1` or `$.a && $.b` is created
    on `$.a`, and one on `ITEMS($.a)[0]` on `ITEMS($.a)`. `EnsureIndex` with the old expression then fails: use the short
    one.
  - v4 does not know `null` as a value in a filter (`@.x = null`) and ignores the rest from there. Here the index is created on
    the whole expression, so its keys can differ, and it can refuse later documents without a field of the filter. With any
    other word behind a complete comparison (`@.x > 1 foo`), the index is left out and reported.
  - A second index on `$._id` is left out, because the `_id` index does the same.
  - v4 finds a field only in its exact spelling, and an element only by one digit: an index on `$.Name` (the documents have
    `name`) or `$.a[10]` holds only nulls in v4, and the values after the upgrade.
  - Functions and operators follow the rules of the current version, so an index can have other keys than in v4
    (`$.date + 1`, `STRING($.long)`), or refuse a later document (`SUBSTRING` with a field as its start or length).

Tests: [Issue2823_Names_Tests](../LiteDB.Tests/Issues/Issue2823_Names_Tests.cs).
