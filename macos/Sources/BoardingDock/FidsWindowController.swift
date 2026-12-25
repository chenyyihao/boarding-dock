import AppKit
import Foundation
import WebKit

/// 允许无边框窗口正常获取键盘焦点（支持输入 API Key、快捷键与 Cmd+V 粘贴）
final class FidsWindow: NSWindow {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { true }
}

/// macOS 桌面小组件与屏幕边缘流体弹簧侧边栏窗口控制器：
/// - 小组件模式：16pt 苹果原生连续圆角 + 1px 玻璃高光描边 + 可贴附 macOS 桌面壁纸层（类 Sonoma 原生桌面小组件）
/// - 侧边栏模式：60/120Hz ProMotion 匹配刷新率的 Apple WWDC 2018 流体交互弹簧，支持中途可打断反向与减少动态降级
/// - 支持无边框拖移、8 方向无级缩放、全屏模式切换与多屏幕安全边界限制
@MainActor
final class FidsWindowController: NSObject, NSWindowDelegate {
    private static let minWidth: CGFloat = 520
    private static let minHeight: CGFloat = 280
    private static let sidebarMargin: CGFloat = 12
    private static let widgetCornerRadius: CGFloat = 16

    let window: FidsWindow
    let webView: WKWebView

    private let settings: SettingsStore
    private let onStateChanged: @MainActor () -> Void
    private let onSidebarMotion: @MainActor (_ phase: String, _ edge: String) -> Void

    private(set) var isFullscreen = false
    private(set) var sidebarOpen = true
    var settingsOpen = false
    var updateModalOpen = false

    private var widgetFrameTopLeft: CGRect
    private var boundsSaveWorkItem: DispatchWorkItem?
    private var lastSidebarOpenedTime: CFAbsoluteTime = 0
    private var lastDeactivateCloseTime: CFAbsoluteTime = 0

    // 8 方向无边框拖拽缩放状态
    private var isResizing = false
    private var resizeLocalMonitor: Any?
    private var resizeGlobalMonitor: Any?

    // Apple 流体弹簧动画状态
    private var springTimer: Timer?
    private var springAnimating = false
    private var springOpening = false
    private var springX: Double = 0
    private var springV: Double = 0
    private var springTargetX: Double = 0
    private var springY: Double = 0
    private var springW: Double = 760
    private var springH: Double = 600
    private var springResponse: Double = 0.34
    private var springDamping: Double = 0.85
    private var springReducedFade = false
    private var springOp: Double = 1.0
    private var springTargetOp: Double = 1.0
    private var springStartTime: CFAbsoluteTime = 0
    private var springLastTick: CFAbsoluteTime = 0

