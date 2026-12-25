import AppKit
import Foundation

struct MenuBarActions {
    let onPrimaryClick: @MainActor () -> Void
    let onOpenSettings: @MainActor () -> Void
    let onSetDisplayMode: @MainActor (DisplayMode) -> Void
    let onSetWindowLayer: @MainActor (WindowLayer) -> Void
    let onSetSidebarEdge: @MainActor (SidebarEdge) -> Void
    let onToggleView: @MainActor () -> Void
    let onRefresh: @MainActor () -> Void
    let onToggleLock: @MainActor () -> Void
    let onToggleFullscreen: @MainActor () -> Void
    let onResetBounds: @MainActor () -> Void
    let onOpenDataFolder: @MainActor () -> Void
    let onToggleAutoStart: @MainActor () -> Void
    let onCheckUpdates: @MainActor () -> Void
    let onQuit: @MainActor () -> Void
}

/// macOS 顶部菜单栏航班按钮与原生右键菜单控制器：
/// - 左键单击：小组件模式聚焦/显示，侧边栏模式丝滑展开/收起
/// - 右键单击：弹出原生 macOS 菜单，随时切模式、切桌面层级、查更新或退出
@MainActor
final class MenuBarController: NSObject {
    private let statusItem: NSStatusItem
    private let actions: MenuBarActions
    private let menu = NSMenu()

