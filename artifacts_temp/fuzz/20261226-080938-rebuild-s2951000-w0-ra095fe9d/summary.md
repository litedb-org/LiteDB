# LiteDB fuzz result: rebuild

- Status: **PASS**
- Seed: `2951000`
- Steps: `63` / requested `63`
- Duration: `4.096s`
- Git SHA: `7b114afdd9a4cfabdc08b221202bf3582c9e7d3b`
- Working tree dirty: `True`
- Environment: `Ubuntu 24.04.5 LTS`, `.NET 10.0.16`, `X64`
- Culture/timezone: `` / `Etc/UTC`
- Failure ID: `n/a`
- Input SHA-256: `84AB1F5AD02632217D55EEA8AEDD6BC60887C87562B23045A233DCE49D02A392`
- Trace SHA-256: `DD77E3FAED5BC326EBDF5FB50A76F3E0A7D6E4DE73A663E29C4214856167ECA6`
- Replay: `dotnet run --project LiteDB.Fuzz -c Release -f net10.0 -- --replay /home/user/LiteDB/artifacts_temp/fuzz/20261226-080938-rebuild-s2951000-w0-ra095fe9d/replay.json`

## Metrics

- semanticIndexKeys: `6244`
- semanticDocuments: `3122`
- semanticIndexes: `126`
- integrityPages: `10`
- integrityPhysicalPages: `10`
- documents: `73`
- encrypted: `True`
- corruptionProbes: `9`
- corruptionRejections: `9`
- integrityChecks: `63`
