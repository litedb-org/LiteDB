# Mapper scenarios answered by LiteDB 5.0.21

`MapperScenarios_5_0_21.zip` contains `scenarios.txt`: for each section of `MapperScenarios5021.All()`
(`LiteDB.Tests/Database/Compatibility5021Scenarios.cs` and `Compatibility5021LinqScenarios.cs`) the lines that the
published LiteDB **5.0.21** NuGet package produced.

- `storage / <mapper> / <id type>`: file storage under 25 mapper configurations and 7 ID types. The lines show the
  stored `_files` records with a hash of their bytes, what is read back, and what each query finds.
- `documents / <mapper>`: LINQ on a `BsonDocument` collection with captured values, under 12 mapper configurations.
- `closed expressions`: sub-expressions that LiteDB evaluates before the query runs, three times each.

`Compatibility5021_Tests` compares this build with the text and lists the intended differences.

Generator, only needed when the scenarios change:

```bash
python3 scripts/generate-5021-mapper-corpus.py
```

Recorded producer: Linux x64, SDK 10.0.400, net8.0, Release, 2026-12-24. NuGet package SHA-256:
`938a4f5f9d6a28383de8ccfcbdb8897e78432399215232cf38dbf147e03ec167`. Archive SHA-256:
`5b111d503fba435daa0b0f4507c13e048ef1d2ba7fd2939058c97837461f5e9e`.
