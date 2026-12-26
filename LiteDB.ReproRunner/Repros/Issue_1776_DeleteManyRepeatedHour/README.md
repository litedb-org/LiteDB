# DeleteMany deletes the wrong document

Same class as [LiteDB issue #1776](https://github.com/litedb-org/LiteDB/issues/1776), against the published package
`6.0.0-prerelease.355`.

Without `UtcDate`, `DeleteMany` read the `_id` of each matching document as local time and searched for it again. Moscow
had 01:30 twice on 2014-10-26, at 21:30Z and at 22:30Z, and converting that local time back always gives the first.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The first document was deleted, without an error. |
| `FIXED:` | 10 | The second document was deleted. |
| other | 2 | For example nothing was deleted, or the local zone could not be replaced. |

`Update`, `UpdateMany`, SQL, filters, sorting and other zones are covered by the registered xUnit guards.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_1776_DeleteManyRepeatedHour
```
