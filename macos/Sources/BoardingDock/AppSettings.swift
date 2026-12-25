import Foundation
import os

/// 应用运行时数据目录与 JSON 设置存储（~/Library/Application Support/BoardingDock/）
/// 与 Windows 版 data/settings.json 字段保持 100% 协议兼容，可直接复用同一套前端设置面板。
struct AppPaths: Sendable {
    let bundleResourcesDir: URL
    let appSupportDir: URL
    let dataDir: URL
    let airlinesDir: URL
    let cacheDir: URL
    let updatesDir: URL
    let settingsFile: URL
    let missingLogosFile: URL
    let userConfigFile: URL

    static func resolve() -> AppPaths {
        let fm = FileManager.default
        let bundleRes: URL = {
            if let res = Bundle.main.resourceURL,
               fm.fileExists(atPath: res.appendingPathComponent("web/index.html").path) {
                return res
            }
            // SwiftPM 本地开发直接运行时的回退路径
            let cwd = URL(fileURLWithPath: fm.currentDirectoryPath, isDirectory: true)
            for candidate in [
                cwd.appendingPathComponent("Resources", isDirectory: true),
                cwd,
                cwd.deletingLastPathComponent()
            ] {
                if fm.fileExists(atPath: candidate.appendingPathComponent("web/index.html").path) {
                    return candidate
                }
            }
            return Bundle.main.resourceURL ?? cwd
        }()

        let baseSupport = fm.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory(), isDirectory: true)
                .appendingPathComponent("Library/Application Support", isDirectory: true)
        let appSupport = baseSupport.appendingPathComponent("BoardingDock", isDirectory: true)
        let dataDir = appSupport.appendingPathComponent("data", isDirectory: true)
        let airlinesDir = dataDir.appendingPathComponent("airlines", isDirectory: true)
        let cacheDir = dataDir.appendingPathComponent("cache", isDirectory: true)
        let updatesDir = cacheDir.appendingPathComponent("updates", isDirectory: true)

        for dir in [appSupport, dataDir, airlinesDir, cacheDir, updatesDir] {
            try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
        }

        return AppPaths(
            bundleResourcesDir: bundleRes,
            appSupportDir: appSupport,
            dataDir: dataDir,
            airlinesDir: airlinesDir,
            cacheDir: cacheDir,
            updatesDir: updatesDir,
            settingsFile: dataDir.appendingPathComponent("settings.json"),
            missingLogosFile: cacheDir.appendingPathComponent("missing_logos.json"),
            userConfigFile: appSupport.appendingPathComponent("config.js")
        )
    }

    /// 扫描内置与本地缓存的所有离线航司两字码 PNG（去重升序）
    func listLocalAirlineCodes() -> [String] {
        let fm = FileManager.default
        var codes = Set<String>()
        let dirs = [
            bundleResourcesDir.appendingPathComponent("data/airlines", isDirectory: true),
            airlinesDir
        ]
        for dir in dirs {
            guard let items = try? fm.contentsOfDirectory(atPath: dir.path) else { continue }
            for name in items where name.lowercased().hasSuffix(".png") {
                let base = String(name.dropLast(4)).uppercased()
                if !base.isEmpty { codes.insert(base) }
            }
        }
        return codes.sorted()
    }
}

enum DisplayMode: String, Sendable {
    case widget
    case sidebar
}

enum WindowLayer: String, Sendable {
    case bottom   // 贴附 macOS 桌面壁纸层（类苹果原生桌面小组件）
    case normal   // 普通浮动窗口
    case topmost  // 始终置顶
}

enum SidebarEdge: String, Sendable {
    case left
    case right
}

/// 持有并与磁盘同步全部用户配置（保留前端任意扩展键值）
@MainActor
final class SettingsStore {
    private static let logger = Logger(subsystem: "io.github.chenyyihao.boarding-dock", category: "settings")

    let paths: AppPaths
    private(set) var rawDict: [String: Any] = [:]

    var displayMode: DisplayMode = .widget
    var windowLayer: WindowLayer = .bottom   // macOS 默认直接贴附桌面层，开箱即享苹果桌面小组件观感
    var sidebarEdge: SidebarEdge = .right
    var sidebarWidth: Double = 760
    var sidebarHeight: Double = 0
    var sidebarAutoHide: Bool = true
    var sidebarShowEdgeHandle: Bool = true
    var windowOpacity: Double = 0.96
    var lockPosition: Bool = false
    var showInDock: Bool = false
    var directConnect: Bool = true
    var preferredCloudflareIps: String = ""
    var autoCheckUpdates: Bool = true
    var skippedUpdateVersion: String = ""
    var updateRepo: String = UpdateService.defaultRepo
    var airportCode: String = "HKG"
    var defaultView: String = "dep"

    var savedWindowX: Double?
    var savedWindowY: Double?
    var savedWindowWidth: Double = 960
    var savedWindowHeight: Double = 520

    init(paths: AppPaths) {
        self.paths = paths
        loadFromDisk()
    }

    func loadFromDisk() {
        guard let data = try? Data(contentsOf: paths.settingsFile),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            // 首次启动默认贴附桌面小组件层，并默认展示免 Key 的香港机场或用户所选机场
            rawDict["windowLayer"] = windowLayer.rawValue
            rawDict["displayMode"] = displayMode.rawValue
            rawDict["sidebarEdge"] = sidebarEdge.rawValue
            rawDict["autoCheckUpdates"] = autoCheckUpdates
            return
        }

