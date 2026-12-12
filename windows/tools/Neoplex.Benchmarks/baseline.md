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
