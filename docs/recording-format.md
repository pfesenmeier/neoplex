# Recording and snapshot formats

Both apps read and write these files: the Mac app in `NeoplexCore/Replay`
and `NeoplexCore/Model/TextSnapshot.swift`, the Windows app in
`Neoplex.Core/Replay`. The shared fixtures in `fixtures/replay/` are the
test that the two agree, byte for byte. Change a format here first, then in
both apps in the same commit.

## Recording (`.nvrec`), version 2

The raw msgpack-rpc bytes of one session, both ways, so a bug can be
replayed without nvim. All integers are big-endian.

```
magic     8 bytes   "NPLXREC" (ASCII) followed by the version byte, 2
entry*    1 byte    direction
                      0  from nvim: bytes exactly as read
                      1  to nvim:   bytes exactly as written
                      2  a new connection starts here (:restart, :connect);
                         bytes are the server address in UTF-8, possibly empty
          8 bytes   timestamp: nanoseconds since the recording started (UInt64)
          4 bytes   length of bytes (UInt32)
          length    bytes
```

- Entries are written as they happen, so they are in time order. Bytes
  from nvim are cut wherever the read returned: one entry can hold part of
  a message or several messages. A reader joins the `0` entries of one
  connection into one stream before decoding.
- After a `2` entry, later bytes belong to a new rpc stream. Replay starts
  a new decoder and an empty model there, as the app does on reattach.
- **Version 1** is the same without `2` entries. Readers accept 1 and 2;
  writers write 2.
- A **cut-off last entry** (the app was killed mid-write) is dropped, and
  the rest of the file still reads. A direction byte other than 0, 1 or 2
  is corruption and fails the whole file.
- Recordings can hold file contents and paths. `.gitignore` ignores
  `*.nvrec` everywhere except `fixtures/`.

## Screen (`.screen`)

What nvim itself said was on screen when the recording ended, from
`screenstring()` for every cell of grid 1: one line per row, each line
ending in `\n` (LF, never CRLF), UTF-8. The right half of a wide
character is empty, as in `grid_line`, so such a row is one character
shorter. The replayed model's grid 1 must give the same text.

## Snapshot (`.snapshot`)

A plain-text picture of the replayed model at the last flush. UTF-8, LF
line endings, a final `\n`. Lines, in order:

```
cursor grid=<id> row=<r> col=<c> mode=<mode name>
colors fg=#<rrggbb> bg=#<rrggbb> sp=#<rrggbb>
```

Then for each grid, by id ascending:

```
grid <id> <width>x<height>
|<row text>|            one per row; " <" after the bar on the cursor's row
hl <row>: <id>×<count> <id>×<count> ...
```

- Row text is each cell's text joined; the empty right half of a wide
  character adds nothing.
- An `hl` line is written for each row, by row number, whose cells are
  not all highlight 0. It lists runs of equal highlight ids left to right.
  The separator is `×` (U+00D7), not the letter x.

Then the highlight table, by id ascending, only for ids some grid uses:

```
attr <id>: <parts>
```

`<parts>` is, in this order and separated by single spaces, each that
applies: `fg=#rrggbb`, `bg=#rrggbb`, `sp=#rrggbb`, `bold`, `italic`,
`reverse`, `strikethrough`, then one of `underline`, `undercurl`,
`underdouble`, `underdotted`, `underdashed`. An attribute with none of
these is `(default)`.

Colors are six lowercase hex digits. Numbers are decimal with no padding.

## Key table (`fixtures/keys.json`)

Key presses and what nvim should get, read by both `KeyTranslatorTests`.
`escape` cases apply to both apps' text escaping; `mac` and `windows`
cases describe a press in each platform's terms (`code` is a `kVK_*`
code, `vk` a `VK_*` code) with `expect` set to the `nvim_input` keys,
`text` (left to the text input system) or `app` (an app shortcut nvim
never sees). `name` and `note` are only for reading.
