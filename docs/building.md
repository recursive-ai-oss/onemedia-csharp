# Building and contributing

```
dotnet build -c Release
dotnet test -c Release
dotnet pack -c Release
```

To run part of the suite, use the runner's own filters, for example `dotnet test --project tests/OneMedia.Tests -c Release --filter-class '*XiphFlvTests'` (also `--filter-method`, `--filter-namespace` with a full name, `--filter-query`). The VSTest-style `--filter` is not understood by this runner: `dotnet test` then reports "Handshake failures" and exit code 5 with zero tests.

Build output goes to `artifacts/` in the repository root (ignored by git). To build somewhere else, set `ONEMEDIA_SCRATCH` to a directory; output then goes to `$ONEMEDIA_SCRATCH/artifacts`. Test files are written under the system temporary directory (`TMPDIR`).

`smoke/OneMedia.AotSmoke` is published with NativeAOT and fails on any trim or AOT warning; `smoke/OneMedia.WasmSmoke` runs the same checks under the browser-wasm runtime (`wasm-tools` workload; run the built `AppBundle/main.mjs` with node), and `tests/OneMedia.Tests.Browser` runs the unit-test suite in headless Chromium (`tools/wasm-suite/run.sh`, [platforms.md](platforms.md)). `tools/` holds the differential and I/O harness and the corpus scripts, `fuzz/` the fuzz targets and `bench/` the benchmarks; none of them ship.

## Contributing notes

- Clean room: the code is written from published specifications and from observing the behaviour of other tools as black boxes. The source of other media libraries and tools is not consulted.
- Every public type and member has an XML doc comment; warnings are errors.
- `unsafe` code, `Unsafe.*`, `MemoryMarshal` and intrinsics are not used.
