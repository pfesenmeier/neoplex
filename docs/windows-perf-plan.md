# Plan: performance pass on the Windows C# code

Status (2026-12-12): **done.** Steps 0 to 6 and the small cleanups are in, one commit
each, and step 5 and the `Win32` cleanup were checked by hand on Windows. Before and
after numbers are in [baseline.md](../windows/tools/Neoplex.Benchmarks/baseline.md).
`Replay` went from 228 ms and 114 MB to 161 ms and 81 MB.

It came from a read-through of `windows/src`, not from profiling.
Step 0 adds the measurements; every later step has to show up in them or be dropped.

## Goal

Cut allocations and wasted work on the redraw path, from nvim's stdout to the
screen, without changing what the model ends up holding. The replay fixtures
must keep passing byte for byte: the text snapshot is shared with the Mac app
([windows.md, Conformance](windows.md#conformance-one-spec-two-implementations)).

The redraw path, in order:

1. `RpcConnection.ReadLoop` reads up to 64 KB from the pipe
2. `MsgPackStreamDecoder` turns bytes into a `MsgPackValue` tree
3. `RpcMessage.Parse`, then `RedrawEvent.Decode`
4. `UiModel.Apply`, then `UiModel.Snapshot` at each flush (model thread)
5. `GridRenderer.Draw` on the UI thread

## Rules for every step

- Make no behavior changes. `ReplayFixtureTests` and `MsgPackTests` must pass
  unchanged. Run them with `dotnet test windows/tests/Neoplex.Core.Tests` (no `--nologo`).
- Commit each step on its own (`jj commit`) with its benchmark numbers in the
  message, so any step can be reverted alone.
- Keep public signatures where tests use them. Where a signature has to change,
  update the tests in the same commit.

---

## Step 0: Benchmarks first

**Add** `windows/tools/Neoplex.Benchmarks` (BenchmarkDotNet, `net11.0`,
references `Neoplex.Core`) and add it to `windows/Neoplex.sln`.

**Benchmarks:**

| Name | What it runs | Why |
| --- | --- | --- |
| `Decode` | `MsgPackStreamDecoder` fed a recording's from-nvim bytes in 64 KB chunks | Steps 1 to 2 |
| `DecodeSmallChunks` | The same, in 4 KB chunks | Shows the cost of a truncated message being re-decoded (step 1) |
| `RedrawDecode` | `RedrawEvent.Decode` over every redraw notification | Step 3 |
| `Replay` | `Replayer.ReplayModel`, end to end | Overall number |
| `ReplayWithSnapshots` | Replay, plus `UiModel.Snapshot()` at every flush, as the app does | Step 4 |
| `Encode` | `RpcMessage.Encode` for a typical `nvim_input` | Step 6 |

Use `[MemoryDiagnoser]` on all of them.

**Input:** the two fixtures in `fixtures/replay` are about 60 KB each, too small to
show anything. Record a heavier session with `--record` (Neoplex.App): open a large
file with treesitter highlighting, scroll it with `<C-d>` / `<C-u>` for a while, and
resize the window a few times. Store it as `fixtures/bench/scroll-large.nvrec`, which
is not a conformance fixture, so `ReplayFixtureTests` won't pick it up.

**Done when:** `dotnet run -c Release --project windows/tools/Neoplex.Benchmarks`
prints a baseline, and that baseline is saved to `windows/tools/Neoplex.Benchmarks/baseline.md`.

---

## Step 1: Decode a message only once it is complete

**Problem:** when a message is only partly received, `MsgPackStreamDecoder.Next`
([MsgPackReader.cs:238](../windows/src/Neoplex.Core/MsgPack/MsgPackReader.cs))
decodes the whole partial tree, throws `Truncated`, catches it, and throws the tree
away. That happens once for every pipe read until the message is complete.

**Change:**

- Add `MsgPackReader.TrySkip(ReadOnlySpan<byte> bytes, out int length)`. It walks
  headers only and allocates nothing.
  - It keeps the same depth limit and the same rule against untrusted lengths as
    `ReadValue`.
  - Return `false` for truncated input and throw for `InvalidMarker` / `TooDeep`,
    as now.
- Have `MsgPackStreamDecoder.Next` call `TrySkip` on `_buffer[_start.._end]`
  first, and return `null` when it says incomplete. Only then decode.
  - The decode can no longer hit `Truncated`, so the catch goes.

**Tests (MsgPackTests):**

- `TrySkip` agrees with `Next` on the length of every value in the existing
  round-trip cases.
- Feeding a message one byte at a time gives the same values as feeding it at once.
- A truncated header with a huge length still allocates nothing.

**Done when:** `DecodeSmallChunks` is close to `Decode`, and first-chance
exceptions are gone from a replay. Check the latter with a counter in a debug
build, or with `dotnet-counters`.

**Later, not in this pass:** `System.IO.Pipelines` would replace the hand-rolled
buffer. Make that change if W4b (named pipes and sockets) needs a stream
abstraction anyway.

---

## Step 2: Stop allocating for small ints and one-character strings

**Problem:** every scalar is a new `MsgPackValue`. A `grid_line` cell `["a", 12]`
costs an array, a string, and two value objects. Most cells are one ASCII
character with a small highlight id.

**Change ([MsgPackValue.cs](../windows/src/Neoplex.Core/MsgPack/MsgPackValue.cs), MsgPackReader.cs):**

- Add a static table of `MsgPackValue` for ints −32..255. `Int()` and `UInt()`
  return from it when in range. `Int(5)` and `UInt(5)` stay separate instances
  with different `Kind`, because equality already treats them as equal.
- Add a static table of 95 strings and 95 `MsgPackValue`s for printable ASCII
  (0x20–0x7E). In `ReadValue`, when the marker is `0xA1` and the byte is printable,
  return the cached value without calling `Encoding.UTF8.GetString`.
- Leave `MsgPackValue.String(string)` alone: callers that build values don't need
  the cache.

**Check:** `MsgPackValue` is immutable and nothing compares by reference except
the `ReferenceEquals` shortcut in `Equals`, so shared instances are safe. Grep
for `ReferenceEquals` and `==` on `MsgPackValue` before starting.

**Tests:** existing round-trip tests, and one more that decodes the same cell
twice and checks that both results are equal (not that they are the same object).

**Done when:** allocations in `Decode` and `Replay` drop noticeably. Most of the
grid_line bytes should now allocate only arrays.

---

## Step 3: Allocate `Malformed` only on failure

**Problem:** `RedrawEvent.Decode`
([RedrawEvent.cs:159](../windows/src/Neoplex.Core/Redraw/RedrawEvent.cs)) creates
`var bad = new Malformed(name, a);` for every event, before the switch.

**Change:** replace it with a local function `Malformed Bad() => new(name, a);`
and `return Bad()` at each failure site. While in the file:

- Turn `SimpleNames` into a `FrozenSet<string>`.

**Done when:** `RedrawDecode` allocations drop by one object per event, and the
fixtures pass.

---

## Step 4: Cheaper snapshots

**Problem:** `UiModel.Snapshot()`
([UiModel.cs:62](../windows/src/Neoplex.Core/Model/UiModel.cs)) copies
`_highlights`, `_highlightGroups` and `_options` at every flush, even though
they rarely change after startup. With treesitter, `_highlights` holds thousands
of entries. Also, `UiModel.GuiFont` re-parses the option on every access, and
`MainWindow.Show` reads it every frame.

**Change:**

- Give each of the three dictionaries a "shared" flag, as `Grid` does for rows.
  - `Snapshot()` hands the same dictionary instance to the copy and marks it shared.
  - The first write after that (`hl_attr_define`, `hl_group_set`, `option_set`)
    copies the dictionary first.
  - The snapshot exposes them only as `IReadOnlyDictionary`, so it can't write
    through.
- Cache the parsed `GuiFont`. Clear the cache in `Apply(OptionSet)` when the name is
  `guifont`, and copy it into the snapshot.

**Tests (ModelTests):**

- A snapshot taken before an `hl_attr_define` doesn't see it.
- A snapshot taken after does.
- Two snapshots in a row with no highlight change share the dictionary. This one is
  internal, so test it through `InternalsVisibleTo` or skip it.

**Done when:** `ReplayWithSnapshots` is close to `Replay`.

---

## Step 5: Renderer allocations

**Problem ([GridRenderer.cs](../windows/src/Neoplex.App/GridRenderer.cs)):**

- Line 180 builds each ASCII run with
  `string.Concat(row.AsSpan(...).ToArray().Select(x => x.Text))`. That's a `Cell[]`
  copy, a LINQ iterator and the string, for every run of every row on every frame.
- Line 219 creates a new `CanvasStrokeStyle` for every dotted or dashed underline run.

**Change:**

- Replace the run building with
  `string.Create(n, (row, start), static (dst, s) => { for (int i = 0; i < dst.Length; i++) dst[i] = s.row[s.start + i].Text[0]; })`.
  The run is known to be single ASCII characters, so `Text[0]` is the whole cell.
- Keep two `CanvasStrokeStyle` fields, dot and dash, created in the constructor and
  disposed with the renderer.
- Call `Resolve` once per run, not twice. The background pass and the text pass
  currently each call it.

**Check:** there's no benchmark for this, because it needs a Win2D device. Compare
the managed allocation rate with `dotnet-counters monitor -n Neoplex.App
System.Runtime` while scrolling a big file, before and after.

**Done when:** allocations per frame while scrolling drop, and the app looks the same.

---

## Step 6: Send and record without extra copies

**Problem:**

- Every outgoing message builds a `MsgPackValue` tree, then a new
  `ArrayBufferWriter`, then a `byte[]`.
- `MsgPackWriter` calls `Encoding.UTF8.GetBytes(string)`, which allocates.
- `RecordingWriter.Record` copies the payload into a second array, and
  `ReadLoop` calls `chunk.ToArray()` for it.

**Change:**

- In `MsgPackWriter`, write strings with `Encoding.UTF8.GetByteCount` and then
  `GetBytes(s, _out.GetSpan(n))`. Add `Reset()`, which calls `ResetWrittenCount()`.
- Give `RpcConnection` one `MsgPackWriter`. Under the write lock, reset it, encode,
  and then `_output.Write(writer.WrittenSpan)`.
- Change `RecordingWriter.Record(Direction, ReadOnlySpan<byte>)` to write a 13-byte
  header from `stackalloc` and then the payload.
  - Drop `Recording.Encode`'s use there and keep `Encode` for tests.
  - Remove `chunk.ToArray()` in `ReadLoop`.
- Replace `object` locks with `System.Threading.Lock` in `RpcConnection` and
  `RecordingWriter`.

**Tests:** recordings written after the change still read back the same.
`RecordingTests`, or a round trip in `ReplayFixtureTests` style.

**Done when:** `Encode` allocations drop to the `MsgPackValue` arguments only.

---

## Small cleanups (one commit, any time)

- `KeyTranslator.SpecialKeys`: use `FrozenDictionary<int, string>`.
- `MsgPackValue.Map(params (string, MsgPackValue)[])`: switch to C# 13
  `params ReadOnlySpan<(string, MsgPackValue)>` with a plain loop, no LINQ.
- [Win32.cs:63](../windows/src/Neoplex.App/Win32.cs): use
  `Span<byte> state = stackalloc byte[256];` and pin it with `fixed` for the call.
  The `Clear()` goes, because `stackalloc` already zero-fills.
- `Recording.Read`: read into an array sized from `FileStream.Length`, not through
  `MemoryStream` and `ToArray()`.

## Not in this pass

- Making `MsgPackReader` a `ref struct` over `ReadOnlySpan<byte>`. It's worth doing
  with Pipelines (step 1, later), not alone.
- Glyph caching, the box-drawing renderer and undercurl geometry reuse. Those
  belong to W6 and W7 in [windows.md](windows.md).
- ReadyToRun and Native AOT for startup time. Measure startup separately first.

## Order and size

| Step | Files | Size | Depends on |
| --- | --- | --- | --- |
| 0 Benchmarks | new project, a recording | M | — |
| 1 TrySkip | MsgPackReader.cs, MsgPackTests | M | 0 |
| 2 Value caches | MsgPackValue.cs, MsgPackReader.cs | S | 0 |
| 3 Malformed | RedrawEvent.cs | XS | 0 |
| 4 Snapshots | UiModel.cs, ModelTests | M | 0 |
| 5 Renderer | GridRenderer.cs | S | — |
| 6 Send path | MsgPackWriter.cs, RpcConnection.cs, Recording.cs | M | 0 |

Steps 1 to 4 touch separate files and can go in any order once step 0 is in.
Step 5 is in the app and needs a manual check on Windows.
