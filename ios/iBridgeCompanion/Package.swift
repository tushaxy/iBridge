// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "iBridgeCompanion",
    platforms: [
        .iOS(.v16)
    ],
    products: [
        .library(
            name: "iBridgeCore",
            targets: ["iBridgeCore"]
        )
    ],
    targets: [
        .target(
            name: "iBridgeCore",
            path: "Sources/Core"
        ),
        .testTarget(
            name: "iBridgeCoreTests",
            dependencies: ["iBridgeCore"],
            path: "Tests/iBridgeCoreTests"
        )
    ]
)
