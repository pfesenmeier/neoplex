import CoreGraphics

/// Box-drawing, block and Powerline separator characters, drawn as shapes
/// that fill the cell instead of with the font.
///
/// A font's own glyphs for these are sized to the font, not the cell, so
/// with any line height above the font's (`linespace`, or a font with tall
/// metrics) vertical lines and blocks leave gaps between rows. Drawn here
/// they meet their neighbors exactly.
///
/// Shapes are in cell coordinates with y going down: (0, 0) is the cell's
/// top-left corner. The renderer clips each cell's shapes to the cell.
public enum BoxShape: Equatable {
    case rect(CGRect)
    case fill(CGPath)
    case stroke(CGPath, width: CGFloat)
    /// A rect drawn in the text color at this opacity (the shade blocks).
    case shade(CGRect, alpha: CGFloat)
}

public enum BoxDrawing {
    /// True for the characters this draws itself.
    public static func handles(_ text: String) -> Bool {
        // The range check first: it rules out almost every cell without
        // counting the scalars, and this runs for every cell of every frame.
        guard let v = text.unicodeScalars.first?.value,
              (0x2500 ... 0x259F).contains(v) || (0xE0B0 ... 0xE0B4).contains(v) || v == 0xE0B6
        else { return false }
        return text.unicodeScalars.count == 1
    }

    /// The shapes for `text` in a cell of `cell` size. `thickness` is the
    /// light line width; heavy lines are twice that.
    public static func shapes(for text: String, cell: CGSize, thickness: CGFloat) -> [BoxShape] {
        guard handles(text), let v = text.unicodeScalars.first?.value else { return [] }
        let t = max(1, thickness.rounded())
        if let spec = armTable[v] { return Arms(spec).shapes(cell: cell, t: t) }
        if let dash = dashTable[v] { return dashes(dash, cell: cell, t: t) }
        switch v {
        case 0x256D ... 0x2570: return [roundedCorner(v, cell: cell, t: t)]
        case 0x2571 ... 0x2573: return diagonals(v, cell: cell, t: t)
        case 0x2580 ... 0x259F: return block(v, cell: cell)
        default: return powerline(v, cell: cell, t: t)
        }
    }

    // MARK: Lines

    /// The span of a line of width `w` centered on `c`, on whole points.
    /// Every line shape goes through this, so they all line up.
    static func span(_ c: CGFloat, _ w: CGFloat) -> (lo: CGFloat, hi: CGFloat) {
        let lo = (c - w / 2).rounded(.down)
        return (lo, lo + w)
    }

    enum Weight: Character {
        case none = "0", light = "L", heavy = "H", double = "D"
    }

    /// The four arms of a line character, from the center to each edge.
    struct Arms {
        var up: Weight, right: Weight, down: Weight, left: Weight

        /// `spec` lists the arms as up, right, down, left: "0L0L" is ─.
        init(_ spec: String) {
            let w = spec.map { Weight(rawValue: $0)! }
            (up, right, down, left) = (w[0], w[1], w[2], w[3])
        }

