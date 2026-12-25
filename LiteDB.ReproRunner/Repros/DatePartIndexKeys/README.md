# An index on HOUR of a date returns other rows than the same query without it

Against the published package `6.0.0-prerelease.355`. Without `UtcDate`, documents are read with local dates, so
`HOUR($.t)` means the local hour. The index took its key from the date that the caller inserted, which can be UTC.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The index holds the UTC hour. |
| `FIXED:` | 10 | The rows are the same with and without the index. |
| other | 2 | For example the local zone could not be replaced. |

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run DatePartIndexKeys
```
