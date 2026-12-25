// swift-tools-version: 5.10
import PackageDescription

let package = Package(
    name: "BoardingDock",
    platforms: [
        .macOS(.v13)
    ],
    products: [
        .executable(name: "BoardingDock", targets: ["BoardingDock"])
    ],
    targets: [
        .executableTarget(
            name: "BoardingDock",
            path: "Sources/BoardingDock",
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("WebKit"),
                .linkedFramework("Network"),
                .linkedFramework("Security"),
                .linkedFramework("Carbon"),
                .linkedFramework("ServiceManagement"),
                .linkedFramework("CryptoKit"),
                .linkedFramework("ImageIO"),
                .linkedFramework("UniformTypeIdentifiers")
            ]
        )
    ]
)