        func shapes(cell: CGSize, t: CGFloat) -> [BoxShape] {
            let cx = (cell.width / 2).rounded(.down)
            let cy = (cell.height / 2).rounded(.down)
            let heavy = 2 * t
            // Double lines: two light strokes one stroke width apart.
            let d = t

            let span = BoxDrawing.span
            func width(_ w: Weight) -> CGFloat { w == .heavy ? heavy : t }

            /// Where the vertical (or horizontal) lines through the center sit,
            /// for the arms across them to meet. nil when there are none.
            func lines(_ a: Weight, _ b: Weight, center c: CGFloat)
                -> (lo: CGFloat, hi: CGFloat, double: (first: (lo: CGFloat, hi: CGFloat), second: (lo: CGFloat, hi: CGFloat))?)? {
                if a == .double || b == .double {
                    let first = span(c - d, t), second = span(c + d, t)
                    return (first.lo, second.hi, (first, second))
                }
                let ws = [a, b].filter { $0 != .none }.map(width)
                guard let w = ws.max() else { return nil }
                let s = span(c, w)
                return (s.lo, s.hi, nil)
            }
            let vertical = lines(up, down, center: cx)
            let horizontal = lines(left, right, center: cy)

            var out: [BoxShape] = []
            func hLine(_ x0: CGFloat, _ x1: CGFloat, _ s: (lo: CGFloat, hi: CGFloat)) {
                if x1 > x0 { out.append(.rect(CGRect(x: x0, y: s.lo, width: x1 - x0, height: s.hi - s.lo))) }
            }
            func vLine(_ y0: CGFloat, _ y1: CGFloat, _ s: (lo: CGFloat, hi: CGFloat)) {
                if y1 > y0 { out.append(.rect(CGRect(x: s.lo, y: y0, width: s.hi - s.lo, height: y1 - y0))) }
            }

            // Horizontal arms. `toward` is the x the arm reaches at the center
            // end, for the left arm (the right arm mirrors it).
            for isRight in [false, true] {
                let w = isRight ? right : left
                guard w != .none else { continue }
                // How far a stroke reaches into the center: to the near or far
                // side of what it meets there.
                func reach(near: Bool) -> CGFloat {
                    guard let v = vertical else { return cx }
                    if let dbl = v.double {
                        let stroke = (near == !isRight) ? dbl.first : dbl.second
                        return isRight ? stroke.lo : stroke.hi
                    }
                    return isRight ? v.lo : v.hi
                }
                func draw(_ s: (lo: CGFloat, hi: CGFloat), near: Bool) {
                    let x = reach(near: near)
                    isRight ? hLine(x, cell.width, s) : hLine(0, x, s)
                }
                if w == .double {
                    let upper = span(cy - d, t), lower = span(cy + d, t)
                    if vertical?.double != nil {
                        // Meeting a double line: stop at its near stroke where the
                        // arm on that side blocks the way, else run to the far one.
                        draw(upper, near: up != .none)
                        draw(lower, near: down != .none)
                    } else {
                        draw(upper, near: false)
                        draw(lower, near: false)
                    }
                } else {
                    // A single line stops at the near stroke of a double line
                    // only where that line runs past on both sides and nothing
                    // continues across (╟). Otherwise it reaches the far stroke,
                    // closing corners (╒) and crossing through (╪, ╞).
                    let opposite = isRight ? left : right
                    draw(span(cy, width(w)), near: up != .none && down != .none && opposite == .none)
                }
            }

            // Vertical arms, the same way.
            for isDown in [false, true] {
                let w = isDown ? down : up
                guard w != .none else { continue }
                func reach(near: Bool) -> CGFloat {
                    guard let h = horizontal else { return cy }
                    if let dbl = h.double {
                        let stroke = (near == !isDown) ? dbl.first : dbl.second
                        return isDown ? stroke.lo : stroke.hi
                    }
                    return isDown ? h.lo : h.hi
                }
                func draw(_ s: (lo: CGFloat, hi: CGFloat), near: Bool) {
                    let y = reach(near: near)
                    isDown ? vLine(y, cell.height, s) : vLine(0, y, s)
                }
                if w == .double {
                    let first = span(cx - d, t), second = span(cx + d, t)
                    if horizontal?.double != nil {
                        draw(first, near: left != .none)
                        draw(second, near: right != .none)
                    } else {
                        draw(first, near: false)
                        draw(second, near: false)
                    }
                } else {
                    let opposite = isDown ? up : down
                    draw(span(cx, width(w)), near: left != .none && right != .none && opposite == .none)
                }
            }
            return out
        }
    }

