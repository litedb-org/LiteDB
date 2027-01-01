# DeleteMany deletes the wrong document

Same class as [LiteDB issue #1776](https://github.com/litedb-org/LiteDB/issues/1776), against the published package
`6.0.0-prerelease.355`.

Without `UtcDate`, `DeleteMany` read the `_id` of each matching document as local time and searched for it again. Moscow
had 01:30 twice on 2014-10-26: at 21:30Z and at 22:30Z of the day before. Converting that local time back always gives
the same one of the two: the first on Linux, the second on Windows. So the repro deletes each document once. It finds them through
a unique index, so that the query does not go on to a row that the old engine deleted by mistake, which is another bug (#3195).

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The other document was deleted in one of the two cases, without an error. |
| `FIXED:` | 10 | The matching document was deleted in both cases. |
| other | 2 | For example nothing was deleted, or the local zone could not be replaced. |

`Update`, `UpdateMany`, SQL, filters, sorting and other zones are covered by the registered xUnit guards.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_1776_DeleteManyRepeatedHour
```