        rawDict = obj
        syncTypedFieldsFromRaw()
    }

    func mergeAndSave(_ incoming: [String: Any]) {
        for (k, v) in incoming {
            rawDict[k] = v
        }
        syncTypedFieldsFromRaw()
        saveToDisk()
    }

    func saveToDisk() {
        rawDict["displayMode"] = displayMode.rawValue
        rawDict["windowLayer"] = windowLayer.rawValue
        rawDict["sidebarEdge"] = sidebarEdge.rawValue
        rawDict["sidebarWidth"] = Int(round(sidebarWidth))
        rawDict["sidebarHeight"] = Int(round(sidebarHeight))
        rawDict["sidebarAutoHide"] = sidebarAutoHide
        rawDict["sidebarShowEdgeHandle"] = sidebarShowEdgeHandle
        rawDict["windowOpacity"] = (windowOpacity * 100).rounded() / 100
        rawDict["lockPosition"] = lockPosition
        rawDict["showInTaskbar"] = showInDock
        rawDict["directConnect"] = directConnect
        rawDict["preferredCloudflareIps"] = preferredCloudflareIps
        rawDict["autoCheckUpdates"] = autoCheckUpdates
        rawDict["skippedUpdateVersion"] = skippedUpdateVersion
        if let x = savedWindowX { rawDict["windowX"] = Int(round(x)) }
        if let y = savedWindowY { rawDict["windowY"] = Int(round(y)) }
        rawDict["windowWidth"] = Int(round(savedWindowWidth))
        rawDict["windowHeight"] = Int(round(savedWindowHeight))

        do {
            let data = try JSONSerialization.data(withJSONObject: rawDict, options: [.prettyPrinted, .sortedKeys])
            let tmp = paths.settingsFile.appendingPathExtension("tmp")
            try data.write(to: tmp, options: .atomic)
            if FileManager.default.fileExists(atPath: paths.settingsFile.path) {
                _ = try FileManager.default.replaceItemAt(paths.settingsFile, withItemAt: tmp)
            } else {
                try FileManager.default.moveItem(at: tmp, to: paths.settingsFile)
            }
        } catch {
            Self.logger.error("Failed to write settings.json: \(error.localizedDescription, privacy: .public)")
        }
    }

    func rawJSONString() -> String {
        guard let data = try? JSONSerialization.data(withJSONObject: rawDict, options: []),
              let str = String(data: data, encoding: .utf8) else {
            return "{}"
        }
        return str
    }

    private func syncTypedFieldsFromRaw() {
        if let dm = rawDict["displayMode"] as? String, let parsed = DisplayMode(rawValue: dm) {
            displayMode = parsed
        }
        if let wl = rawDict["windowLayer"] as? String, let parsed = WindowLayer(rawValue: wl) {
            windowLayer = parsed
        }
        if let se = rawDict["sidebarEdge"] as? String, let parsed = SidebarEdge(rawValue: se) {
            sidebarEdge = parsed
        }
        if let sw = doubleValue(rawDict["sidebarWidth"]) { sidebarWidth = max(520, sw) }
        if let sh = doubleValue(rawDict["sidebarHeight"]) { sidebarHeight = sh <= 0 ? 0 : max(280, sh) }
        if let ah = rawDict["sidebarAutoHide"] as? Bool { sidebarAutoHide = ah }
        if let handle = rawDict["sidebarShowEdgeHandle"] as? Bool { sidebarShowEdgeHandle = handle }
        if let op = doubleValue(rawDict["windowOpacity"]) { windowOpacity = min(1.0, max(0.45, op)) }
        if let lk = rawDict["lockPosition"] as? Bool { lockPosition = lk }
        if let dock = rawDict["showInTaskbar"] as? Bool { showInDock = dock }
        if let dc = rawDict["directConnect"] as? Bool { directConnect = dc }
        if let ips = rawDict["preferredCloudflareIps"] as? String { preferredCloudflareIps = ips.trimmingCharacters(in: .whitespacesAndNewlines) }
        if let upd = rawDict["autoCheckUpdates"] as? Bool { autoCheckUpdates = upd }
        if let skip = rawDict["skippedUpdateVersion"] as? String { skippedUpdateVersion = UpdateService.normalizeVersion(skip) }
        if let repo = rawDict["updateRepo"] as? String, !repo.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            updateRepo = repo.trimmingCharacters(in: CharacterSet(charactersIn: " /"))
        }
        if let ac = rawDict["airportCode"] as? String, !ac.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            airportCode = ac.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
        }
        if let dv = rawDict["defaultView"] as? String { defaultView = dv == "arr" ? "arr" : "dep" }

        if let wx = doubleValue(rawDict["windowX"]) { savedWindowX = wx }
        if let wy = doubleValue(rawDict["windowY"]) { savedWindowY = wy }
        if let ww = doubleValue(rawDict["windowWidth"]) { savedWindowWidth = max(520, ww) }
        if let wh = doubleValue(rawDict["windowHeight"]) { savedWindowHeight = max(280, wh) }
    }

    private func doubleValue(_ value: Any?) -> Double? {
        if let d = value as? Double { return d }
        if let i = value as? Int { return Double(i) }
        if let n = value as? NSNumber { return n.doubleValue }
        return nil
    }
}