    /// Up, right, down, left for each plain line character.
    static let armTable: [UInt32: String] = [
        0x2500: "0L0L", 0x2501: "0H0H", 0x2502: "L0L0", 0x2503: "H0H0",
        0x250C: "0LL0", 0x250D: "0HL0", 0x250E: "0LH0", 0x250F: "0HH0",
        0x2510: "00LL", 0x2511: "00LH", 0x2512: "00HL", 0x2513: "00HH",
        0x2514: "LL00", 0x2515: "LH00", 0x2516: "HL00", 0x2517: "HH00",
        0x2518: "L00L", 0x2519: "L00H", 0x251A: "H00L", 0x251B: "H00H",
        0x251C: "LLL0", 0x251D: "LHL0", 0x251E: "HLL0", 0x251F: "LLH0",
        0x2520: "HLH0", 0x2521: "HHL0", 0x2522: "LHH0", 0x2523: "HHH0",
        0x2524: "L0LL", 0x2525: "L0LH", 0x2526: "H0LL", 0x2527: "L0HL",
        0x2528: "H0HL", 0x2529: "H0LH", 0x252A: "L0HH", 0x252B: "H0HH",
        0x252C: "0LLL", 0x252D: "0LLH", 0x252E: "0HLL", 0x252F: "0HLH",
        0x2530: "0LHL", 0x2531: "0LHH", 0x2532: "0HHL", 0x2533: "0HHH",
        0x2534: "LL0L", 0x2535: "LL0H", 0x2536: "LH0L", 0x2537: "LH0H",
        0x2538: "HL0L", 0x2539: "HL0H", 0x253A: "HH0L", 0x253B: "HH0H",
        0x253C: "LLLL", 0x253D: "LLLH", 0x253E: "LHLL", 0x253F: "LHLH",
        0x2540: "HLLL", 0x2541: "LLHL", 0x2542: "HLHL", 0x2543: "HLLH",
        0x2544: "HHLL", 0x2545: "LLHH", 0x2546: "LHHL", 0x2547: "HHLH",
        0x2548: "LHHH", 0x2549: "HLHH", 0x254A: "HHHL", 0x254B: "HHHH",
        0x2550: "0D0D", 0x2551: "D0D0",
        0x2552: "0DL0", 0x2553: "0LD0", 0x2554: "0DD0",
        0x2555: "00LD", 0x2556: "00DL", 0x2557: "00DD",
        0x2558: "LD00", 0x2559: "DL00", 0x255A: "DD00",
        0x255B: "L00D", 0x255C: "D00L", 0x255D: "D00D",
        0x255E: "LDL0", 0x255F: "DLD0", 0x2560: "DDD0",
        0x2561: "L0LD", 0x2562: "D0DL", 0x2563: "D0DD",
        0x2564: "0DLD", 0x2565: "0LDL", 0x2566: "0DDD",
        0x2567: "LD0D", 0x2568: "DL0L", 0x2569: "DD0D",
        0x256A: "LDLD", 0x256B: "DLDL", 0x256C: "DDDD",
        0x2574: "000L", 0x2575: "L000", 0x2576: "0L00", 0x2577: "00L0",
        0x2578: "000H", 0x2579: "H000", 0x257A: "0H00", 0x257B: "00H0",
        0x257C: "0H0L", 0x257D: "L0H0", 0x257E: "0L0H", 0x257F: "H0L0",
    ]

    /// Dashed lines: horizontal or not, heavy or not, and how many dashes.
    static let dashTable: [UInt32: (horizontal: Bool, heavy: Bool, count: Int)] = [
        0x2504: (true, false, 3), 0x2505: (true, true, 3), 0x2506: (false, false, 3), 0x2507: (false, true, 3),
        0x2508: (true, false, 4), 0x2509: (true, true, 4), 0x250A: (false, false, 4), 0x250B: (false, true, 4),
        0x254C: (true, false, 2), 0x254D: (true, true, 2), 0x254E: (false, false, 2), 0x254F: (false, true, 2),
    ]