    init(
        settings: SettingsStore,
        webView: WKWebView,
        onStateChanged: @escaping @MainActor () -> Void,
        onSidebarMotion: @escaping @MainActor (_ phase: String, _ edge: String) -> Void
    ) {
        self.settings = settings
        self.webView = webView
        self.onStateChanged = onStateChanged
        self.onSidebarMotion = onSidebarMotion
        self.widgetFrameTopLeft = Self.computeInitialWidgetTopLeftRect(settings: settings)

        let initialCocoa = Self.topLeftToCocoa(widgetFrameTopLeft)
        let win = FidsWindow(
            contentRect: initialCocoa,
            styleMask: [.borderless, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        win.isOpaque = false
        win.backgroundColor = .clear
        win.hasShadow = true
        win.isMovable = false
        win.isMovableByWindowBackground = false
        win.minSize = NSSize(width: Self.minWidth, height: Self.minHeight)
        win.alphaValue = CGFloat(settings.windowOpacity)
        win.title = "机场航班桌面小组件"

        let container = NSView(frame: NSRect(origin: .zero, size: initialCocoa.size))
        container.wantsLayer = true
        container.layer?.backgroundColor = NSColor(red: 5.0 / 255.0, green: 7.0 / 255.0, blue: 14.0 / 255.0, alpha: 1.0).cgColor
        container.layer?.cornerRadius = Self.widgetCornerRadius
        container.layer?.cornerCurve = .continuous
        container.layer?.masksToBounds = true
        container.layer?.borderWidth = 1.0
        container.layer?.borderColor = NSColor(white: 1.0, alpha: 0.14).cgColor

        webView.frame = container.bounds
        webView.autoresizingMask = [.width, .height]
        webView.setValue(false, forKey: "drawsBackground")
        container.addSubview(webView)
        win.contentView = container

        self.window = win
        super.init()
        win.delegate = self

        applyWindowPresentation()
    }

    func showInitial() {
        if settings.displayMode == .sidebar {
            openSidebar(animate: true)
        } else {
            window.setFrame(Self.topLeftToCocoa(widgetFrameTopLeft), display: true)
            applyWindowPresentation()
            if settings.windowLayer == .bottom {
                window.orderBack(nil)
            } else {
                window.makeKeyAndOrderFront(nil)
            }
        }
        onStateChanged()
    }

    func showAndFocusForInteraction() {
        if settings.displayMode == .sidebar {
            openSidebar(animate: true)
            return
        }
        NSApp.activate(ignoringOtherApps: true)
        if settings.windowLayer == .bottom {
            // 临时显示并聚焦以响应用户点击/设置操作，仍保留桌面层级秩序
            window.orderFront(nil)
            window.makeKey()
        } else {
            window.makeKeyAndOrderFront(nil)
        }
    }

    func hideToMenuBar() {
        if isFullscreen { setFullscreen(false) }
        if settings.displayMode == .sidebar {
            lastDeactivateCloseTime = CFAbsoluteTimeGetCurrent()
            closeSidebar(animate: true)
        } else {
            window.orderOut(nil)
        }
    }

    func applyWindowPresentation() {
        guard let layer = window.contentView?.layer else { return }
        layer.cornerRadius = isFullscreen ? 0 : Self.widgetCornerRadius
        layer.borderWidth = isFullscreen ? 0 : 1.0

        if !springAnimating {
            window.alphaValue = CGFloat(settings.windowOpacity)
        }

        if isFullscreen {
            window.level = .floating
            window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
            return
        }

        if settings.displayMode == .sidebar {
            window.level = .floating
            window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
            return
        }

        switch settings.windowLayer {
        case .bottom:
            // 贴附 macOS 桌面壁纸层（位于桌面图标之上、所有普通应用之下，跨 Space 常驻且调度中心不散开）
            let desktopLevel = Int(CGWindowLevelForKey(.desktopIconWindow)) + 1
            window.level = NSWindow.Level(rawValue: desktopLevel)
            window.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle]
        case .normal:
            window.level = .normal
            window.collectionBehavior = [.managed]
        case .topmost:
            window.level = .floating
            window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        }
    }

    func setDisplayMode(_ mode: DisplayMode, persist: Bool) {
        if settings.displayMode == mode {
            if mode == .sidebar && !sidebarOpen { openSidebar(animate: true) }
            return
        }
        if isFullscreen { setFullscreen(false) }

        if settings.displayMode == .widget && window.isVisible {
            widgetFrameTopLeft = Self.cocoaToTopLeft(window.frame)
        }

        settings.displayMode = mode
        if mode == .sidebar {
            applyWindowPresentation()
            openSidebar(animate: true)
        } else {
            stopSpring()
            sidebarOpen = true
            let clamped = Self.clampTopLeftRect(widgetFrameTopLeft)
            widgetFrameTopLeft = clamped
            window.setFrame(Self.topLeftToCocoa(clamped), display: true)
            applyWindowPresentation()
            if settings.windowLayer == .bottom {
                window.orderFront(nil)
            } else {
                window.makeKeyAndOrderFront(nil)
            }
        }

        if persist { persistGeometry() }
        onStateChanged()
    }

    func setWindowLayer(_ layer: WindowLayer, persist: Bool) {
        settings.windowLayer = layer
        applyWindowPresentation()
        if settings.displayMode == .widget && !isFullscreen {
            if layer == .bottom {
                window.orderBack(nil)
            } else {
                window.orderFront(nil)
            }
        }
        if persist { settings.saveToDisk() }
        onStateChanged()
    }

    func setSidebarEdge(_ edge: SidebarEdge, persist: Bool) {
        guard settings.sidebarEdge != edge else { return }
        settings.sidebarEdge = edge
        if persist { settings.saveToDisk() }
        if settings.displayMode == .sidebar && sidebarOpen && !isFullscreen {
            stopSpring()
            openSidebar(animate: true)
        } else {
            onStateChanged()
        }
    }

    func setOpacity(_ value: Double) {
        settings.windowOpacity = min(1.0, max(0.45, value))
        if !springAnimating {
            window.alphaValue = CGFloat(settings.windowOpacity)
        }
    }

    func applyWidgetBounds(x: Double?, y: Double?, width: Double?, height: Double?, persist: Bool) {
        guard settings.displayMode == .widget else { return }
        let next = CGRect(
            x: x ?? Double(widgetFrameTopLeft.origin.x),
            y: y ?? Double(widgetFrameTopLeft.origin.y),
            width: max(Double(Self.minWidth), width ?? Double(widgetFrameTopLeft.width)),
            height: max(Double(Self.minHeight), height ?? Double(widgetFrameTopLeft.height))
        )
        let clamped = Self.clampTopLeftRect(next)
        widgetFrameTopLeft = clamped
        if isFullscreen { setFullscreen(false) }
        window.setFrame(Self.topLeftToCocoa(clamped), display: true)
        if persist { persistGeometry() }
        onStateChanged()
    }

    func previewSidebarBounds(edge: SidebarEdge?, width: Double?, height: Double?) {
        guard settings.displayMode == .sidebar else { return }
        if let edge { settings.sidebarEdge = edge }
        if let width { settings.sidebarWidth = max(Double(Self.minWidth), width) }
        if let height { settings.sidebarHeight = height <= 0 ? 0 : max(Double(Self.minHeight), height) }
        guard !isFullscreen else { return }
        stopSpring()
        sidebarOpen = true
        let openCocoa = computeSidebarOpenCocoaFrame()
        window.setFrame(openCocoa, display: true)
        window.alphaValue = CGFloat(settings.windowOpacity)
        window.makeKeyAndOrderFront(nil)
        onStateChanged()
    }

    func resetBounds() {
        if isFullscreen { setFullscreen(false) }
        if settings.displayMode == .sidebar {
            settings.sidebarWidth = 760
            settings.sidebarHeight = 0
            stopSpring()
            window.setFrame(computeSidebarOpenCocoaFrame(), display: true)
            persistGeometry()
            onStateChanged()
            return
        }
        let vf = activeVisibleFrame()
        let w = min(960.0, max(Double(Self.minWidth), Double(vf.width) - 64.0))
        let h = min(520.0, max(Double(Self.minHeight), Double(vf.height) - 64.0))
        let topLeftOrigin = Self.cocoaToTopLeft(CGRect(
            x: vf.maxX - CGFloat(w) - 28,
            y: vf.maxY - CGFloat(h) - 28,
            width: CGFloat(w),
            height: CGFloat(h)
        ))
        widgetFrameTopLeft = topLeftOrigin
        window.setFrame(Self.topLeftToCocoa(topLeftOrigin), display: true)
        persistGeometry()
        onStateChanged()
    }

    func toggleFullscreen() {
        setFullscreen(!isFullscreen)
    }

    func setFullscreen(_ full: Bool) {
        guard isFullscreen != full else { return }
        if full && settings.displayMode == .widget && window.isVisible {
            widgetFrameTopLeft = Self.cocoaToTopLeft(window.frame)
        }
        isFullscreen = full
        stopSpring()
        applyWindowPresentation()

        if full {
            NSApp.presentationOptions = [.autoHideMenuBar, .autoHideDock]
            window.setFrame(activeFullFrame(), display: true)
            window.alphaValue = CGFloat(settings.windowOpacity)
            NSApp.activate(ignoringOtherApps: true)
            window.makeKeyAndOrderFront(nil)
        } else {
            NSApp.presentationOptions = []
            if settings.displayMode == .sidebar {
                sidebarOpen = true
                window.setFrame(computeSidebarOpenCocoaFrame(), display: true)
                window.makeKeyAndOrderFront(nil)
            } else {
                window.setFrame(Self.topLeftToCocoa(Self.clampTopLeftRect(widgetFrameTopLeft)), display: true)
                if settings.windowLayer == .bottom {
                    window.orderFront(nil)
                } else {
                    window.makeKeyAndOrderFront(nil)
                }
            }
        }
        onStateChanged()
    }

    // MARK: - 无边框拖移与 8 方向无级缩放

    func beginWindowDrag() {
        guard !isFullscreen, !settings.lockPosition, settings.displayMode == .widget else { return }
        guard let event = NSApp.currentEvent else { return }
        window.performDrag(with: event)
        widgetFrameTopLeft = Self.cocoaToTopLeft(window.frame)
        scheduleBoundsSave()
    }

    func beginWindowResize(edge: String) {
        guard !isFullscreen else { return }
        if settings.displayMode == .widget && settings.lockPosition { return }
        if settings.displayMode == .sidebar {
            if settings.sidebarEdge == .left && edge.contains("w") { return }
            if settings.sidebarEdge == .right && edge.contains("e") { return }
        }
        endWindowResize()

        let startMouse = NSEvent.mouseLocation
        let startFrame = window.frame
        let vf = activeVisibleFrame()
        isResizing = true

        resizeLocalMonitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDragged, .leftMouseUp]) { [weak self] event in
            guard let self else { return event }
            if event.type == .leftMouseUp {
                self.endWindowResize()
                return event
            }
            let cur = NSEvent.mouseLocation
            let dx = cur.x - startMouse.x
            let dy = cur.y - startMouse.y
            var next = startFrame

            if edge.contains("e") {
                next.size.width = max(Self.minWidth, startFrame.width + dx)
            }
            if edge.contains("w") {
                let newW = max(Self.minWidth, startFrame.width - dx)
                next.origin.x = startFrame.maxX - newW
                next.size.width = newW
            }
            // AppKit 中 Y 向上增大：拖北边（n）增高，拖南边（s）改 origin.y
            if edge.contains("n") {
                next.size.height = max(Self.minHeight, startFrame.height + dy)
            }
            if edge.contains("s") {
                let newH = max(Self.minHeight, startFrame.height - dy)
                next.origin.y = startFrame.maxY - newH
                next.size.height = newH
            }

            if self.settings.displayMode == .sidebar {
                let maxW = max(Self.minWidth, vf.width - Self.sidebarMargin * 2)
                let maxH = max(Self.minHeight, vf.height - Self.sidebarMargin * 2)
                next.size.width = min(next.size.width, maxW)
                next.size.height = min(next.size.height, maxH)
                next.origin.x = self.settings.sidebarEdge == .right
                    ? vf.maxX - next.size.width - Self.sidebarMargin
                    : vf.minX + Self.sidebarMargin
                next.origin.y = max(vf.minY + Self.sidebarMargin, min(next.origin.y, vf.maxY - Self.sidebarMargin - next.size.height))
                self.settings.sidebarWidth = Double(next.size.width)
                self.settings.sidebarHeight = abs(next.size.height - maxH) <= 10 ? 0 : Double(next.size.height)
            } else {
                self.widgetFrameTopLeft = Self.cocoaToTopLeft(next)
            }

            self.window.setFrame(next, display: true)
            return nil
        }

