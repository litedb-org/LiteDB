# Query.And binds to only a part of an OR condition

Reproduces the bug against the published package `6.0.0-prerelease.355`. 5.0.21 has it too.

`Query.And("a = 1 OR a = 2", "b = 1")` joined the two texts without parentheses, and `AND` binds
stronger than `OR`. The result was `a = 1 OR (a = 2 AND b = 1)`, so `DeleteMany` also deleted a
document with `a = 1` and `b = 2`.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | Three documents were deleted, one of them wrongly. |
| `FIXED:` | 10 | Only the two documents that match both conditions were deleted. |
| other | 2 | Another result or an exception. |

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run QueryAnd_LosesGrouping
```
