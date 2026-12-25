import AppKit
import Foundation
import ServiceManagement
import WebKit
import os

/// macOS 应用主控制器：
/// - 桥接 WKWebView 与现有 web/ 前端（100% 复用 HTML/CSS/JS，免改 Windows 源码）
/// - 统筹桌面小组件窗口、菜单栏图标、全局快捷键 Option+W、直连网络引擎、图标缓存与 GitHub 自动更新
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, WKScriptMessageHandler {
    private static let logger = Logger(subsystem: "io.github.chenyyihao.boarding-dock", category: "app")
    private static let messageHandlerName = "fidsHost"

    private let paths = AppPaths.resolve()
    private lazy var settings = SettingsStore(paths: paths)
    private lazy var network = DirectNetworkService(directConnect: settings.directConnect)
    private lazy var logoCache = AirlineLogoCache(paths: paths)
    private lazy var schemeHandler = FidsSchemeHandler(paths: paths)

    private var webView: WKWebView!
    private var windowController: FidsWindowController!
    private var menuBar: MenuBarController!
    private var hotKey: GlobalHotKey?

    private var latestUpdateInfo: UpdateInfo?
    private var updateCheckInFlight = false
    private var updateDownloadTask: Task<Void, Never>?

    func applicationDidFinishLaunching(_ notification: Notification) {
        applyActivationPolicy()
        setupStandardEditMenu()

        let webConfig = makeWebViewConfiguration()
        webView = WKWebView(frame: .zero, configuration: webConfig)

        windowController = FidsWindowController(
            settings: settings,
            webView: webView,
            onStateChanged: { [weak self] in
                self?.syncAllChromeAndNotifyWeb()
            },
            onSidebarMotion: { [weak self] phase, edge in
                self?.sendToWeb(["type": "sidebarMotion", "phase": phase, "edge": edge])
            }
        )

        menuBar = MenuBarController(actions: MenuBarActions(
            onPrimaryClick: { [weak self] in
                guard let self else { return }
                if self.settings.displayMode == .sidebar {
                    self.windowController.toggleSidebar()
                } else {
                    self.windowController.showAndFocusForInteraction()
                }
            },
            onOpenSettings: { [weak self] in
                guard let self else { return }
                if self.settings.displayMode == .sidebar {
                    self.windowController.settingsOpen = true
                }
                self.windowController.showAndFocusForInteraction()
                self.sendToWeb(["type": "hostCommand", "command": "openSettings"])
            },
            onSetDisplayMode: { [weak self] mode in
                self?.windowController.setDisplayMode(mode, persist: true)
            },
            onSetWindowLayer: { [weak self] layer in
                self?.windowController.setWindowLayer(layer, persist: true)
            },
            onSetSidebarEdge: { [weak self] edge in
                self?.windowController.setSidebarEdge(edge, persist: true)
            },
            onToggleView: { [weak self] in
                self?.sendToWeb(["type": "hostCommand", "command": "toggleView"])
            },
            onRefresh: { [weak self] in
                self?.sendToWeb(["type": "hostCommand", "command": "refresh"])
            },
            onToggleLock: { [weak self] in
                guard let self else { return }
                self.settings.lockPosition.toggle()
                self.settings.saveToDisk()
                self.syncAllChromeAndNotifyWeb()
            },
            onToggleFullscreen: { [weak self] in
                self?.windowController.toggleFullscreen()
            },
            onResetBounds: { [weak self] in
                self?.windowController.resetBounds()
            },
            onOpenDataFolder: { [weak self] in
                guard let self else { return }
                NSWorkspace.shared.open(self.paths.dataDir)
            },
            onToggleAutoStart: { [weak self] in
                self?.toggleAutoStart()
            },
            onCheckUpdates: { [weak self] in
                guard let self else { return }
                self.windowController.updateModalOpen = true
                self.windowController.showAndFocusForInteraction()
                self.sendToWeb(["type": "hostCommand", "command": "checkUpdates"])
            },
            onQuit: {
                NSApp.terminate(nil)
            }
        ))

        menuBar.updateBadge(code: settings.airportCode, view: settings.defaultView)

        hotKey = GlobalHotKey { [weak self] in
            guard let self else { return }
            if self.settings.displayMode == .sidebar {
                self.windowController.toggleSidebar()
            } else {
                self.windowController.showAndFocusForInteraction()
            }
        }

        windowController.showInitial()
        webView.load(URLRequest(url: FidsSchemeHandler.entryURL))

        // 启动时静默清理上次残留的过期更新镜像
        let updatesDir = paths.updatesDir
        Task.detached(priority: .utility) {
            UpdateService.cleanupOldDownloads(in: updatesDir)
        }

        // 启动 4.5 秒后静默检查 GitHub Releases 新版本
        if settings.autoCheckUpdates {
            Task { [weak self] in
                try? await Task.sleep(nanoseconds: 4_500_000_000)
                await self?.runUpdateCheck(manual: false)
            }
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        windowController?.persistGeometry()
        windowController?.stopSpring()
        hotKey?.unregister()
        updateDownloadTask?.cancel()
        Task { await network.cancelAll() }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        windowController?.showAndFocusForInteraction()
        return true
    }

    // MARK: - WKWebView 配置与跨平台桥接注入

    private func makeWebViewConfiguration() -> WKWebViewConfiguration {
        let cfg = WKWebViewConfiguration()
        cfg.setURLSchemeHandler(schemeHandler, forURLScheme: FidsSchemeHandler.scheme)

        let controller = WKUserContentController()
        controller.add(self, name: Self.messageHandlerName)

        let bootScript = WKUserScript(
            source: buildBootShimScript(),
            injectionTime: .atDocumentStart,
            forMainFrameOnly: true
        )
        controller.addUserScript(bootScript)

        let macPolishScript = WKUserScript(
            source: buildMacLocalizationScript(),
            injectionTime: .atDocumentEnd,
            forMainFrameOnly: true
        )
        controller.addUserScript(macPolishScript)

        cfg.userContentController = controller
        cfg.preferences.setValue(true, forKey: "developerExtrasEnabled")
        return cfg
    }

    private func buildBootShimScript() -> String {
        let logosJSON = serializeJSON(paths.listLocalAirlineCodes()) ?? "[]"
        let savedJSON = settings.rawJSONString()
        let initialState: [String: Any] = [
            "x": Int(round(settings.savedWindowX ?? 0)),
            "y": Int(round(settings.savedWindowY ?? 0)),
            "width": Int(round(settings.savedWindowWidth)),
            "height": Int(round(settings.savedWindowHeight)),
            "opacity": settings.windowOpacity,
            "layer": settings.windowLayer.rawValue,
            "locked": settings.lockPosition,
            "fullscreen": false,
            "showInTaskbar": settings.showInDock,
            "autoStart": isAutoStartEnabled(),
            "displayMode": settings.displayMode.rawValue,
            "sidebarEdge": settings.sidebarEdge.rawValue,
            "sidebarWidth": Int(round(settings.sidebarWidth)),
            "sidebarHeight": Int(round(settings.sidebarHeight)),
            "sidebarAutoHide": settings.sidebarAutoHide,
            "sidebarShowEdgeHandle": settings.sidebarShowEdgeHandle,
            "sidebarOpen": true,
            "dataDir": paths.dataDir.path,
            "appVersion": UpdateService.currentVersion(),
            "autoCheckUpdates": settings.autoCheckUpdates,
            "skippedUpdateVersion": settings.skippedUpdateVersion,
            "platform": "macos"
        ]
        let wsJSON = serializeJSON(initialState) ?? "{}"

        return """
        window.FIDS_IS_DESKTOP_HOST = true;
        window.FIDS_PLATFORM = "macos";
        window.FIDS_LOCAL_AIRLINE_LOGOS = \(logosJSON);
        window.FIDS_SAVED_SETTINGS = \(savedJSON);
        window.FIDS_WINDOW_STATE = \(wsJSON);
        (function() {
          const listeners = [];
          window.chrome = window.chrome || {};
          window.chrome.webview = {
            postMessage(payload) {
              const str = typeof payload === "string" ? payload : JSON.stringify(payload);
              window.webkit.messageHandlers.\(Self.messageHandlerName).postMessage(str);
            },
            addEventListener(type, fn) {
              if (type === "message" && typeof fn === "function") listeners.push(fn);
            },
            removeEventListener(type, fn) {
              const i = listeners.indexOf(fn);
              if (i >= 0) listeners.splice(i, 1);
            }
          };
          window.__fidsDeliverHostMessage = function(payload) {
            const ev = { data: payload };
            for (let i = 0; i < listeners.length; i++) {
              try { listeners[i](ev); } catch (_) {}
            }
          };
        })();
        """
    }

    /// 在不改动共享 web/ 源码的前提下，自动将设置面板与菜单文案适配为原生 macOS 术语
    private func buildMacLocalizationScript() -> String {
        return """
        (function() {
          function applyMacCopy() {
            const swapText = (sel, text) => {
              const node = document.querySelector(sel);
              if (node) node.textContent = text;
            };
            const hide = (sel) => {
              const node = document.querySelector(sel);
              if (node) node.style.display = "none";
            };
            hide("#sp-tb-pos-field");
            hide("#sp-tb-lock-row");
            const modeKbd = document.querySelector('[data-act="toggleDisplayMode"] kbd');
            if (modeKbd) modeKbd.textContent = "⌥W";
            const hideSpan = document.querySelector('[data-act="hideTray"] span');
            if (hideSpan) hideSpan.textContent = "隐藏到顶部菜单栏";
            const tbRow = document.getElementById("set-taskbar")?.closest(".sp-switch-row");
            if (tbRow) {
              const t = tbRow.querySelector(".sp-sw-title");
              const d = tbRow.querySelector(".sp-sw-desc");
              if (t) t.textContent = "在程序坞（Dock）显示图标";
              if (d) d.textContent = "关闭后仅常驻顶部菜单栏，更贴近苹果原生桌面小组件";
            }
            const autoRow = document.getElementById("set-autostart")?.closest(".sp-switch-row");
            if (autoRow) {
              const t = autoRow.querySelector(".sp-sw-title");
              const d = autoRow.querySelector(".sp-sw-desc");
              if (t) t.textContent = "登录 Mac 时自动启动";
              if (d) d.textContent = "开机登录 macOS 后自动拉起航班桌面小组件";
            }
            const sbRow = document.getElementById("set-sb-handle")?.closest(".sp-switch-row");
            if (sbRow) {
              const t = sbRow.querySelector(".sp-sw-title");
              const d = sbRow.querySelector(".sp-sw-desc");
              if (t) t.textContent = "在顶部菜单栏显示航班按钮";
              if (d) d.textContent = "单击菜单栏图标或按 ⌥ + W 即可从屏幕边缘丝滑弹出/收起";
            }
            swapText('[data-layer="bottom"]', "贴附桌面层（原生感）");
          }
          if (document.readyState === "loading") {
            document.addEventListener("DOMContentLoaded", applyMacCopy, { once: true });
          } else {
            applyMacCopy();
          }
        })();
        """
    }

    // MARK: - WKScriptMessageHandler（前端 → macOS 宿主消息路由）

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.name == Self.messageHandlerName else { return }
        let dict: [String: Any]?
        if let str = message.body as? String, let data = str.data(using: .utf8) {
            dict = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        } else {
            dict = message.body as? [String: Any]
        }
        guard let root = dict, let type = root["type"] as? String else { return }

        switch type {
        case "startDrag":
            windowController.beginWindowDrag()

        case "startResize":
            if let edge = root["edge"] as? String {
                windowController.beginWindowResize(edge: edge)
            }

        case "setDisplayMode":
            let mode = (root["mode"] as? String) == "sidebar" ? DisplayMode.sidebar : .widget
            windowController.setDisplayMode(mode, persist: true)

        case "toggleSidebar":
            windowController.toggleSidebar()

        case "closeSidebar":
            if settings.displayMode == .sidebar {
                windowController.closeSidebar(animate: true)
            }

        case "previewSidebarBounds":
            let edge = (root["edge"] as? String).flatMap { SidebarEdge(rawValue: $0) }
            let w = (root["width"] as? NSNumber)?.doubleValue
            let h = (root["height"] as? NSNumber)?.doubleValue
            windowController.previewSidebarBounds(edge: edge, width: w, height: h)

        case "setSidebarEdge":
            let edge = (root["edge"] as? String) == "left" ? SidebarEdge.left : .right
            windowController.setSidebarEdge(edge, persist: true)

        case "updateBadgeInfo":
            let code = (root["code"] as? String) ?? ""
            let view = (root["view"] as? String) ?? "dep"
            menuBar.updateBadge(code: code, view: view)

        case "toggleFullscreen":
            windowController.toggleFullscreen()

        case "exitFullscreen":
            if windowController.isFullscreen { windowController.setFullscreen(false) }

        case "setOpacity":
            if let op = (root["opacity"] as? NSNumber)?.doubleValue {
                windowController.setOpacity(op)
            }

        case "setLockPosition":
            if let locked = root["locked"] as? Bool {
                settings.lockPosition = locked
                settings.saveToDisk()
                syncAllChromeAndNotifyWeb()
            }

        case "setWindowLayer":
            if let raw = root["layer"] as? String, let layer = WindowLayer(rawValue: raw) {
                windowController.setWindowLayer(layer, persist: true)
            }

        case "applyWindowBounds":
            windowController.applyWidgetBounds(
                x: (root["x"] as? NSNumber)?.doubleValue,
                y: (root["y"] as? NSNumber)?.doubleValue,
                width: (root["width"] as? NSNumber)?.doubleValue,
                height: (root["height"] as? NSNumber)?.doubleValue,
                persist: false
            )

        case "resetWindowBounds":
            windowController.resetBounds()

        case "saveSettings":
            if let incoming = root["settings"] as? [String: Any] {
                applyAndSaveSettings(incoming)
            }

        case "openDataFolder":
            NSWorkspace.shared.open(paths.dataDir)

        case "settingsState":
            if let isOpen = root["open"] as? Bool {
                windowController.settingsOpen = isOpen
            }

        case "updateModalState":
            if let isOpen = root["open"] as? Bool {
                windowController.updateModalOpen = isOpen
            }

        case "minimizeToTray":
            windowController.hideToMenuBar()

        case "closeApp":
            NSApp.terminate(nil)

        case "saveCache":
            if let file = root["file"] as? String,
               let payload = root["payload"] as? String,
               file.range(of: #"^[A-Za-z0-9_-]{1,48}\.json$"#, options: .regularExpression) != nil,
               payload.utf8.count <= 2_000_000 {
                let target = paths.cacheDir.appendingPathComponent(file)
                Task.detached(priority: .utility) {
                    let tmp = target.appendingPathExtension("tmp")
                    try? payload.write(to: tmp, atomically: true, encoding: .utf8)
                    if FileManager.default.fileExists(atPath: target.path) {
                        _ = try? FileManager.default.replaceItemAt(target, withItemAt: tmp)
                    } else {
                        try? FileManager.default.moveItem(at: tmp, to: target)
                    }
                }
            }

        case "cacheAirlineLogo":
            if let code = root["code"] as? String {
                Task { [weak self] in
                    guard let self else { return }
                    if let cached = await self.logoCache.ensureCached(rawCode: code) {
                        self.sendToWeb(["type": "airlineLogoCached", "code": cached])
                    }
                }
            }

        case "fetchHkgFlights":
            guard let reqId = root["reqId"] as? String,
                  let date = root["date"] as? String,
                  !reqId.isEmpty, reqId.count <= 64 else { return }
            let isArrival = (root["arrival"] as? Bool) ?? false
            let timeoutMs = (root["timeoutMs"] as? NSNumber)?.intValue ?? 15000
            let task = Task { [weak self] in
                guard let self else { return }
                let res = await self.network.fetchHkgFlights(dateStr: date, isArrival: isArrival, timeoutMs: timeoutMs)
                await self.network.finishTask(reqId: reqId)
                guard !Task.isCancelled else { return }
                self.sendFetchResponse(type: "hkgFlightsResponse", reqId: reqId, result: res)
            }
            Task { await network.registerTask(reqId: reqId, task: task) }

        case "fetchAirLabsFlights":
            guard let reqId = root["reqId"] as? String,
                  let paramName = root["paramName"] as? String,
                  let airport = root["airport"] as? String,
                  let apiKey = root["apiKey"] as? String,
                  !reqId.isEmpty, reqId.count <= 64 else { return }
            let statusFilter = (root["status"] as? String) ?? ""
            let timeoutMs = (root["timeoutMs"] as? NSNumber)?.intValue ?? 25000
            let task = Task { [weak self] in
                guard let self else { return }
                let res = await self.network.fetchAirLabsFlights(
                    paramName: paramName,
                    airport: airport,
                    statusFilter: statusFilter,
                    apiKey: apiKey,
                    timeoutMs: timeoutMs
                )
                await self.network.finishTask(reqId: reqId)
                guard !Task.isCancelled else { return }
                self.sendFetchResponse(type: "airLabsResponse", reqId: reqId, result: res)
            }
            Task { await network.registerTask(reqId: reqId, task: task) }

        case "cancelNativeFetch":
            if let reqId = root["reqId"] as? String {
                Task { await network.cancelRequest(reqId: reqId) }
            }

        case "probeCloudflareIps":
            Task { [weak self] in
                guard let self else { return }
                let items = await self.network.probeCloudflareIps()
                let top = items.prefix(3).map { ["ip": $0.ip, "ms": $0.latencyMs] as [String: Any] }
                let recommended = items.prefix(2).map(\.ip).joined(separator: ", ")
                self.sendToWeb([
                    "type": "cloudflareProbeResult",
                    "ok": !top.isEmpty,
                    "recommended": recommended,
                    "items": top
                ])
            }

        case "checkForUpdates":
            let manual = (root["manual"] as? Bool) ?? true
            Task { [weak self] in
                await self?.runUpdateCheck(manual: manual)
            }

        case "startUpdateDownload":
            startUpdateDownload()

        case "cancelUpdateDownload":
            updateDownloadTask?.cancel()

        case "skipUpdateVersion":
            if let raw = root["version"] as? String {
                settings.skippedUpdateVersion = UpdateService.normalizeVersion(raw)
                settings.saveToDisk()
                syncAllChromeAndNotifyWeb()
            }

        case "openExternalUrl":
            if let raw = root["url"] as? String,
               let url = URL(string: raw),
               url.scheme?.lowercased() == "https",
               let host = url.host?.lowercased(),
               host == "github.com" || host.hasSuffix(".github.com") {
                NSWorkspace.shared.open(url)
            }

        default:
            break
        }
    }

    // MARK: - 设置保存、开机自启与更新流程

    private func applyAndSaveSettings(_ incoming: [String: Any]) {
        let prevMode = settings.displayMode
        let prevDirect = settings.directConnect
        let prevDock = settings.showInDock

        settings.mergeAndSave(incoming)

        if let autoStart = incoming["autoStart"] as? Bool {
            setAutoStart(autoStart)
        }

        if settings.directConnect != prevDirect {
            let dc = settings.directConnect
            Task { await network.reconfigure(directConnect: dc) }
        }

        if settings.showInDock != prevDock {
            applyActivationPolicy()
        }

        if settings.displayMode != prevMode {
            let nextMode = settings.displayMode
            settings.displayMode = prevMode
            windowController.setDisplayMode(nextMode, persist: false)
        } else if settings.displayMode == .sidebar {
            windowController.previewSidebarBounds(
                edge: settings.sidebarEdge,
                width: settings.sidebarWidth,
                height: settings.sidebarHeight
            )
        } else {
            windowController.applyWidgetBounds(
                x: settings.savedWindowX,
                y: settings.savedWindowY,
                width: settings.savedWindowWidth,
                height: settings.savedWindowHeight,
                persist: false
            )
            windowController.setWindowLayer(settings.windowLayer, persist: false)
        }

        windowController.setOpacity(settings.windowOpacity)
        settings.saveToDisk()
        syncAllChromeAndNotifyWeb()
    }

    private func runUpdateCheck(manual: Bool) async {
        guard !updateCheckInFlight else { return }
        updateCheckInFlight = true
        defer { updateCheckInFlight = false }

        let info = await UpdateService.checkForUpdate(repoOverride: settings.updateRepo)
        latestUpdateInfo = info

        if info.hasUpdate {
            menuBar.updateCheckUpdateTitle("发现新版本 v\(info.latestVersion)（点击更新）")
        } else {
            menuBar.updateCheckUpdateTitle("检查软件更新 (v\(info.currentVersion))")
        }

        let isSkipped = !manual &&
            info.hasUpdate &&
            info.latestVersion.caseInsensitiveCompare(settings.skippedUpdateVersion) == .orderedSame
        let shouldPopup = info.hasUpdate && (manual || !isSkipped)

        if shouldPopup && !windowController.window.isVisible {
            windowController.showAndFocusForInteraction()
        }

        sendToWeb([
            "type": "updateCheckResult",
            "manual": manual,
            "ok": info.errorMessage.isEmpty,
            "currentVersion": info.currentVersion,
            "latestVersion": info.latestVersion,
            "hasUpdate": info.hasUpdate,
            "shouldPopup": shouldPopup,
            "releaseName": info.releaseName,
            "releaseNotes": info.releaseNotes,
            "publishedAt": info.publishedAt,
            "releaseUrl": info.releaseUrl,
            "downloadUrl": info.downloadUrl,
            "assetName": info.assetName,
            "assetSize": info.assetSize,
            "hasSha256": !info.expectedSha256.isEmpty,
            "noReleaseYet": info.noReleaseYet,
            "error": info.errorMessage
        ])
    }

    private func startUpdateDownload() {
        guard let info = latestUpdateInfo, info.hasUpdate else {
            sendUpdateProgress(stage: "error", percent: 0, downloaded: 0, total: 0, speed: 0,
                               message: "未找到待下载的更新版本，请先重新检查更新。", error: "未找到待下载的更新版本，请先重新检查更新。")
            return
        }

        updateDownloadTask?.cancel()
        let updatesDir = paths.updatesDir

        updateDownloadTask = Task { [weak self] in
            guard let self else { return }
            do {
                let dmgURL = try await UpdateService.downloadInstaller(info: info, updatesDir: updatesDir) { prog in
                    Task { @MainActor [weak self] in
                        self?.sendUpdateProgress(
                            stage: prog.stage,
                            percent: prog.percent,
                            downloaded: prog.downloadedBytes,
                            total: prog.totalBytes,
                            speed: prog.speedBytesPerSec,
                            message: prog.message
                        )
                    }
                }
                guard !Task.isCancelled else { return }
                self.sendUpdateProgress(
                    stage: "ready",
                    percent: 100,
                    downloaded: info.assetSize,
                    total: info.assetSize,
                    speed: 0,
                    message: "已打开 DMG 镜像，请将「机场航班大屏」拖入 Applications 覆盖即可无损升级（可随时关闭此窗）",
                    done: false
                )
                NSWorkspace.shared.open(dmgURL)
            } catch is CancellationError {
                self.sendUpdateProgress(
                    stage: "cancelled", percent: 0, downloaded: 0, total: 0, speed: 0,
                    message: "已取消本次下载", cancelled: true
                )
            } catch {
                let msg = error.localizedDescription
                self.sendUpdateProgress(
                    stage: "error", percent: 0, downloaded: 0, total: 0, speed: 0,
                    message: msg, error: msg
                )
            }
        }
    }

    private func sendUpdateProgress(
        stage: String,
        percent: Int,
        downloaded: Int64,
        total: Int64,
        speed: Double,
        message: String,
        done: Bool = false,
        cancelled: Bool = false,
        error: String = ""
    ) {
        sendToWeb([
            "type": "updateDownloadProgress",
            "stage": stage,
            "percent": percent,
            "downloadedBytes": downloaded,
            "totalBytes": total,
            "speedBytesPerSec": round(speed),
            "message": message,
            "done": done,
            "cancelled": cancelled,
            "error": error
        ])
    }

    private func sendFetchResponse(type: String, reqId: String, result: NativeFetchResult) {
        sendToWeb([
            "type": type,
            "reqId": reqId,
            "ok": result.ok,
            "status": result.status,
            "body": result.body,
            "error": result.error,
            "timedOut": result.timedOut
        ])
    }

    private func syncAllChromeAndNotifyWeb() {
        let autoStart = isAutoStartEnabled()
        menuBar?.syncState(
            displayMode: settings.displayMode,
            sidebarOpen: windowController.sidebarOpen,
            sidebarEdge: settings.sidebarEdge,
            windowLayer: settings.windowLayer,
            locked: settings.lockPosition,
            fullscreen: windowController.isFullscreen,
            autoStart: autoStart
        )
        let stateDict = windowController.buildWindowStateDict(autoStart: autoStart)
        sendToWeb(["type": "windowState", "state": stateDict])
    }

    private func sendToWeb(_ dict: [String: Any]) {
        guard let webView, let json = serializeJSON(dict) else { return }
        let js = "window.__fidsDeliverHostMessage && window.__fidsDeliverHostMessage(\(json));"
        webView.evaluateJavaScript(js, completionHandler: nil)
    }

    private func serializeJSON(_ object: Any) -> String? {
        guard let data = try? JSONSerialization.data(withJSONObject: object, options: []) else { return nil }
        return String(data: data, encoding: .utf8)
    }

    private func applyActivationPolicy() {
        let policy: NSApplication.ActivationPolicy = settings.showInDock ? .regular : .accessory
        NSApp.setActivationPolicy(policy)
    }

    /// 注册标准编辑菜单，保证无边框 LSUIElement 应用内输入框支持 Cmd+C / Cmd+V / Cmd+X / Cmd+A
    private func setupStandardEditMenu() {
        let mainMenu = NSMenu()
        let appItem = NSMenuItem()
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "退出机场航班大屏", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appItem.submenu = appMenu
        mainMenu.addItem(appItem)

        let editItem = NSMenuItem()
        let editMenu = NSMenu(title: "编辑")
        editMenu.addItem(withTitle: "撤销", action: Selector(("undo:")), keyEquivalent: "z")
        editMenu.addItem(withTitle: "重做", action: Selector(("redo:")), keyEquivalent: "Z")
        editMenu.addItem(.separator())
        editMenu.addItem(withTitle: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "拷贝", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editItem.submenu = editMenu
        mainMenu.addItem(editItem)

        NSApp.mainMenu = mainMenu
    }

    private func isAutoStartEnabled() -> Bool {
        SMAppService.mainApp.status == .enabled
    }

    private func setAutoStart(_ enabled: Bool) {
        do {
            if enabled {
                if SMAppService.mainApp.status != .enabled {
                    try SMAppService.mainApp.register()
                }
            } else {
                if SMAppService.mainApp.status == .enabled {
                    try SMAppService.mainApp.unregister()
                }
            }
        } catch {
            Self.logger.error("SMAppService login item error: \(error.localizedDescription, privacy: .public)")
        }
    }

    private func toggleAutoStart() {
        setAutoStart(!isAutoStartEnabled())
        settings.rawDict["autoStart"] = isAutoStartEnabled()
        settings.saveToDisk()
        syncAllChromeAndNotifyWeb()
    }
}
