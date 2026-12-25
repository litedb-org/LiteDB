# PR 3230: the log of a private database is readable for everybody on Unix

The data file has mode `0600`, but the log beside it was created with what the umask leaves, usually
`0644`. The documents of the last commits are in the log, so every account that may enter the
directory could read them. A rebuild made the data file itself `0644`.

The repro sets the umask of its own process to `022`, so the result does not depend on the machine.

## Expected outcome

- Known-bad `5.0.21`: exit `0` with `REPRODUCED`. The log contains a marker text that was just
  written, and others may read the log.
- Fixed source: exit `2` with `FIXED`. The log and the rebuilt data file have mode `0600`.
- Anything else exits `1` and satisfies neither variant.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3230_LogFileRights
```
