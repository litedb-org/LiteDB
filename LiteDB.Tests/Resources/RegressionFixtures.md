# Regression fixtures written by released LiteDB packages

The fixtures below were written for PR #3027 (IO regressions since 5.0.21) by the published
LiteDB 5.0.21 and 6.0.0-prerelease.114 NuGet packages, not by this repository's engine. The
tests that read them assert how the current engine reads, migrates or refuses real files of
those versions. This file records,
per issue #3034 §5, the producer, the generator, the runtime, the configuration, any bytes
changed afterward, the pinned hashes, the expected outcome and why each fixture is kept.

## Location

The archives are not committed to this repository. They live in
[`litedb-org/LiteDB-Artifacts`](https://github.com/litedb-org/LiteDB-Artifacts) under
`compatibility/fixtures/<archive>`, at the revision `Resources/artifacts.json` pins together with
each archive's SHA-256. Tests resolve them with `ArtifactFixtures.Path("<archive>")`
(`$LITEDB_ARTIFACTS_DIR/<path>` when set, else a per-user cache, else a download of the pinned
revision); `scripts/test-5021-regression-compatibility.py` resolves them the same way. Every
resolved file is verified against its pinned hash.

A fixture is pinned in `artifacts.json` by the change that first consumes it, together with its
consumers; a section here may precede that pin (DropIndex and Vectors are pinned with the
legacy vector/index metadata fix).

The generators were rebuilt from the recorded commands of the session that made the fixtures
(the original scratch programs were not kept):

- `tools/RegressionFixtures5021`: every `*_5_0_21.zip`, one subcommand per fixture (the
  `DropIndex` subcommand is registered by the change that adds `DropIndex.cs`).
- `tools/PrereleaseVectorFixture`: the entries of `Vectors_6_0_0_prerelease_114.zip`.

Later fixtures were written by the committed generator itself and are described there and in the
README of the artifacts directory, not in the sections below: `tools/VectorFreePagesFixture` wrote
`VectorFreePages_6_0_0_prerelease_355.zip` and `tools/VectorKeysFixture` wrote `VectorKeys_6_0_0_prerelease_355.zip`.

## Producers

| Package | NuGet `.nupkg.sha512` (base64 SHA-512) | SHA-256 of the `.nupkg` | Assembly loaded |
| --- | --- | --- | --- |
| LiteDB 5.0.21 | `Sg9EKJwqWNSbDd1jl34+3pS/fD7klgC7ke2yF9A6yhejWK42IczS5LNaYrIjP/cCbzq5NKtq+Zj1fXcs6BCRkw==` | `938a4f5f9d6a28383de8ccfcbdb8897e78432399215232cf38dbf147e03ec167` | `lib/netstandard2.0/LiteDB.dll` 5.0.21.0, SHA-256 `ae31ac6a93549217b9e8b81497d1ee831658ade6df9e1ee20f2838f22de5e218` |
| LiteDB 6.0.0-prerelease.114 | `AyU6Fs2e53WGiwDMwIkRy7WgrKjhuxXg+DhnuYkAk0QgmJcL6OoECu3Fyg/9VBAWRFjvvI8zyimrFQqYyn7y2g==` | `0d23347a50f1ab9e9bac4e0fb27d33b9187be017a4dd90469843480103eff54e` | `lib/net8.0/LiteDB.dll` 6.0.0.0, SHA-256 `b4055de8b53452c0df6bd2e462ec78f0271a4574ed991a9cf7b27d3924685af6` |

## Environment

All files were written on 2026-09-27/28 (UTC) on Linux x64: Ubuntu 24.04.4 LTS, kernel 6.18.44,
ext4. The .NET SDK was 10.0.401 with runtimes 10.0.12 and 8.0.31. `LANG` was unset, so the
current culture was the invariant culture and 5.0.21 stored collation LCID 127 with IgnoreCase
in every header. Both generators pin the invariant culture, so any host writes the same
collation.

The original programs targeted two frameworks, which decided the runtime:

| Runtime | Fixtures |
| --- | --- |
| .NET 10.0.12 (`net10.0`, Release) | WalCrash, DropIndex, EncryptedWalCrash |
| .NET 8.0.31 (`net8.0`) | ConcurrentWalCrash, ForeignWal, Vectors (vectors.db and vectors-encrypted.db from a Debug build) |

Both runtimes load the same package assembly. The generators target `net8.0`. To run them on
.NET 10 as the first group was, set `DOTNET_ROLL_FORWARD=LatestMajor`. Child processes inherit
the setting.

## Regenerating

From the repository root, into an empty directory:

```sh
dotnet run --project tools/RegressionFixtures5021 -- WalCrash /tmp/fixtures/WalCrash
DOTNET_ROLL_FORWARD=LatestMajor dotnet run --project tools/RegressionFixtures5021 -- EncryptedWalCrash /tmp/fixtures/EncryptedWalCrash
dotnet run --project tools/PrereleaseVectorFixture -- /tmp/fixtures/Vectors
```

The subcommands are `WalCrash`, `EncryptedWalCrash`, `ConcurrentWalCrash`, `ForeignWal` and
`DropIndex`. The
`_5_0_21` suffix and `.zip` are also accepted. Each run writes exactly the entries of that
fixture and prints the SHA-256 of each file. It also prints what the package reads back. Reads
that were part of the original recipe run on the fixture file; all other checks run on copies
in a temporary directory, which also holds the scratch files.

The pinned archives were made with Python, with the entries in the order listed below:

```sh
python3 -c "import zipfile; z = zipfile.ZipFile('WalCrash_5_0_21.zip', 'w', zipfile.ZIP_DEFLATED); z.write('crash.db'); z.write('crash-log.db'); z.close()"
```

`ConcurrentWalCrash_5_0_21.zip` alone was made with Info-ZIP (`zip -q ... c.db c-log.db`).

5.0.21 draws skip-list node levels from a fixed-seed randomizer that lives for the whole
process. The originals ran several steps as separate processes, so the generator runs those
steps as child processes too. This lets index pages match. Reordering or merging steps changes
the index pages but not what the file contains.

A regenerated archive gets a new hash. Publishing it means adding it to LiteDB-Artifacts and
pinning the new revision and hash in `Resources/artifacts.json` in the same change.

### What a regeneration reproduces

Regenerated bytes differ from the pinned ones. They are not expected to match:

- **Header creation time.** 5.0.21 stores the creation time in header bytes 68..75, and a WAL
  carries it in every header page it commits.
- **Encryption.** Encrypted files get a new random salt, so every encrypted byte differs.
- **Vector-index pages (prerelease.114 only).** `VectorIndexService` draws node levels from an
  unseeded `new Random()`.
- **Crash timing.** The images depend on when the files were copied or the process died.
- **ZIP metadata.** Timestamps and compression output differ.

What must match is the logical content. That means the same entry names and page counts, the
same collections, documents, index names and expressions, and the same pragmas. Crash images
must hold the same WAL transactions and confirmation pages, and each fixture must produce the
consumer outcome listed below.

Verified on 2026-09-28 with the generator run on .NET 8.0.31:

| Fixture | Regenerated compared with pinned |
| --- | --- |
| WalCrash | `crash-log.db` byte-identical; `crash.db` differs only in the creation time |
| DropIndex | each file differs only in the creation time |
| EncryptedWalCrash | salt and ciphertext differ; decrypted (AES-256-ECB, PBKDF2-SHA1 key) every page is identical except the creation time |
| ConcurrentWalCrash | `c.db` differs only in the creation time; `c-log.db` has the same 13 pages (transactions 2 to 4, committed pages 58 and 59) and differs only in the creation time of its two header pages |
| ForeignWal | same 4 pages (collection, data, index, confirmed header with LastPageID 1732); differs only in the header's creation time |
| Vectors | plain files differ in the creation time, in the vector pages (page type 5) and in one byte of vector metadata on each collection page; data and skip-list index pages are identical; read with prerelease.114, all three files (the encrypted one too) hold the same documents, index definitions and nearest-neighbour results, and document 2 of `vector-salvage.db` is still unreadable |

With the regenerated entries zipped in place of the pinned ones, the consuming test classes
passed (`net10.0`, Release, `TestingEnabled`), as they did with the pinned files.
ConcurrentWalCrash was also regenerated on .NET 10.0.12 with the same result.

The pinned headers also corroborate their provenance. Each one's creation time lies within
seconds of its recorded generator run; for example, the time in `crash.db` of WalCrash is
2026-09-27 23:30:31.

## Fixtures

### WalCrash_5_0_21.zip (`e8785c4d6`)

`crash.db` and `crash-log.db` are a process-crash image with committed WAL transactions.
The program opened `Filename=<path>` (direct connection, no password, default pragmas). It
indexed `value` in collection `docs`, inserted `{_id: 0..99, value: 0}` and checkpointed. It
then updated `_id` 0..19 to `value: 7` and inserted `{_id: 100, value: 7}`; these commits
exist only in the WAL. The same process copied both files while the engine held them open,
then exited with `Environment.Exit(0)` without disposing. No bytes were changed afterward.
5.0.21 recovers 101 documents, 21 of them with value 7.

The current engine is expected to behave as follows:

- A writable open converts the file and keeps every commit (101 and 21).
- `ReadOnly=true;Legacy Index Scan=true` reads the same without writing.
- While a shared reader holds a snapshot, or the shared reader registry cannot be inspected,
  the conversion is refused with `LOCK_TIMEOUT` and both files stay byte for byte; it converts
  once the reader is gone.
- With a committed page appended that is beyond both files, or is not a page, the open fails
  with `INVALID_DATABASE` (103) and changes neither file.
- With a torn tail appended to its WAL, the conversion keeps every commit.

Consumers: `LegacyWalSharedMigration_Tests`, `LegacyWalTornTail_Tests`,
`LegacyWalPageBound_Tests` (also as the data file beside ForeignWal),
`scripts/test-5021-regression-compatibility.py`, and the ReproRunner proofs
`Issue_3027_LegacyWalConversion` and `Issue_3027_ForeignLegacyWal`. It is retained as the real
5.0.21 WAL that the legacy conversion must drain.

### DropIndex_5_0_21.zip (`e8785c4d6`, items added in `ac2a81f48`)

Three files, each written by one process with `new LiteDatabase(path)` and closed normally.
Nothing was patched.

- **`customers.db`:** collection `customers` with indexes Name, Age and CustomerId, 200
  documents `{_id: i, Name: "n"+i, Age: i%90, CustomerId: "C"+i}`, then `DropIndex("Age")`.
- **`items-a.db`:** collection `items` with 50 documents `{_id: i, <field>: <field>+i}`. It had
  indexes on CreatedAt, Phone and Status, then dropped CreatedAt and Phone.
- **`items-b.db`:** the same collection shape with indexes on LastLogin, Score, CustomerId,
  Country and Status, then dropped CustomerId, LastLogin, Country and Score.

The two `items` layouts are two of 40 seeded random layouts; they are the two that failed.
5.0.21 leaves the tail of the old index list on the collection page, and itself keeps
inserting, updating, deleting and indexing in all three files.

The current engine is expected to behave as follows:

- A writable open migrates each file, and the collection stays writable.
- Every interrupted-migration image recovers writable.
- A vector index added later keeps its metadata.
- A non-writable stream opens read-only without migrating, and the file stays unchanged.

Consumers: `LegacyDroppedIndex_Tests` (and, with the caller-stream changes,
`LegacyReadOnlyStream_Tests` and `ReadOnlyStorageEngine_Tests`). It is retained because the
stale tail was once read as vector metadata, which failed every insert after migration. Its
scenario in `scripts/test-5021-regression-compatibility.py` exercises all three layouts against the production assembly.

### EncryptedWalCrash_5_0_21.zip (`5873fde3c`)

`crash.db` and `crash-log.db` form an encrypted process-crash image. The program used
`Password=wal-secret` and `Pragma("CHECKPOINT", 0)`. It indexed `value` in `docs`, inserted
`{_id: 0..59, value: 0}` and checkpointed. It then updated 0..9 to value 7 and inserted
`{_id: 60..64, value: 7}`, which exist in the WAL only. Both files were copied while the engine
held them open, and then the engine was disposed. Nothing was patched. 5.0.21 recovers 65
documents, 15 with value 7.

The current engine is expected to convert the file on a writable open with the password, also
with a torn tail of 16 or 100 bytes appended, and to read 65 and 15 twice. Consumer:
`LegacyWalTornTail_Tests`. It is retained for the encrypted legacy WAL, whose torn tail is not
a whole AES block.

### ConcurrentWalCrash_5_0_21.zip (`3c502e92f`)

`c.db` and `c-log.db` were made by a reviewer's program in two processes, both with
`Connection=direct`.

1. The first process wrote collections `a` and `b` with 10 documents each and closed.
2. In the second, a worker thread opened an explicit transaction on `a` with 300 inserts of
   1,000 characters, which took page IDs 7..57 without writing them. The main thread committed 3
   inserts of 6,000 characters into `b` (new pages 58 and 59). After 2 s the process killed
   itself with `Environment.FailFast`.

Nothing was patched. The data file has 7 pages (LastPageID 6); the WAL has 13 pages whose
committed headers raise LastPageID to 58 and 59. 5.0.21 reopens it with a=10 and b=13.

The current engine is expected to accept these legitimate committed pages above the data file's
LastPageID. Writable and read-only (legacy index scan) opens read b=13 (3 with `_id` >= 100)
and a=10. Consumers: `LegacyWalPageBound_Tests`, `scripts/test-5021-regression-compatibility.py`.

### ForeignWal_5_0_21.zip (`3b8744cdf`)

`foreign-log.db` is the WAL of another database. The reviewer's program inserted 10,000
documents of 1,000 characters into `big` and closed. It reopened with `Connection=direct`,
inserted `{_id: 1, v: "foreign"}` into a new collection `fresh` (committed with its header,
LastPageID 1732), slept 2 s and called `Environment.FailFast`. Only the WAL is kept; the 14 MB
data file is discarded. Nothing was patched.

The foreign pairing is made by the tests: they place this WAL beside WalCrash's `crash.db`,
whose creation time differs.

The current engine is expected to refuse every open with `INVALID_DATABASE` (103), "commits the
header of another database": default, read-only legacy scan, and `Auto-Rebuild=true`. Neither
file changes. Its header page (WAL page 3), with LastPageID raised to cover a far page, is
refused the same way. Consumers: `LegacyWalPageBound_Tests`,
`scripts/test-5021-regression-compatibility.py` and the ReproRunner proof
`Issue_3027_ForeignLegacyWal`.

### Vectors_6_0_0_prerelease_114.zip (`cf92a407d`, `vector-salvage.db` added in `e94c95b1a`)

The prerelease stores vector indexes in FILE_VERSION 8 files, with a vector section after a
collection page's index list.

- **`vectors.db` and `vectors-encrypted.db`:** written with no password and with
  `Password=vector-secret`. Collection `docs` holds `{_id: 1..40, name: "d"+i, Embedding: [i, 1]}`
  with index `name` and vector index `embedding` on `$.Embedding` (2 dimensions). Collection
  `computed` holds `{_id: 1..20, Embedding: [1, i]}`, with every fifth Embedding null, and
  vector index `coalesced` on `COALESCE($.Embedding, [0, 0])`. Nothing was patched.
- **`vector-salvage.db`:** written in a later process. Collection `vectors` holds `{_id: 1..3,
  a: "keep-i", b: "u-i", v: [i, 1]}` with vector index `vv` on
  `IIF(SUBSTRING(COALESCE($.b, 'x'), 1, 2) = '-0', $.v, $.v)`, checkpointed and closed.
  Post-processing: the same program overwrote the length of `b` in document 2 with `0x7FFFFFF0`.

`e94c95b1a` rebuilt the archive with the unchanged first two entries plus `vector-salvage.db`.

The current engine is expected to behave as follows:

- A writable open migrates `vectors.db` and `vectors-encrypted.db`, and their vector indexes stay
  usable.
- Rebuild and auto-rebuild keep those indexes with no `_rebuild_errors`.
- In-test copies with a rewritten index list report the vector index instead of throwing.
- For `vector-salvage.db`, `Auto-Rebuild=true` keeps documents 1 and 3 and the vector index `vv`,
  and reports document 2 because its vector value cannot be computed.

Consumer: `PrereleaseVectorFile_Tests`.

### DuplicateKeys_4_1_4.zip (#2823)

LiteDB v4 files (file version 7) with keys that a v5 file cannot hold twice.

- **`issue2405.db`:** the file attached to issue #2405, unchanged. `ItemInfo` has 31 documents; five string `_id`
  values are stored twice, and only `.MeasPointChartSettings` has two different contents.
- **`collisions.db` and `collisions-encrypted.db`** (password `v4-secret`): written by the LiteDB 4.1.4 package with
  `dotnet run --project tools/DuplicateKeysFixture -- <empty directory>` on .NET 8. `rows` has `_id` values that differ
  only in case, `users` has a unique index `Email` with such keys and a unique index `Code` without, `tagged` has a
  unique index with several keys per document. Only `collisions.db` has stored files, in two pairs of ids that differ
  in case; once the kept file has more chunks, once the other one. Nothing was patched.

The current engine is expected to upgrade each file, to keep one copy per key and to report the others in
`_rebuild_errors`. Consumers: `Issue2823_Tests` and the ReproRunner proof `Issue_2823_UpgradeDuplicateKeys`.

### Names_4_1_4.zip (#2823)

`names.db`, written by the LiteDB 4.1.4 package with the same program. It has collection names with a dash or a leading
digit, indexes on fields with a dash, index names that become equal, and an index with `MinValue` and `MaxValue` keys.
Nothing was patched; some tests replace a few bytes in their own copy.

The current engine is expected to import every document and to follow `docs/v4-upgrade-names.md`. Consumers:
`Issue2823_Names_Tests` and `Issue2823_Tests`.

## Pinned bytes

| Archive (SHA-256) | Entry | Bytes | SHA-256 |
| --- | --- | ---: | --- |
| `WalCrash_5_0_21.zip` `3ecc257b66fd94112f39f3b275d7e182c18ecb2e5ebeaa3361fafa682243679a` | `crash.db` | 40,960 | `a02cbef380ddb854b291614080ae974bf3de6832677c702e776fe98de32bbce7` |
| | `crash-log.db` | 516,096 | `2ae0e11a904ab5dcb1607bc249a60f88fa1c70f94dc9a5f740871583e5726259` |
| `DropIndex_5_0_21.zip` `ea5cf8ae44699ad3f153066f9210fc260126d060a20337afa56a54fd51b4b029` | `customers.db` | 106,496 | `f35d8ecad0572e4173140b544d1b49177ed4779dbdf8fd0adff37314b835e34c` |
| | `items-a.db` | 57,344 | `07119a463046f1a2894e00a280cbef85d2e23abb8d25c414a7b8989410bd51f7` |
| | `items-b.db` | 81,920 | `272d71c7b08c7e442c23b258d53a1aea35672d7bd9a620a0f1b68d50cb7b287f` |
| `EncryptedWalCrash_5_0_21.zip` `bdc7ce05c9098a98bc6b1e7b2fcf001bfa5da8d2961f2ec71170871a851bae92` | `crash.db` | 49,152 | `80d9897f9e4f66cfa6a087a8e9935500413c65f03c8cf115d914f2a69c7417c4` |
| | `crash-log.db` | 57,344 | `61d08c167743f7d84bbeb40c1e4f82617232d659693fb5d8c18f5d0913fcec1f` |
| `ConcurrentWalCrash_5_0_21.zip` `d47ec8e861374618066f9467bcc5979ad38ff9ea782ee8d81279f3e95c4cd131` | `c.db` | 57,344 | `e28b1668c47e7d3742d73c307f36a38ff8f00453474d5fe708d1c02fee87b692` |
| | `c-log.db` | 106,496 | `c6c960a560259877db6c10b8b6f872e435c3da23755afb1e630312d327c89883` |
| `ForeignWal_5_0_21.zip` `5fccf47b7fba0b1ab3d1682fc698de1657f72f77ec6d08240c7442232876cdfc` | `foreign-log.db` | 32,768 | `0ef3c0ef9b2ebed5c1193bf6054843d39c792eb668d09c9563610ccd5d8a519a` |
| `Vectors_6_0_0_prerelease_114.zip` `419ac1e867e8af98354f826137fa4dd7ee31df81ff5017b71f15600db745ffa1` | `vectors.db` | 90,112 | `538abeb144036eece8068af2543b0ee22140fcd17af53fc29d633d09afce4f5c` |
| | `vectors-encrypted.db` | 98,304 | `605ec25fd7c257af74d2c9bd9de19e8b5d9441cf0a7fccbe7154608c94e6bcf2` |
| | `vector-salvage.db` | 40,960 | `9dd0174b37712814fff89468b31c58cd64c61275b0581983c8bfba20da55d5e2` |
| `DuplicateKeys_4_1_4.zip` `a67961b710c54e8e40a9e35032833c9d704a6f85004fd7f5a0de5949e57126bf` | `issue2405.db` | 32,768 | `65891347e8e8c87ff2ff4ab90f47c2b87884dd22d2c80cfe36affafe171752f4` |
| | `collisions.db` | 3,186,688 | `5e6ac91a566055c199a7743b325031bfd3be901b5162e9f15d0dc3d480112b6c` |
| | `collisions-encrypted.db` | 98,304 | `6f4c27f1320db8db260f31224439b9bb7d675ded1ecc7156064818c9fcd06851` |
| `Names_4_1_4.zip` `5c01d14e8bdf36224c181ac7ba8a06d8d7cdfeddc13aa1efabeb358e55cc9f0b` | `names.db` | 180,224 | `f78018b9b852492a3acb2c841cb998d2d9ec43f744345b36d9cb8f1aeae4c5a8` |

## Provenance limits

Each base file was written by the package named in its archive. The tests depend on these points:

- **`vector-salvage.db` was byte-patched after the package closed it:** a BSON string length set
  to `0x7FFFFFF0`.

- **The crash images are not power cuts.** WalCrash and EncryptedWalCrash are copies the writer
  process made of its own open files. ConcurrentWalCrash and ForeignWal are left by a process
  that died.
- **ForeignWal is a real 5.0.21 WAL, but a pairing made by the tests:** it is placed beside
  another database's data file.
- **ConcurrentWalCrash and ForeignWal came from a reviewer's program in the same session**, which
  also ran the 5.0.21 package.
