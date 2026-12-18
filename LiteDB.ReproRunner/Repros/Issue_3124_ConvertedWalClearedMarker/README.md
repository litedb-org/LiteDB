# Issue 3124: Converted WAL with a cleared first-page format marker opens beside legacy data for some salts

Found while investigating an intermittent CI failure of
`ConvertedWalFormat_Tests.Damaged_modern_wal_beside_legacy_data_refuses_twice_without_mutation(..., "format")`
under the [v6 roadmap](https://github.com/litedb-org/LiteDB/issues/3124).

A converted WAL's first frame is a page followed by its 64-byte trailer at offset 8192, which legacy replay
reads as slot 1. Its page ID is the WAL magic, its page type is the CRC's low byte and its confirmed flag is a
salt byte. With the first page's format marker cleared, the open was refused only because those random bytes
failed legacy page checks. For about one salt in 10923 (type 0 or 2..6, flag 0) they pass and the legacy data
opens beside the converted WAL.

The repro converts the authentic 5.0.21 v8 fixture, re-salts the intact first frame into such a state (still
valid by its own CRC), clears the marker and pairs it with the original legacy data. This intentionally
mismatched pair is corrupt-input evidence, not an ordinary crash path on storage that honors sync.

The known-bad dev commit `9bd4c583a` opens it (exit 0). The candidate must refuse both opens with
`INVALID_DATABASE` and keep both files byte-for-byte (exit 1). Anything else exits 2 and cannot count as a proof.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -c Release -- \
  run Issue_3124_ConvertedWalClearedMarker --ci
```