    /// Dashes centered in equal slots, so a row of them keeps an even rhythm.
    static func dashes(_ dash: (horizontal: Bool, heavy: Bool, count: Int), cell: CGSize, t: CGFloat) -> [BoxShape] {
        let w = dash.heavy ? 2 * t : t
        let length = dash.horizontal ? cell.width : cell.height
        let slot = length / CGFloat(dash.count)
        let gap = max(1, (slot / 3).rounded())
        var out: [BoxShape] = []
        for i in 0 ..< dash.count {
            let start = (CGFloat(i) * slot + gap / 2).rounded()
            let end = (CGFloat(i + 1) * slot - gap / 2).rounded()
            if dash.horizontal {
                let y = span((cell.height / 2).rounded(.down), w).lo
                out.append(.rect(CGRect(x: start, y: y, width: end - start, height: w)))
            } else {
                let x = span((cell.width / 2).rounded(.down), w).lo
                out.append(.rect(CGRect(x: x, y: start, width: w, height: end - start)))
            }
        }
        return out
    }

    /// ╭ ╮ ╯ ╰: a quarter circle joining the two arms, on the same center
    /// lines as ─ and │ so they connect.
    static func roundedCorner(_ v: UInt32, cell: CGSize, t: CGFloat) -> BoxShape {
        // The center of a light line's span, as `Arms` places it.
        let cx = span((cell.width / 2).rounded(.down), t).lo + t / 2
        let cy = span((cell.height / 2).rounded(.down), t).lo + t / 2
        let r = min(cell.width, cell.height) / 2
        let path = CGMutablePath()
        let (fromX, toY): (CGFloat, CGFloat)
        switch v {
        case 0x256D: (fromX, toY) = (cell.width, cell.height) // ╭ right and down
        case 0x256E: (fromX, toY) = (0, cell.height)          // ╮ left and down
        case 0x256F: (fromX, toY) = (0, 0)                    // ╯ left and up
        default: (fromX, toY) = (cell.width, 0)               // ╰ right and up
        }
        path.move(to: CGPoint(x: fromX, y: cy))
        path.addArc(tangent1End: CGPoint(x: cx, y: cy), tangent2End: CGPoint(x: cx, y: toY), radius: r)
        path.addLine(to: CGPoint(x: cx, y: toY))
        return .stroke(path, width: t)
    }

    /// ╱ ╲ ╳, corner to corner. Drawn a little past the cell (and clipped),
    /// so neighbors join into one line.
    static func diagonals(_ v: UInt32, cell: CGSize, t: CGFloat) -> [BoxShape] {
        let dx = cell.width / cell.height * t
        var out: [BoxShape] = []
        if v != 0x2572 {
            let p = CGMutablePath()
            p.move(to: CGPoint(x: -dx, y: cell.height + t))
            p.addLine(to: CGPoint(x: cell.width + dx, y: -t))
            out.append(.stroke(p, width: t))
        }
        if v != 0x2571 {
            let p = CGMutablePath()
            p.move(to: CGPoint(x: -dx, y: -t))
            p.addLine(to: CGPoint(x: cell.width + dx, y: cell.height + t))
            out.append(.stroke(p, width: t))
        }
        return out
    }

    // MARK: Blocks

