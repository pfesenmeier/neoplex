import CoreGraphics
import Foundation
import NeoplexCore
import NeoplexRender
import QuartzCore

// Times full-frame draws with both backends, for the numbers in
// docs/roadmap.md (M2's baseline, M7's target). Build it in release:
//
//     swift run -c release neoplex-bench [--frames N]
//
// Each scene scrolls by one row per frame, the way nvim does it while `j`
// is held at the bottom of a window: `grid_scroll` and one new line. With
// splits, only the first window scrolls, so every row changes in part.
// Every frame is drawn in full; nothing is clipped to what changed. CoreText draws into a 2x
// bitmap, as a Retina window would. Metal draws into a CAMetalLayer that
// isn't on screen. Its "CPU" is building and encoding the frame, without
// the wait for a drawable (paced by the display), and "GPU" is Metal's own
// timing of the work.

var frames = 300
var only: Int?
var skipCoreText = false
var args = CommandLine.arguments.dropFirst()[...]
while let arg = args.popFirst() {
    if arg == "--frames", let n = args.popFirst().flatMap(Int.init) { frames = n }
    if arg == "--scene", let n = args.popFirst().flatMap(Int.init) { only = n }
    if arg == "--metal-only" { skipCoreText = true }
}

struct Scene {
    var name: String
    var font: String
    var size: CGFloat
    /// The area in points.
    var points: CGSize
    /// Vertical splits: a separator column every `width / splits` cells.
    var splits: Int
}

let scenes = [
    Scene(name: "80x24 Menlo 15 (M2 baseline size)", font: "Menlo", size: 15, points: CGSize(width: 720, height: 432), splits: 1),
    Scene(name: "MacBook 14\" full screen, Menlo 13", font: "Menlo", size: 13, points: CGSize(width: 1512, height: 944), splits: 2),
    Scene(name: "5K full screen, Menlo 11, 4 splits", font: "Menlo", size: 11, points: CGSize(width: 2560, height: 1410), splits: 4),
]

let words = ["func", "let", "var", "return", "if", "else", "for", "in", "guard", "self", "snapshot", "renderer", "draw",
             "frame", "cell", "glyph", "atlas", "(", ")", "{", "}", "->", "==", "0x1F", "\"text\"", "// comment"]

/// The text of line `n`, `width` cells wide.
func lineCells(_ n: Int, width: Int) -> [GridLineCell] {
    var cells: [GridLineCell] = []
    var line = UInt(n)
    while cells.count < width {
        let word = words[Int(line % UInt(words.count))]
        line = line &* 31 &+ 7
        let id = Int((line >> 3) % 6)
        for ch in word where cells.count < width { cells.append(GridLineCell(text: String(ch), hlID: id)) }
        if cells.count < width { cells.append(GridLineCell(text: " ", hlID: 0)) }
    }
    return cells
}

/// Snapshots of a grid scrolling one line per frame, in `splits` side by side windows.
func snapshots(columns: Int, rows: Int, splits: Int, count: Int) -> [Model] {
    var m = Model()
    var events: [RedrawEvent] = [
        .defaultColorsSet(foreground: 0xCDD6F4, background: 0x1E1E2E, special: 0xF38BA8),
        .gridResize(grid: 1, width: columns, height: rows),
    ]
    var hl = HighlightAttributes()
    for (id, color) in [0xF38BA8, 0xA6E3A1, 0x89B4FA, 0xF9E2AF, 0x6C7086].enumerated() {
        hl.foreground = RGBColor(color)
        hl.italic = id == 4
        hl.bold = id == 0
        events.append(.hlAttrDefine(id: id + 1, attributes: hl))
    }
    var sep = HighlightAttributes()
    sep.foreground = 0x45475A
    events.append(.hlAttrDefine(id: 9, attributes: sep))
    let paneWidth = columns / splits
    for row in 0 ..< rows {
        for pane in 0 ..< splits {
            let left = pane * paneWidth
            let width = pane == splits - 1 ? columns - left : paneWidth - 1
            events.append(.gridLine(grid: 1, row: row, colStart: left, cells: lineCells(row + pane * 1000, width: width), wrap: false))
            if pane < splits - 1 {
                events.append(.gridLine(grid: 1, row: row, colStart: left + width, cells: [GridLineCell(text: "│", hlID: 9)], wrap: false))
            }
        }
    }
    events.append(.flush)
    m.apply(events)

    let width = splits == 1 ? columns : paneWidth - 1
    var out: [Model] = []
    for frame in 0 ..< count {
        m.apply([
            .gridScroll(grid: 1, top: 0, bottom: rows, left: 0, right: width, rows: 1),
            .gridLine(grid: 1, row: rows - 1, colStart: 0, cells: lineCells(rows + frame, width: width), wrap: false),
            .gridCursorGoto(grid: 1, row: rows - 1, col: 4),
            .flush,
        ])
        out.append(m)
    }
    return out
}

func time(_ body: () -> Void) -> Double {
    let start = DispatchTime.now().uptimeNanoseconds
    body()
    return Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000
}

for (n, scene) in scenes.enumerated() where only == nil || only == n {
    let fonts = FontSet(name: scene.font, size: scene.size)
    let (columns, rows) = (Int(scene.points.width / fonts.cellSize.width), Int(scene.points.height / fonts.cellSize.height))
    // Prepared up front, so only drawing is timed.
    let models = snapshots(columns: columns, rows: rows, splits: scene.splits, count: frames + 20)
    print("\(scene.name): \(columns)x\(rows) cells, \(Int(scene.points.width * 2))x\(Int(scene.points.height * 2)) pixels")

    let coreText = CoreTextRenderer(fonts: fonts)
    let context = CGContext(data: nil, width: Int(scene.points.width * 2), height: Int(scene.points.height * 2),
                            bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpace(name: CGColorSpace.sRGB)!,
                            bitmapInfo: CGImageAlphaInfo.noneSkipFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)!
    context.scaleBy(x: 2, y: 2)
    var ct = FrameStats()
    for i in 0 ..< (skipCoreText ? 0 : frames + 20) {
        let ms = time { coreText.draw(models[i], in: context, size: scene.points) }
        if i >= 20 { ct.add(milliseconds: ms) }
    }
    print("  CoreText CPU \(ct.summary)")

    guard let metal = MetalRenderer(fonts: fonts) else {
        print("  Metal unavailable")
        continue
    }
    final class GPUTimes: @unchecked Sendable {
        let lock = NSLock()
        var stats = FrameStats()
    }
    let gpu = GPUTimes()
    metal.onGPUTime = { ms in gpu.lock.withLock { gpu.stats.add(milliseconds: ms) } }
    let layer = CAMetalLayer()
    layer.device = metal.device
    layer.pixelFormat = .bgra8Unorm
    layer.drawableSize = CGSize(width: scene.points.width * 2, height: scene.points.height * 2)
    var cpu = FrameStats()
    for i in 0 ..< frames + 20 {
        metal.render(models[i], size: scene.points, scale: 2, cursorVisible: true, to: layer)
        if i >= 20 { cpu.add(milliseconds: metal.lastCPUTime) }
        if i == 19 { gpu.lock.withLock { gpu.stats.reset() } }
    }
    // Let the last frames finish.
    Thread.sleep(forTimeInterval: 0.2)
    print("  Metal    CPU \(cpu.summary)")
    print("  Metal    GPU \(gpu.lock.withLock { gpu.stats.summary })")
}