    private let primaryItem = NSMenuItem(title: "显示 / 聚焦航班小组件", action: #selector(handlePrimary), keyEquivalent: "")
    private let modeWidgetItem = NSMenuItem(title: "桌面小组件模式", action: #selector(handleModeWidget), keyEquivalent: "")
    private let modeSidebarItem = NSMenuItem(title: "屏幕边缘弹出侧边栏模式", action: #selector(handleModeSidebar), keyEquivalent: "")
    private let edgeLeftItem = NSMenuItem(title: "从屏幕左侧弹出", action: #selector(handleEdgeLeft), keyEquivalent: "")
    private let edgeRightItem = NSMenuItem(title: "从屏幕右侧弹出", action: #selector(handleEdgeRight), keyEquivalent: "")
    private let layerBottomItem = NSMenuItem(title: "贴附桌面底层（类原生小组件）", action: #selector(handleLayerBottom), keyEquivalent: "")
    private let layerNormalItem = NSMenuItem(title: "普通浮动窗口", action: #selector(handleLayerNormal), keyEquivalent: "")
    private let layerTopItem = NSMenuItem(title: "始终置顶显示", action: #selector(handleLayerTop), keyEquivalent: "")
    private let lockItem = NSMenuItem(title: "锁定位置与大小", action: #selector(handleToggleLock), keyEquivalent: "")
    private let fullscreenItem = NSMenuItem(title: "全屏大屏模式", action: #selector(handleFullscreen), keyEquivalent: "")
    private let autoStartItem = NSMenuItem(title: "登录 Mac 时自动启动", action: #selector(handleAutoStart), keyEquivalent: "")
    private let checkUpdateItem = NSMenuItem(title: "检查软件更新", action: #selector(handleCheckUpdate), keyEquivalent: "")

    private var airportCode = "HKG"
    private var viewMode = "dep"

    init(actions: MenuBarActions) {
        self.actions = actions
        self.statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        super.init()

        setupButton()
        buildMenu()
    }

    var isVisible: Bool {
        get { statusItem.isVisible }
        set { statusItem.isVisible = newValue }
    }

    func updateBadge(code: String, view: String) {
        if !code.isEmpty { airportCode = code.uppercased() }
        viewMode = view == "arr" ? "arr" : "dep"
        refreshButtonAppearance()
    }

    func updateCheckUpdateTitle(_ title: String) {
        checkUpdateItem.title = title
    }

    func syncState(
        displayMode: DisplayMode,
        sidebarOpen: Bool,
        sidebarEdge: SidebarEdge,
        windowLayer: WindowLayer,
        locked: Bool,
        fullscreen: Bool,
        autoStart: Bool
    ) {
        primaryItem.title = displayMode == .sidebar
            ? (sidebarOpen ? "收起航班侧边栏 (⌥W)" : "展开航班侧边栏 (⌥W)")
            : "显示 / 聚焦航班小组件 (⌥W)"
        modeWidgetItem.state = displayMode == .widget ? .on : .off
        modeSidebarItem.state = displayMode == .sidebar ? .on : .off
        edgeLeftItem.state = sidebarEdge == .left ? .on : .off
        edgeRightItem.state = sidebarEdge == .right ? .on : .off
        layerBottomItem.state = windowLayer == .bottom ? .on : .off
        layerNormalItem.state = windowLayer == .normal ? .on : .off
        layerTopItem.state = windowLayer == .topmost ? .on : .off
        lockItem.state = locked ? .on : .off
        lockItem.isEnabled = displayMode == .widget
        fullscreenItem.state = fullscreen ? .on : .off
        autoStartItem.state = autoStart ? .on : .off
    }

    private func setupButton() {
        guard let btn = statusItem.button else { return }
        btn.target = self
        btn.action = #selector(handleStatusButtonClick(_:))
        btn.sendAction(on: [.leftMouseUp, .rightMouseUp])
        btn.imagePosition = .imageLeading
        btn.font = NSFont.monospacedSystemFont(ofSize: 12, weight: .semibold)
        refreshButtonAppearance()
    }

    private func refreshButtonAppearance() {
        guard let btn = statusItem.button else { return }
        let symbolName = viewMode == "arr" ? "airplane.arrival" : "airplane.departure"
        let img = NSImage(systemSymbolName: symbolName, accessibilityDescription: "机场航班大屏")
            ?? NSImage(systemSymbolName: "airplane", accessibilityDescription: "机场航班大屏")
        if let img {
            img.isTemplate = true
            btn.image = img
        }
        btn.title = " \(airportCode)"
        btn.toolTip = "机场航班大屏（左键展开/聚焦 · 右键菜单）"
    }

    private func buildMenu() {
        menu.autoenablesItems = false

        primaryItem.target = self
        menu.addItem(primaryItem)

        let settingsItem = NSMenuItem(title: "打开设置面板…", action: #selector(handleOpenSettings), keyEquivalent: ",")
        settingsItem.target = self
        menu.addItem(settingsItem)

        let modeMenuItem = NSMenuItem(title: "显示形态模式", action: nil, keyEquivalent: "")
        let modeSub = NSMenu()
        modeWidgetItem.target = self
        modeSidebarItem.target = self
        modeSub.addItem(modeWidgetItem)
        modeSub.addItem(modeSidebarItem)
        modeSub.addItem(.separator())
        edgeLeftItem.target = self
        edgeRightItem.target = self
        modeSub.addItem(edgeLeftItem)
        modeSub.addItem(edgeRightItem)
        modeMenuItem.submenu = modeSub
        menu.addItem(modeMenuItem)

        menu.addItem(.separator())

        let toggleViewItem = NSMenuItem(title: "切换出港 / 进港", action: #selector(handleToggleView), keyEquivalent: "")
        toggleViewItem.target = self
        menu.addItem(toggleViewItem)

        let refreshItem = NSMenuItem(title: "立即刷新航班", action: #selector(handleRefresh), keyEquivalent: "r")
        refreshItem.target = self
        menu.addItem(refreshItem)

        menu.addItem(.separator())

        lockItem.target = self
        menu.addItem(lockItem)

        let layerMenuItem = NSMenuItem(title: "桌面显示层级", action: nil, keyEquivalent: "")
        let layerSub = NSMenu()
        layerBottomItem.target = self
        layerNormalItem.target = self
        layerTopItem.target = self
        layerSub.addItem(layerBottomItem)
        layerSub.addItem(layerNormalItem)
        layerSub.addItem(layerTopItem)
        layerMenuItem.submenu = layerSub
        menu.addItem(layerMenuItem)

        fullscreenItem.target = self
        menu.addItem(fullscreenItem)

        let resetItem = NSMenuItem(title: "重置默认位置与大小", action: #selector(handleResetBounds), keyEquivalent: "")
        resetItem.target = self
        menu.addItem(resetItem)

        let folderItem = NSMenuItem(title: "在访达中打开数据与缓存目录", action: #selector(handleOpenFolder), keyEquivalent: "")
        folderItem.target = self
        menu.addItem(folderItem)

        menu.addItem(.separator())

        autoStartItem.target = self
        menu.addItem(autoStartItem)

        menu.addItem(.separator())

        checkUpdateItem.title = "检查软件更新 (v\(UpdateService.currentVersion()))"
        checkUpdateItem.target = self
        menu.addItem(checkUpdateItem)

        let quitItem = NSMenuItem(title: "退出机场航班大屏", action: #selector(handleQuit), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)
    }

    @objc private func handleStatusButtonClick(_ sender: NSStatusBarButton) {
        let ev = NSApp.currentEvent
        let isRightClick = ev?.type == .rightMouseUp || (ev?.modifierFlags.contains(.control) == true)
        if isRightClick {
            statusItem.menu = menu
            statusItem.button?.performClick(nil)
            statusItem.menu = nil
        } else {
            actions.onPrimaryClick()
        }
    }

    @objc private func handlePrimary() { actions.onPrimaryClick() }
    @objc private func handleOpenSettings() { actions.onOpenSettings() }
    @objc private func handleModeWidget() { actions.onSetDisplayMode(.widget) }
    @objc private func handleModeSidebar() { actions.onSetDisplayMode(.sidebar) }
    @objc private func handleEdgeLeft() { actions.onSetSidebarEdge(.left) }
    @objc private func handleEdgeRight() { actions.onSetSidebarEdge(.right) }
    @objc private func handleLayerBottom() { actions.onSetWindowLayer(.bottom) }
    @objc private func handleLayerNormal() { actions.onSetWindowLayer(.normal) }
    @objc private func handleLayerTop() { actions.onSetWindowLayer(.topmost) }
    @objc private func handleToggleView() { actions.onToggleView() }
    @objc private func handleRefresh() { actions.onRefresh() }
    @objc private func handleToggleLock() { actions.onToggleLock() }
    @objc private func handleFullscreen() { actions.onToggleFullscreen() }
    @objc private func handleResetBounds() { actions.onResetBounds() }
    @objc private func handleOpenFolder() { actions.onOpenDataFolder() }
    @objc private func handleAutoStart() { actions.onToggleAutoStart() }
    @objc private func handleCheckUpdate() { actions.onCheckUpdates() }
    @objc private func handleQuit() { actions.onQuit() }
}
