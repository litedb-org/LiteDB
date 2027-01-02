## Indexes on dates agree with queries without an index

- An index did not find `DateTime.MaxValue` east of UTC, and a unique index accepted it twice. Both work now,
  also in existing files, which their first writable open corrects. A 5.x file with a unique index that
  already holds `MaxValue` twice is still refused at its first writable open, with a duplicate key error. If a 6.0
  prerelease already stored it twice, the file opens uncorrected until one of the documents is deleted.
- **Files of 5.x and of 6.0 prereleases can hold index keys that no longer fit.** Their first writable open corrects
  the keys of dates and their order, and rebuilds computed indexes, such as `STRING($.t)` or `HOUR($.t)`. Before, such an index could
  miss documents, or find the one of the other pass of a repeated hour. If a unique index would then hold a key twice,
  for example `FORMAT($.t, 'yyyy-MM-dd HH:mm')` in a repeated hour, a 5.x file is refused and stays unchanged: drop that
  index with 5.x. A file of a 6.0 prerelease opens uncorrected: drop the index and open it again.
- `DateTimeOffset.MaxValue`, `DateTimeOffset.MinValue` and `default` in a query did not match the same value in a
  document, east or west of UTC. East of UTC, `DeleteMany(x => x.Expires < DateTimeOffset.MaxValue)` also deleted the documents
  that never expire. Such values are now equal, whatever their `Kind`.
- `DateTime.MinValue` and `DateTime.MaxValue` mean "no date". They are now the first and the last date in every time
  zone. Before, their index keys were local times: after moving a file to a machine in another zone, an index did not
  find them, and dates within one UTC offset of the end of the range could sort beyond them. **Existing files are
  corrected at their first writable open.** If two machines stored such a value twice in a unique index, or as `_id`, a
  file of a 6.0 prerelease opens uncorrected: delete one of the two documents (`DeleteMany` with a condition that only
  one of them meets chooses between two with the same `_id`) and open it again. Until the correction, queries do not use
  an index with wrong keys, nor always one that was created again since the file was opened, but another unique index than `_id` can accept such a value again. Exported JSON and CSV now name these values the
  same way in every zone (`9999-12-31T23:59:59.9999999Z`).
- `TO_UTC` and `TO_LOCAL` (`ToUniversalTime()` and `ToLocalTime()` in LINQ) no longer move `DateTime.MinValue` and
  `DateTime.MaxValue`. They became ordinary dates, so a filter such as `TO_UTC($.t) < @0` with `MaxValue` also found
  the documents that hold it.
- Indexes on parts of dates, such as `HOUR($.t)`, hold local time. The key of an inserted or updated document
  came from the date as the caller passed it, so a UTC date was stored under its UTC hour, and `Find` and
  `DeleteMany` could return or delete other documents than without the index. New keys are now always local.
- With `UtcDate = true`, `HOUR($.t)` means the UTC hour. Queries therefore no longer use an index on `YEAR`,
  `MONTH`, `DAY`, `HOUR`, `MINUTE`, `SECOND`, `DATEADD`, `DATEDIFF` or `FORMAT` unless the machine runs in UTC.
  They return the right rows, but read every document, and `ORDER BY` an expression with several values per
  document, which only an index can answer, is refused. For a fast search, compare the date itself, for example
  `$.t BETWEEN @0 AND @1`, or name the time you mean: `HOUR(TO_UTC($.t))` and `HOUR(TO_LOCAL($.t))` still use
  their indexes. The same applies to vector indexes on such an expression. An index on a sum such as `$.t + 1` is
  only left out if the query compares it with a date or groups by it. Around a change of summer time, sorting by
  such an index can still place a date one hour off, and an index on something made from the sum, such as
  `STRING($.t + 1)`, can miss a document. `TO_UTC($.t) + 1` has no such limits.
- Keys of date parts, such as `HOUR($.t)`, still belong to the time zone that wrote them. After moving a file with such an
  index to a machine in another zone, run `Rebuild()`. JSON that an older version exported in another zone can hold
  `DateTime.MinValue` and `MaxValue` as local times of that zone; they are then read as ordinary dates.
  West of UTC, JSON cannot hold the one date whose local time is exactly 0001-01-01 00:00: it is read as `DateTime.MinValue`.
  JSON of the same zone is read right, also in `INSERT ... VALUES`. In a query or an `UPDATE`, `$date` always names the exact instant.
