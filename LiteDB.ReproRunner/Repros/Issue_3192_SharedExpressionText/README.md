# One filter decides the result of another one with the same text

Reproduces LiteDB issues [#3192](https://github.com/litedb-org/LiteDB/issues/3192) and
[#3199](https://github.com/litedb-org/LiteDB/issues/3199) against the published package
`6.0.0-prerelease.355`.

`$.Tags ALL > 1` tests the value itself where `Tags` is no array. `$.Tags[*] ALL > 1` tests nothing
there and is true. Both have the same `Source`, which was the key of the cache of compiled
expressions, so the first one that ran decided the result of both.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The second filter returned the count of the first. |
| `FIXED:` | 10 | Each filter returned its own count in both orders. |
| other | 2 | Another count or an exception. |

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3192_SharedExpressionText
```
