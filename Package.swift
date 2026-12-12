// swift-tools-version: 6.0
import PackageDescription

var products: [Product] = [
    .library(name: "NeoplexCore", targets: ["NeoplexCore"]),
    .executable(name: "neoplex-replay", targets: ["neoplex-replay"]),
]
var targets: [Target] = [
    // Pure Swift, no AppKit. Must keep building on Linux.
    // Lua/ holds the Lua sent to nvim; the Windows app embeds the same files.
    .target(name: "NeoplexCore", resources: [.copy("Lua")]),
    .executableTarget(name: "neoplex-replay", dependencies: ["NeoplexCore"]),
    .testTarget(name: "NeoplexCoreTests", dependencies: ["NeoplexCore"]),
]

// CoreText and AppKit exist only on macOS, so Linux builds leave these out.
#if os(macOS)
products.append(.executable(name: "Neoplex", targets: ["Neoplex"]))
products.append(.executable(name: "neoplex-bench", targets: ["neoplex-bench"]))
targets += [
    .executableTarget(name: "neoplex-bench", dependencies: ["NeoplexCore", "NeoplexRender"]),
    .target(name: "NeoplexRender", dependencies: ["NeoplexCore"]),
    .executableTarget(name: "Neoplex", dependencies: ["NeoplexCore", "NeoplexRender"]),
    .testTarget(name: "NeoplexRenderTests", dependencies: ["NeoplexRender"]),
]
#endif

let package = Package(
    name: "Neoplex",
    platforms: [.macOS(.v14)],
    products: products,
    targets: targets
)
