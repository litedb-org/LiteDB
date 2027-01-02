# A filter with nested OR and AND ends the process with a stack overflow

Reproduces [LiteDB issue #3198](https://github.com/litedb-org/LiteDB/issues/3198) against the
published package `6.0.0-prerelease.355`.

The optimizer drops `OR false` from `(a = 1 OR LENGTH(b) = 2) AND (c = 1 OR false)` and builds a new
predicate from the remaining operands. It compiled the first operand again under its own text. When
that operand ran, the original function found the new one in the delegate cache, and the two called
each other. A stack overflow cannot be caught, so a child process runs the filter.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The child ended with a stack overflow. |
| `FIXED:` | 10 | The child counted the two matching rows. |
| other | 2 | For example a wrong count, another exception, or a child that did not end. |

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3198_NestedOrAndOverflow
```
