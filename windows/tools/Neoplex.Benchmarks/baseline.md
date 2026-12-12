# Benchmark baseline

Before any step of [windows-perf-plan.md](../../../docs/windows-perf-plan.md).
Each row is one pass over `fixtures/bench/scroll-large.nvrec` (1.6 MB from nvim),
except `Encode`, which is one `nvim_input` request.

Run with `dotnet run -c Release --project windows/tools/Neoplex.Benchmarks`.
Re-record the input with `... -- record` (it drives nvim headlessly: `options.gen.lua`
from nvim's runtime with treesitter, `<C-d>` / `<C-u>` / `<C-e>` at four window sizes).
A new recording changes every number, so compare only runs over the same file.

```
BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.10251)
Intel Core i7-8550U CPU 1.80GHz (Max: 1.99GHz) (Kaby Lake R), 1 CPU, 8 logical and 4 physical cores
.NET SDK 11.0.101, .NET 11.0.1, X64 RyuJIT x86-64-v3
nvim 0.13.0, Toolchain=InProcessEmitToolchain
```

| Method              | Mean      | StdDev   | Gen0    | Gen1   | Gen2  | Allocated    |
|-------------------- |----------:|---------:|--------:|-------:|------:|-------------:|
| Decode              |  26.84 ms | 0.13 ms  | 17687.5 |  656.3 |     - |  70.80 MB    |
| DecodeSmallChunks   |  37.35 ms | 0.57 ms  | 21153.8 |  461.5 |     - |  84.91 MB    |
| RedrawDecode        |   9.52 ms | 0.12 ms  |  2937.5 |      - |     - |  11.73 MB    |
| Replay              | 227.86 ms | 3.42 ms  | 20500.0 | 8000.0 | 500.0 | 113.65 MB    |
| ReplayWithSnapshots | 241.83 ms | 5.41 ms  | 24333.3 | 8000.0 | 666.7 | 130.62 MB    |
| Encode              | 202.7 ns  | 2.26 ns  |  0.1779 |      - |     - |     744 B    |

## Notes

- `Replay` is about 190 ms more than `Decode` + `RedrawDecode`, so most of the
  time is in `UiModel.Apply`, which no step of the plan targets yet.
- `DecodeSmallChunks` costs 39% more time and 14 MB more than `Decode`: the
  re-decoding of partial messages that step 1 removes.
- Snapshots add about 6% time and 17 MB: what step 4 goes after.

## After the pass (steps 1 to 6 and the cleanups)

Same machine, same recording.

| Method              | Mean      | StdDev  | Gen0    | Gen1   | Gen2   | Allocated |
|-------------------- |----------:|--------:|--------:|-------:|-------:|----------:|
| Decode              |  16.44 ms | 0.16 ms |  9515.6 |  140.6 |      - |  38.23 MB |
| DecodeSmallChunks   |  17.12 ms | 0.14 ms |  9531.3 |   62.5 |      - |  38.10 MB |
| RedrawDecode        |   7.91 ms | 0.07 ms |  2820.3 |      - |      - |  11.27 MB |
| Replay              | 160.92 ms | 3.01 ms | 15750.0 | 5750.0 | 1000.0 |  81.02 MB |
| ReplayWithSnapshots | 148.00 ms | 7.66 ms | 16666.7 | 5666.7 |  666.7 |  86.86 MB |
| Encode              |  197.1 ns | 2.31 ns |  0.1414 |      - |      - |     592 B |
| EncodeReused        |  149.0 ns | 2.05 ns |  0.0496 |      - |      - |     208 B |

- `Decode`: 39% less time, 46% less allocated. `DecodeSmallChunks` now costs
  about the same as `Decode`, since a partial message is no longer re-decoded.
- `Replay`: 29% less time, 29% less allocated. Most of the time is still in
  `UiModel.Apply`, which no step targeted.
- Snapshots now add about 6 MB over `Replay` instead of 17 MB. Their time is
  within noise: `ReplayWithSnapshots` came out faster than `Replay` in this
  run, with a StdDev of 7.7 ms.
- `EncodeReused` (added in step 6) is how `RpcConnection` sends now. Its
  208 B is the `MsgPackValue` tree of the message. `Encode` still returns a
  new array and is kept for comparison with the baseline.
- `RedrawDecode`: 17% less time, but its allocations barely moved (11.73 to
  11.27 MB). Step 3 only removed allocations on failure, which this
  recording doesn't have. The time gain is likely the shared small values
  from step 2.
- The renderer (step 5) has no benchmark. Its numbers are in that commit's
  message.

## .NET 10 and 11 features

Steps from [windows-dotnet-features.md](../../../docs/windows-dotnet-features.md).
Same machine, same recording. `Decode`, `DecodeSmallChunks`, `RedrawDecode` and
`Replay` only; `ReplayWithSnapshots` and `Encode` were not rerun.

| Method            | After the perf pass | Step 1   | Step 2 (dropped) | Step 9    | Allocated (step 9) |
|------------------ |--------------------:|---------:|-----------------:|----------:|-------------------:|
| Decode            |            16.44 ms | 18.38 ms |         21.31 ms |  20.26 ms |           38.23 MB |
| DecodeSmallChunks |            17.12 ms | 18.66 ms |         21.46 ms |  19.45 ms |           38.10 MB |
| RedrawDecode      |             7.91 ms |  7.47 ms |          7.40 ms |   7.21 ms |           11.27 MB |
| Replay            |           160.92 ms | 167.27 ms |        165.09 ms | 156.69 ms |           81.02 MB |

- Step 1 (concrete arrays on the redraw path): `RedrawDecode` 7.91 to 7.47 ms,
  and it stays near there. `Replay` moved within its StdDev (9 to 10 ms).
  No change in allocations.
- Step 2 (short strings shared through a byte-keyed cache) was dropped. It
  saved only 0.7 MB in `Decode` (38.23 to 37.51 MB) and cost about 3 ms: most
  repeated strings are one ASCII character, which the existing table already
  shares, so the dictionary lookups cost more than they save.
- Step 9 (`MsgPackReader` as a `ref struct` over a span) is a code change, not
  a perf step. Its numbers are within noise of step 1.
- `Decode` reads 2 to 4 ms slower than in the perf-pass run, in every run of
  this pass, including step 1, which doesn't touch the msgpack decoder. The
  machine was busier or warmer than in that run, so compare these columns
  with each other rather than with the earlier tables.
