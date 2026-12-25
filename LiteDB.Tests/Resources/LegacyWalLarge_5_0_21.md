# A legacy WAL longer than a reader's first batch

Written to `LegacyWalLarge_5_0_21.zip` by the generator of
[`LegacyWal_5_0_21.zip`](LegacyWal_5_0_21.md). A second argument makes it write a log that a reader cannot finish in its first
batch:

```bash
dotnet run --project tools/LegacyWalFixture -c Release -- \
  LiteDB.Tests/Resources/LegacyWalLarge_5_0_21.zip large
```

`plain.db` and `encrypted.db` are empty databases; `plain-log.db` and `encrypted-log.db` hold one
committed transaction with 400 `rows` documents `{_id: 1..400, value: 7 * _id, pad: 1000 × 'x'}`.
`closed-plain.db` and `closed-encrypted.db` are the data files after the checkpoint of a clean
close, with the same rows and no log. Password, producer and NuGet package are those of the
other archive (generated 2026-12-23, kernel 6.8.0-151-generic). Archive SHA-256:
`c075ca0272138fa9e7d7535d5924b9386dada7332241e12c6a3036cc46160333`.

`LegacyConversionOpenReader_Tests` uses it to prove that converting the file does not take the log
away from a reader of the same process.
