The **Vector mutation performance (report only)** workflow builds isolated Release
assemblies with `TestingEnabled=false` on Linux/Windows and net8/net10. PR runs use
one cell of 10,000 64-dimension vectors. A dispatch measures every cell in `cells`
(default `1000x64 10000x64 100000x64 2000x2048`, vectors x dimensions) and, with
`baseline_ref`, the same workload on that commit, for example
`baseline_ref=9bff49b04fb74743ac38a49e35cc4cd22921fdc2` to compare the delete repair.
Both variants use identical candidate harness sources. This is a v6 comparison;
5.0.21 has no native vector index API.

Each run builds the index once and then repeats the insert, update and delete
phases `rounds` times over disjoint ids. `summarize.py` prints the median
milliseconds per operation of each scenario and the candidate/baseline ratio to the
job summary. JSON artifacts identify commits, assembly hashes, runtime, dimensions
and seed, and report time, allocated bytes, file sizes, exact survivor
identity/count checks, whether the deferred-repair signal was set after each
phase, and how many deletes reported a neighbour they could not re-link. Once
deferred, later operations maintain documents only; those samples do not measure
active graph maintenance. Setup/build and mutation phases are separate; the
existing graph lookup can still dominate large-N setup. No performance threshold
gates the results. A harness/oracle error fails the measurement instead of
fabricating a sample. The runner refuses execution outside GitHub Actions. Do not
run it locally.
