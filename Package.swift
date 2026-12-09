// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "Neoplex",
    platforms: [.macOS(.v14)],
    products: [
        .library(name: "NeoplexCore", targets: ["NeoplexCore"]),
        .executable(name: "Neoplex", targets: ["Neoplex"]),
        .executable(name: "neoplex-replay", targets: ["neoplex-replay"]),
    ],
    targets: [
        // Pure Swift, no AppKit. Must keep building on Linux.
        .target(name: "NeoplexCore"),
        .executableTarget(name: "neoplex-replay", dependencies: ["NeoplexCore"]),
        .executableTarget(name: "Neoplex", dependencies: ["NeoplexCore"]),
        .testTarget(name: "NeoplexCoreTests", dependencies: ["NeoplexCore"]),
    ]
)
