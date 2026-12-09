/// Collects how long frames take to draw, the baseline M7 measures Metal against.
public struct FrameStats: Sendable {
    private var samples: [Double] = []

    public init() {}

    public var count: Int { samples.count }

    /// Adds one frame's draw time, in milliseconds.
    public mutating func add(milliseconds: Double) {
        samples.append(milliseconds)
    }

    /// A one-line summary such as `120 frames: p50 1.20ms p95 2.31ms max 4.02ms`.
    public var summary: String {
        guard !samples.isEmpty else { return "0 frames" }
        let sorted = samples.sorted()
        func percentile(_ p: Double) -> Double { sorted[min(sorted.count - 1, Int(Double(sorted.count) * p))] }
        func ms(_ v: Double) -> String { String(format: "%.2fms", v) }
        return "\(samples.count) frames: p50 \(ms(percentile(0.5))) p95 \(ms(percentile(0.95))) max \(ms(sorted.last!))"
    }

    public mutating func reset() { samples.removeAll(keepingCapacity: true) }
}
