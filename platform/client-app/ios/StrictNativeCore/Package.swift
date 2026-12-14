// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "StrictNativeCore",
    platforms: [.iOS(.v15), .macOS(.v12)],
    products: [
        .library(name: "StrictNativeCore", targets: ["StrictNativeCore"])
    ],
    targets: [
        .target(name: "StrictNativeCore"),
        .testTarget(name: "StrictNativeCoreTests", dependencies: ["StrictNativeCore"]),
    ]
)
