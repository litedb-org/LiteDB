# An index does not find DateTime.MaxValue east of UTC

Against the published package `6.0.0-prerelease.355`. An index key of `DateTime.MaxValue` is stored with the offset of the
local zone. When it was read, it lost its ticks below a millisecond, and no longer equalled the value that was searched.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The document is found without an index, but not with one. |
| `FIXED:` | 10 | It is found in both cases. |
| other | 2 | For example it was never found, or the local zone could not be replaced. |

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run MaxDateIndexLookup
```
