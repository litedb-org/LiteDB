# Issue 3190: An ordinary index on a field holding a BsonVector blocks the collection after the first insert

Reproduces [LiteDB issue #3190](https://github.com/litedb-org/LiteDB/issues/3190).

The index page reader took the key type from 6 bits, so a `BsonVector` key (type 100) was read back
as type 36. After the first such key, operations that walk the index threw `NotImplementedException`.

## Expected outcome

- Known bad, LiteDB `6.0.0-prerelease.355`: exit `0`. The second insert throws.
- Candidate (the in-repo source): exit `1`. Insert, query, update, delete and `DropIndex` succeed.
- Any other outcome exits `2` and fails the proof.

The permanent guard is `Issue3190_Tests`.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3190_VectorIndexKey
```
