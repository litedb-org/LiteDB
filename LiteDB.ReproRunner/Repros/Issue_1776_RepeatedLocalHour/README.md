# Rebuild moves dates in a repeated local hour by one hour

Same cause as [LiteDB issue #1776](https://github.com/litedb-org/LiteDB/issues/1776), against the published package
`6.0.0-prerelease.355`. 5.0.21 has the same bug.

The local zone is Vienna, where the clock shows 02:30 twice on 2020-10-25: at 00:30Z and at 01:30Z. The rebuild read
stored dates as local time and converted them back when writing, so both became 01:30Z.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | 00:30Z was stored as 01:30Z, without an error. |
| `FIXED:` | 10 | Both dates are unchanged. |
| other | 2 | For example the dates were wrong before the rebuild, or the local zone could not be replaced. |

The v4 upgrade, AutoRebuild, the index keys of 5.x files and other zones are covered by the registered xUnit guards.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_1776_RepeatedLocalHour
```
