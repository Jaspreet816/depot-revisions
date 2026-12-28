// swift-tools-version:5.9
import PackageDescription
let package = Package(
    name: "Depot",
    platforms: [.macOS(.v14)],
    targets: [
        .target(name: "DepotCore"),
        .executableTarget(name: "Depot", dependencies: ["DepotCore"]),
        .testTarget(name: "DepotCoreTests", dependencies: ["DepotCore"]),
    ]
)
