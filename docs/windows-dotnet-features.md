# .NET 10 and 11 features for the Windows C# code

Status (2026-12-12): **items 1 and 5 to 9 done, item 2 dropped, 3 and 4 not started.** One commit
each. Item 2 cost more time than it saved in allocations; the numbers are in
[baseline.md](../windows/tools/Neoplex.Benchmarks/baseline.md#net-10-and-11-features).

The Windows code already targets `net11.0` (C# 15), and the
[performance pass](windows-perf-plan.md) used the .NET 8 and 9 features that fit:
`Lock`, `FrozenSet`, `params ReadOnlySpan`, `string.Create` and `stackalloc`. This
note lists what .NET 10 and 11 add that this code doesn't use yet, and where each
item would help.

The rules from the performance pass still apply. Each perf step has to show up in
[the benchmarks](../windows/tools/Neoplex.Benchmarks/baseline.md) or be dropped,
`ReplayFixtureTests` must pass unchanged, and each step gets its own commit.

---

## Performance

### 1. Concrete array types on the redraw path

**Feature (.NET 10 JIT):** the JIT can now devirtualize array interface methods, and
in some cases it puts a `foreach` enumerator on the stack instead of the heap.

**Where:** arrays are passed around as `IReadOnlyList<T>` almost everywhere:

- `MsgPackValue.ArrayValue` ([MsgPackValue.cs](../windows/src/Neoplex.Core/MsgPack/MsgPackValue.cs))
- `RedrawEvent.GridLine.Cells` ([RedrawEvent.cs](../windows/src/Neoplex.Core/Redraw/RedrawEvent.cs))
- the `foreach` in `Grid.SetLine` ([Grid.cs](../windows/src/Neoplex.Core/Model/Grid.cs)), which runs on every `grid_line`

The JIT can't see that an interface-typed field holds an array, so the new
optimization is not guaranteed to apply here.

**Change:** make the hot types concrete. Use `GridLineCell[]` for `GridLine.Cells`,
and add a `ReadOnlySpan<MsgPackValue>` accessor next to `ArrayValue` for the decoders.

**Why first:** `baseline.md` says most of `Replay`'s 161 ms is in `UiModel.Apply`,
which the perf pass didn't touch.

**Done when:** `Replay` and `RedrawDecode` improve.

### 2. Reuse short strings, looked up by their UTF-8 bytes

**Feature (.NET 9, not yet used here):** `Dictionary.GetAlternateLookup`, with a
custom `IAlternateEqualityComparer<ReadOnlySpan<byte>, string>`.

**Where:** `Decode` allocates 38 MB and `RedrawDecode` allocates 11 MB. Many of
those strings repeat on every message:

- event names (`grid_line`, `hl_attr_define`)
- map keys (`foreground`, `bold`, `undercurl`)
- the `redraw` method name
- multi-byte cells such as box drawing and icons, which the one-character ASCII cache doesn't cover

**Change:** in `MsgPackReader.ReadString`, look up strings below a small length in a
table by their bytes, and return the shared string or value. This could also replace
the special case for one-character strings in `ReadFixString`.

**Check:** the table needs a size limit, so a session with many distinct strings
can't make it grow forever.

**Done when:** allocations drop in `Decode` and `RedrawDecode`.

### 3. Runtime async (.NET 11)

The runtime now runs async methods without compiler-generated state machines. Only
`StartAsync`, `RequestAsync` and `Fire` are async, and none of them is on the redraw
path, so expect little.

While there: `RpcConnection.Fire` allocates a closure on every key press. Use the
`ContinueWith(static (t, s) => …, method, …)` overload.

### 4. Native AOT or ReadyToRun

Still deferred, as in the perf plan. Measure startup first.

---

## Organization

### 5. Closed hierarchies and union types (C# 15)

`RedrawEvent` and `RpcMessage` are already closed sets of sealed records. If the
compiler knows that, it can check that every switch handles every case.
`UiModel.Apply` currently drops `Chdir`, `SetIcon`, `Restart` and `Connect` without
saying so. A check makes that a choice someone made on purpose, which matters
because the text snapshot has to match the Mac app's.

C# 15 shipped it as the `closed` modifier: `public closed record RedrawEvent`. A switch
expression that misses a case warns with CS8509.

### 6. A single-file app for neoplex-replay (.NET 10 SDK)

`tools/neoplex-replay` is a 39-line `Program.cs` with its own project file. Make it a
single `replay.cs` with `#:project ../src/Neoplex.Core/Neoplex.Core.csproj` at the
top, and run it with `dotnet run replay.cs`.

### 7. `.slnx` solution file (the .NET 10 default)

`dotnet sln migrate` turns `Neoplex.sln` into the XML format. It is shorter and its
diffs are easier to read.

### 8. Tests on Microsoft.Testing.Platform with xunit v3 (.NET 10 SDK)

The tests are still on xunit 2.9 with VSTest. Moving them puts the repo on one test runner.

### 9. Smaller items

- C# 14 implicit span conversions let `MsgPackReader` become a `ref struct` over
  `ReadOnlySpan<byte>` without changing its callers. The perf plan deferred this
  until the move to `System.IO.Pipelines`.
- C# 15 collection expression arguments: `[with(capacity: n)]` can replace
  `new List<RedrawEvent>(n)`. This only changes how the code reads.

---

## Order

| Item | Files | Size | Kind |
| --- | --- | --- | --- |
| 1 Concrete arrays | MsgPackValue.cs, RedrawEvent.cs, Grid.cs | S | perf |
| 2 Shared short strings | MsgPackReader.cs, MsgPackValue.cs | M | perf |
| 5 Closed hierarchies | RedrawEvent.cs, RpcMessage.cs, UiModel.cs | S | organization |
| 6 to 8 Tooling | project files | XS each | organization |
| 3, 4, 9 | — | — | later |

## Sources

- [What's new in .NET 11](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/overview)
- [What's new in C# 15](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15)
- [What's new in the .NET 10 runtime](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-10/runtime)
- [Performance improvements in .NET 10](https://devblogs.microsoft.com/dotnet/performance-improvements-in-net-10)
