# A rebuilt filter returns the rows of another filter with the same text

Found while fixing [LiteDB issue #3198](https://github.com/litedb-org/LiteDB/issues/3198). Reproduces against
the published package `6.0.0-prerelease.355`.

The optimizer drops `OR false` from `x AND (y OR z OR false)`. It rebuilt the filter without the parentheses
around `y OR z`, so its text became `(x AND y OR z)`, which is another filter. Compiled functions are cached by
text, so the filter that ran first decided what both returned.

The repro counts with `(x AND y OR z)` and then calls `DeleteMany` with the rebuilt filter.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | `DeleteMany` removed five rows, two of which do not match its filter. |
| `FIXED:` | 10 | `DeleteMany` removed the three matching rows. |
| other | 2 | For example any other count, or an exception. |

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3198_RebuiltFilterText
```