        resizeGlobalMonitor = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseUp]) { [weak self] _ in
            Task { @MainActor in self?.endWindowResize() }
        }
    }

    private func endWindowResize() {
        if let m = resizeLocalMonitor { NSEvent.removeMonitor(m); resizeLocalMonitor = nil }
        if let m = resizeGlobalMonitor { NSEvent.removeMonitor(m); resizeGlobalMonitor = nil }
        if isResizing {
            isResizing = false
            scheduleBoundsSave()
        }
    }

    // MARK: - Apple WWDC 2018 流体交互弹簧侧边栏

    func toggleSidebar() {
        guard settings.displayMode == .sidebar else { return }
        if springAnimating {
            if springOpening { closeSidebar(animate: true) } else { openSidebar(animate: true) }
            return
        }
        if sidebarOpen && window.isVisible {
            closeSidebar(animate: true)
        } else {
            if CFAbsoluteTimeGetCurrent() - lastDeactivateCloseTime < 0.25 { return }
            openSidebar(animate: true)
        }
    }

    func openSidebar(animate: Bool) {
        guard settings.displayMode == .sidebar else { return }
        if isFullscreen { setFullscreen(false) }

        let openFrame = computeSidebarOpenCocoaFrame()
        let closedX = computeSidebarClosedCocoaX(openFrame: openFrame)
        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let useSlide = animate && !reduceMotion

        sidebarOpen = true
        lastSidebarOpenedTime = CFAbsoluteTimeGetCurrent()
        applyWindowPresentation()

        if !animate {
            stopSpring()
            window.setFrame(openFrame, display: true)
            window.alphaValue = CGFloat(settings.windowOpacity)
            NSApp.activate(ignoringOtherApps: true)
            window.makeKeyAndOrderFront(nil)
            onSidebarMotion("settled", settings.sidebarEdge.rawValue)
            onStateChanged()
            return
        }

        let wasRunning = springAnimating && window.isVisible
        springOpening = true
        springY = Double(openFrame.origin.y)
        springW = Double(openFrame.width)
        springH = Double(openFrame.height)
        springReducedFade = !useSlide
        springResponse = useSlide ? 0.34 : 0.14
        springDamping = useSlide ? 0.85 : 1.0
        springTargetX = Double(openFrame.origin.x)
        springTargetOp = settings.windowOpacity

        if !wasRunning {
            springX = useSlide ? Double(closedX) : Double(openFrame.origin.x)
            springV = 0
            springOp = useSlide ? settings.windowOpacity : 0.0
            window.setFrame(
                NSRect(x: springX, y: springY, width: springW, height: springH),
                display: true
            )
            window.alphaValue = CGFloat(springOp)
        }

        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
        startSpringLoop()
        onSidebarMotion("open", settings.sidebarEdge.rawValue)
        onStateChanged()
    }

    func closeSidebar(animate: Bool) {
        guard settings.displayMode == .sidebar, !isFullscreen else { return }
        sidebarOpen = false

        if !animate || !window.isVisible {
            stopSpring()
            window.orderOut(nil)
            window.alphaValue = CGFloat(settings.windowOpacity)
            onStateChanged()
            return
        }

        let curFrame = window.frame
        let closedX = computeSidebarClosedCocoaX(openFrame: curFrame)
        let useSlide = !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion

        let wasRunning = springAnimating
        springOpening = false
        springY = Double(curFrame.origin.y)
        springW = Double(curFrame.width)
        springH = Double(curFrame.height)
        springReducedFade = !useSlide
        springResponse = useSlide ? 0.24 : 0.11
        springDamping = 1.0
        springTargetX = useSlide ? Double(closedX) : Double(curFrame.origin.x)
        springTargetOp = 0.0

        if !wasRunning {
            springX = Double(curFrame.origin.x)
            springV = 0
            springOp = Double(window.alphaValue)
        }

        onSidebarMotion("close", settings.sidebarEdge.rawValue)
        startSpringLoop()
        onStateChanged()
    }

    private func startSpringLoop() {
        springAnimating = true
        springStartTime = CFAbsoluteTimeGetCurrent()
        springLastTick = springStartTime
        if springTimer != nil { return }

        let fps = Double(max(60, activeScreen()?.maximumFramesPerSecond ?? 60))
        let timer = Timer(timeInterval: 1.0 / fps, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.stepSpring() }
        }
        RunLoop.main.add(timer, forMode: .common)
        springTimer = timer
    }

    private func stepSpring() {
        guard springAnimating else {
            stopSpring()
            return
        }
        let now = CFAbsoluteTimeGetCurrent()
        let dt = min(0.032, max(0.001, now - springLastTick))
        springLastTick = now
        let elapsed = now - springStartTime
        var settled = false

        if springReducedFade {
            let rate = dt / max(0.06, springResponse)
            springOp += (springTargetOp - springOp) * min(1.0, rate * 3.2)
            settled = abs(springTargetOp - springOp) < 0.015 || elapsed > 0.45
            if settled { springOp = springTargetOp }
            window.alphaValue = CGFloat(min(1.0, max(0.0, springOp)))
        } else {
            let subSteps = 4
            let subDt = dt / Double(subSteps)
            let omega = (2.0 * Double.pi) / max(0.08, springResponse)
            let omegaSq = omega * omega
            let twoZetaOmega = 2.0 * springDamping * omega
            for _ in 0..<subSteps {
                let accel = -omegaSq * (springX - springTargetX) - twoZetaOmega * springV
                springV += accel * subDt
                springX += springV * subDt
            }
            settled = (abs(springX - springTargetX) < 0.6 && abs(springV) < 12.0) || elapsed > 1.25
            if settled {
                springX = springTargetX
                springV = 0
            }
            window.setFrameOrigin(NSPoint(x: round(springX), y: round(springY)))
        }

        if settled {
            let opening = springOpening
            stopSpring()
            if !opening {
                window.orderOut(nil)
                window.alphaValue = CGFloat(settings.windowOpacity)
            }
        }
    }

    func stopSpring() {
        springTimer?.invalidate()
        springTimer = nil
        springAnimating = false
        springV = 0
    }

    // MARK: - NSWindowDelegate

    func windowDidResignKey(_ notification: Notification) {
        guard settings.displayMode == .sidebar, !isFullscreen, sidebarOpen, settings.sidebarAutoHide else { return }
        guard !settingsOpen, !updateModalOpen, !isResizing else { return }
        if CFAbsoluteTimeGetCurrent() - lastSidebarOpenedTime < 0.32 { return }
        lastDeactivateCloseTime = CFAbsoluteTimeGetCurrent()
        closeSidebar(animate: true)
    }

    func windowDidMove(_ notification: Notification) {
        guard !isFullscreen, !springAnimating, settings.displayMode == .widget else { return }
        widgetFrameTopLeft = Self.cocoaToTopLeft(window.frame)
        scheduleBoundsSave()
    }

    // MARK: - Geometry & WindowState JSON

    func persistGeometry() {
        guard !isFullscreen else { return }
        settings.savedWindowX = Double(widgetFrameTopLeft.origin.x)
        settings.savedWindowY = Double(widgetFrameTopLeft.origin.y)
        settings.savedWindowWidth = Double(widgetFrameTopLeft.width)
        settings.savedWindowHeight = Double(widgetFrameTopLeft.height)
        settings.saveToDisk()
    }

    func buildWindowStateDict(autoStart: Bool) -> [String: Any] {
        let rect = (isFullscreen || settings.displayMode == .sidebar)
            ? widgetFrameTopLeft
            : Self.cocoaToTopLeft(window.frame)
        let vf = activeVisibleFrame()
        return [
            "x": Int(round(rect.origin.x)),
            "y": Int(round(rect.origin.y)),
            "width": Int(round(rect.width)),
            "height": Int(round(rect.height)),
            "screenWidth": Int(round(vf.width)),
            "screenHeight": Int(round(vf.height)),
            "opacity": (settings.windowOpacity * 100).rounded() / 100,
            "layer": settings.windowLayer.rawValue,
            "locked": settings.lockPosition,
            "fullscreen": isFullscreen,
            "showInTaskbar": settings.showInDock,
            "autoStart": autoStart,
            "displayMode": settings.displayMode.rawValue,
            "sidebarEdge": settings.sidebarEdge.rawValue,
            "sidebarWidth": Int(round(settings.sidebarWidth)),
            "sidebarHeight": Int(round(settings.sidebarHeight)),
            "sidebarAutoHide": settings.sidebarAutoHide,
            "sidebarShowEdgeHandle": settings.sidebarShowEdgeHandle,
            "sidebarButtonX": -1,
            "sidebarButtonCurrentX": 0,
            "sidebarButtonMaxX": 1400,
            "sidebarButtonLocked": false,
            "sidebarOpen": sidebarOpen,
            "dataDir": settings.paths.dataDir.path,
            "appVersion": UpdateService.currentVersion(),
            "autoCheckUpdates": settings.autoCheckUpdates,
            "skippedUpdateVersion": settings.skippedUpdateVersion,
            "updateRepo": settings.updateRepo,
            "platform": "macos"
        ]
    }

    private func scheduleBoundsSave() {
        boundsSaveWorkItem?.cancel()
        let item = DispatchWorkItem { [weak self] in
            Task { @MainActor in
                self?.persistGeometry()
                self?.onStateChanged()
            }
        }
        boundsSaveWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.35, execute: item)
    }

    private func activeScreen() -> NSScreen? {
        window.screen ?? NSScreen.main ?? NSScreen.screens.first
    }

    private func activeVisibleFrame() -> NSRect {
        activeScreen()?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 875)
    }

    private func activeFullFrame() -> NSRect {
        activeScreen()?.frame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
    }

    private func computeSidebarOpenCocoaFrame() -> NSRect {
        let vf = activeVisibleFrame()
        let maxW = max(Self.minWidth, vf.width - Self.sidebarMargin * 2)
        let maxH = max(Self.minHeight, vf.height - Self.sidebarMargin * 2)
        let w = min(max(CGFloat(settings.sidebarWidth), Self.minWidth), maxW)
        let h = settings.sidebarHeight > 0
            ? min(max(CGFloat(settings.sidebarHeight), Self.minHeight), maxH)
            : maxH
        let x = settings.sidebarEdge == .right
            ? vf.maxX - w - Self.sidebarMargin
            : vf.minX + Self.sidebarMargin
        let y = vf.maxY - Self.sidebarMargin - h
        return NSRect(x: round(x), y: round(y), width: round(w), height: round(h))
    }

    private func computeSidebarClosedCocoaX(openFrame: NSRect) -> CGFloat {
        let vf = activeVisibleFrame()
        return settings.sidebarEdge == .right ? vf.maxX + 2 : vf.minX - openFrame.width - 2
    }

    private static func primaryScreenHeight() -> CGFloat {
        (NSScreen.screens.first?.frame.height) ?? 900
    }

    private static func topLeftToCocoa(_ r: CGRect) -> NSRect {
        let pH = primaryScreenHeight()
        return NSRect(x: r.origin.x, y: pH - r.origin.y - r.height, width: r.width, height: r.height)
    }

    private static func cocoaToTopLeft(_ r: NSRect) -> CGRect {
        let pH = primaryScreenHeight()
        return CGRect(x: r.origin.x, y: pH - r.origin.y - r.height, width: r.width, height: r.height)
    }

    private static func computeInitialWidgetTopLeftRect(settings: SettingsStore) -> CGRect {
        let screen = NSScreen.main ?? NSScreen.screens.first
        let vf = screen?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 875)
        let defW = min(960.0, max(Double(minWidth), Double(vf.width) - 64.0))
        let defH = min(520.0, max(Double(minHeight), Double(vf.height) - 64.0))
        let defaultCocoa = NSRect(x: vf.maxX - CGFloat(defW) - 28, y: vf.maxY - CGFloat(defH) - 28, width: CGFloat(defW), height: CGFloat(defH))
        let defaultTL = cocoaToTopLeft(defaultCocoa)

        let w = max(Double(minWidth), settings.savedWindowWidth > 0 ? settings.savedWindowWidth : defW)
        let h = max(Double(minHeight), settings.savedWindowHeight > 0 ? settings.savedWindowHeight : defH)
        let x = settings.savedWindowX ?? Double(defaultTL.origin.x)
        let y = settings.savedWindowY ?? Double(defaultTL.origin.y)
        return clampTopLeftRect(CGRect(x: x, y: y, width: w, height: h))
    }

    private static func clampTopLeftRect(_ rect: CGRect) -> CGRect {
        let screens = NSScreen.screens
        guard !screens.isEmpty else { return rect }
        let cocoa = topLeftToCocoa(rect)
        let target = screens.first { $0.frame.intersects(cocoa) } ?? NSScreen.main ?? screens[0]
        let vfTL = cocoaToTopLeft(target.visibleFrame)
        let w = min(max(rect.width, minWidth), max(minWidth, vfTL.width))
        let h = min(max(rect.height, minHeight), max(minHeight, vfTL.height))
        let minX = vfTL.minX - w + 160
        let maxX = vfTL.maxX - 160
        let minY = vfTL.minY
        let maxY = max(minY, vfTL.maxY - 80)
        let x = min(max(rect.origin.x, min(minX, vfTL.minX)), max(maxX, vfTL.minX))
        let y = min(max(rect.origin.y, minY), maxY)
        return CGRect(x: round(x), y: round(y), width: round(w), height: round(h))
    }
}