    static func block(_ v: UInt32, cell: CGSize) -> [BoxShape] {
        let w = cell.width, h = cell.height
        // Fractions of the cell, on whole points so neighbors meet without a seam.
        func x(_ f: CGFloat) -> CGFloat { (w * f).rounded() }
        func y(_ f: CGFloat) -> CGFloat { (h * f).rounded() }
        func rect(_ x0: CGFloat, _ y0: CGFloat, _ x1: CGFloat, _ y1: CGFloat) -> BoxShape {
            .rect(CGRect(x: x0, y: y0, width: x1 - x0, height: y1 - y0))
        }
        let full = CGRect(origin: .zero, size: cell)
        switch v {
        case 0x2580: return [rect(0, 0, w, y(0.5))]                                   // ▀
        case 0x2581 ... 0x2588: return [rect(0, y(1 - CGFloat(v - 0x2580) / 8), w, h)] // ▁ … █
        case 0x2589 ... 0x258F: return [rect(0, 0, x(CGFloat(0x2590 - v) / 8), h)]     // ▉ … ▏
        case 0x2590: return [rect(x(0.5), 0, w, h)]                                   // ▐
        case 0x2591: return [.shade(full, alpha: 0.25)]                               // ░
        case 0x2592: return [.shade(full, alpha: 0.5)]                                // ▒
        case 0x2593: return [.shade(full, alpha: 0.75)]                               // ▓
        case 0x2594: return [rect(0, 0, w, y(1.0 / 8))]                               // ▔
        case 0x2595: return [rect(x(7.0 / 8), 0, w, h)]                               // ▕
        default:
            // Quadrants, ▖ to ▟: which of upper-left, upper-right, lower-left
            // and lower-right are filled.
            let quadrants: [UInt32: [Bool]] = [
                0x2596: [false, false, true, false], 0x2597: [false, false, false, true],
                0x2598: [true, false, false, false], 0x2599: [true, false, true, true],
                0x259A: [true, false, false, true], 0x259B: [true, true, true, false],
                0x259C: [true, true, false, true], 0x259D: [false, true, false, false],
                0x259E: [false, true, true, false], 0x259F: [false, true, true, true],
            ]
            guard let q = quadrants[v] else { return [] }
            let mx = x(0.5), my = y(0.5)
            let rects = [rect(0, 0, mx, my), rect(mx, 0, w, my), rect(0, my, mx, h), rect(mx, my, w, h)]
            return zip(q, rects).filter(\.0).map(\.1)
        }
    }

    // MARK: Powerline

    /// The statusline separators: solid and outline arrows, and half circles.
    static func powerline(_ v: UInt32, cell: CGSize, t: CGFloat) -> [BoxShape] {
        let w = cell.width, h = cell.height
        let path = CGMutablePath()
        switch v {
        case 0xE0B0, 0xE0B1: // solid and outline arrow pointing right
            path.addLines(between: [CGPoint(x: 0, y: 0), CGPoint(x: w, y: h / 2), CGPoint(x: 0, y: h)])
        case 0xE0B2, 0xE0B3: // pointing left
            path.addLines(between: [CGPoint(x: w, y: 0), CGPoint(x: 0, y: h / 2), CGPoint(x: w, y: h)])
        case 0xE0B4: // right half circle
            path.addEllipse(in: CGRect(x: -w, y: 0, width: 2 * w, height: h))
        case 0xE0B6: // left half circle
            path.addEllipse(in: CGRect(x: 0, y: 0, width: 2 * w, height: h))
        default:
            return []
        }
        if v == 0xE0B1 || v == 0xE0B3 { return [.stroke(path, width: t)] }
        path.closeSubpath()
        return [.fill(path)]
    }
}

extension BoxDrawing {
    /// Draws the shapes for `text` with the context's fill and stroke colors.
    /// The context must already be in cell coordinates: (0, 0) at the cell's
    /// top-left, y going down. Shapes are clipped to the cell.
    static func draw(_ text: String, cell: CGSize, thickness: CGFloat, in context: CGContext) {
        context.saveGState()
        defer { context.restoreGState() }
        context.setLineCap(.butt)
        context.clip(to: CGRect(origin: .zero, size: cell))
        for shape in shapes(for: text, cell: cell, thickness: thickness) {
            switch shape {
            case let .rect(r):
                context.fill(r)
            case let .fill(path):
                context.addPath(path)
                context.fillPath()
            case let .stroke(path, width):
                context.setLineWidth(width)
                context.addPath(path)
                context.strokePath()
            case let .shade(r, alpha):
                context.setAlpha(alpha)
                context.fill(r)
                context.setAlpha(1)
            }
        }
    }
}
