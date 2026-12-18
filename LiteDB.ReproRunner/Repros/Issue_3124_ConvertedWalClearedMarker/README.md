# Issue 3124: Converted WAL with a cleared first-page format marker opens beside legacy data for some salts

Found while investigating an intermittent CI failure of
`ConvertedWalFormat_Tests.Damaged_modern_wal_beside_legacy_data_refuses_twice_without_mutation(..., "format")`
under the [v6 roadmap](https://github.com/litedb-org/LiteDB/issues/3124).

A converted WAL's first frame is a page followed by its 64-byte trailer at offset 8192, which legacy replay
reads as slot 1. Its page ID is the WAL magic, its page type is the CRC's low byte and its confirmed flag is a
salt byte. With the first page's format marker cleared, the open was refused only because those random bytes
failed legacy page checks. For about one salt in 10923 (type 0 or 2..6, flag 0) they pass and the legacy data
opens beside the converted WAL.

The same cleared marker with the first trailer cut short after its magic and position (32 bytes) opened
deterministically: legacy replay discards the incomplete slot 1 and the converted-frame check needed a whole frame.
This second shape needs two faults and predates the salt-dependent one.

The repro converts the authentic 5.0.21 v8 fixture and pairs the original legacy data with two WALs, each with the
first page's marker cleared: (A) the intact first frame re-salted into the state above, still valid by its own CRC;
(B) the conversion's own frame cut 32 bytes into its trailer. These intentionally mismatched pairs are corrupt-input
evidence, not an ordinary crash path on storage that honors sync.

The known-bad dev commit `9bd4c583a` opens both (exit 0). The candidate must refuse every open with
`INVALID_DATABASE` and keep both files byte-for-byte (exit 1). Anything else exits 2 and cannot count as a proof.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -c Release -- \
  run Issue_3124_ConvertedWalClearedMarker --ci
```
