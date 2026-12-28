# Issue 3150: legacy Turkish field names and typed queries

Reproduces the compatibility regression in [LiteDB issue #3150](https://github.com/litedb-org/LiteDB/issues/3150).
It writes a legacy-shaped document and unique index, then opens them with the invariant camel-case
mapper. The fixed source must migrate the document and recreate the index so typed queries and
uniqueness continue to work after a file-backed reopen.

The known-bad PR commit reproduces the missed-query behavior; the fixed source must report
`FIXED_VERIFIED`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3150_LegacyFieldQueries
```
