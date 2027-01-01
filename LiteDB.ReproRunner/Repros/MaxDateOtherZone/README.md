# An index does not find DateTime.MaxValue written in another time zone

Against the published package `6.0.0-prerelease.478`. The index key of `DateTime.MaxValue` was a local time of the machine
that wrote it. After moving the file to a machine in another time zone, the index did not find it. 5.0.21 has the same fault.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The document is found without the index, but not with it. |
| `FIXED:` | 10 | It is found in both cases. |
| other | 2 | For example it was never found, or the local zone could not be replaced. |

`DateTime.MinValue`, the primary key and the correction of existing files are covered by the registered xUnit guards.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run MaxDateOtherZone
```
