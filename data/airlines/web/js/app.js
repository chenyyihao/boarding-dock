/**
 * 机场航班桌面小组件主控与统一全局调度器
 * - 全局唯一 1000ms 整秒对齐心跳，统一驱动：时钟、起飞淘汰、翻页、轮换、轮询与窗口清理
 * - 完整桌面小组件桥接：顶栏拖拽移动、8 方向无边框缩放、系统托盘指令、设置面板热生效
 * - 页面不可见（document.hidden）时暂停心跳、动画与轮询；恢复可见时按需校准并补刷
 */
(function (global) {
  "use strict";

  const BASE_DEFAULTS = {
    airportCode: "PEK",
    airportName: "",
    airportLogo: "",
    provider: "airlabs",
    apiKey: "",
    aeroDataBoxHost: "aerodatabox.p.rapidapi.com",
    aviationstackProtocol: "http",
    customApiUrl: "",
    defaultView: "dep",
    theme: "hkg",
    autoFitRows: true,
    pageSize: 9,
    maxScrollRows: 44,
    singlePageMode: true,
    pageIntervalSeconds: 0,
    autoSwitchViewSeconds: 0,
    refreshIntervalSeconds: 300,
    requestTimeoutMs: 25000,
    directConnect: true,
    preferredCloudflareIps: "",
    windowPastHours: 0,
    windowFutureHours: 12,
    departedLingerSeconds: 30,
    allowOnlineAirlineLogoFallback: true,
    startFullscreen: false,
    displayMode: "widget",
    sidebarEdge: "left",
    sidebarWidth: 760,
    sidebarHeight: 0,
    sidebarAutoHide: true,
    sidebarShowEdgeHandle: true,
    sidebarButtonX: -1,
    sidebarButtonLocked: false,
    windowWidth: 960,
    windowHeight: 520,
    windowOpacity: 0.96,
    windowLayer: "normal",
    lockPosition: false,
    showInTaskbar: false,
    autoStart: false,
    autoCheckUpdates: true
  };

  function getFileConfig() {
    return global.FIDS_CONFIG && typeof global.FIDS_CONFIG === "object" ? global.FIDS_CONFIG : {};
  }

  function mergeConfig(includeSaved) {
    const fileCfg = getFileConfig();
    const saved = includeSaved
      ? (global.FIDS_SAVED_SETTINGS && typeof global.FIDS_SAVED_SETTINGS === "object"
          ? global.FIDS_SAVED_SETTINGS
          : (global.FIDS_SETTINGS ? global.FIDS_SETTINGS.loadBrowserSavedSettings() : null))
      : null;

    const cfg = Object.assign({}, BASE_DEFAULTS, fileCfg, saved || {});

    /* 允许通过启动命令行参数 / URL 查询参数临时覆盖（如 ?airport=PVG&theme=splitflap） */
    try {
      const qs = new URLSearchParams(global.location.search);
      if (qs.get("airport")) cfg.airportCode = qs.get("airport").trim().toUpperCase();
      if (qs.get("name")) cfg.airportName = qs.get("name").trim();
      if (qs.get("provider")) cfg.provider = qs.get("provider").trim().toLowerCase();
      if (qs.get("view") === "dep" || qs.get("view") === "arr") cfg.defaultView = qs.get("view");
      if (qs.get("theme") === "hkg" || qs.get("theme") === "splitflap") cfg.theme = qs.get("theme");
      if (qs.get("refresh")) {
        const v = parseInt(qs.get("refresh"), 10);
        if (Number.isFinite(v) && v >= 10) cfg.refreshIntervalSeconds = v;
      }
      if (qs.get("pageInterval")) {
        const v = parseInt(qs.get("pageInterval"), 10);
        if (Number.isFinite(v) && v >= 0) cfg.pageIntervalSeconds = v;
      }
      if (qs.get("switchInterval")) {
        const v = parseInt(qs.get("switchInterval"), 10);
        if (Number.isFinite(v) && v >= 0) cfg.autoSwitchViewSeconds = v;
      }
      if (qs.get("pageSize")) {
        const v = parseInt(qs.get("pageSize"), 10);
        if (Number.isFinite(v) && v >= 5 && v <= 32) {
          cfg.pageSize = v;
          cfg.autoFitRows = false;
        }
      }
    } catch (_) {
      /* 忽略非法查询串 */
    }

    cfg.airportCode = String(cfg.airportCode || "PEK").trim().toUpperCase();
    return cfg;
  }

  /* 全局兜底错误防护 */
  global.addEventListener("error", (ev) => {
    if (ev && ev.preventDefault) ev.preventDefault();
  });
  global.addEventListener("unhandledrejection", (ev) => {
    if (ev && ev.preventDefault) ev.preventDefault();
  });

  function postNative(payload) {
    try {
      if (global.chrome && global.chrome.webview && typeof global.chrome.webview.postMessage === "function") {
        global.chrome.webview.postMessage(JSON.stringify(payload));
        return true;
      }
    } catch (_) {
      /* 非 WebView2 环境 */
    }
    return false;
  }

  function toggleFullscreen() {
    if (postNative({ type: "toggleFullscreen" })) return;
    if (!document.fullscreenElement) {
      document.documentElement.requestFullscreen && document.documentElement.requestFullscreen().catch(() => {});
    } else {
      document.exitFullscreen && document.exitFullscreen().catch(() => {});
    }
  }

  function exitFullscreen() {
    if (postNative({ type: "exitFullscreen" })) return;
    if (document.fullscreenElement) {
      document.exitFullscreen && document.exitFullscreen().catch(() => {});
    }
  }

  function isEditableElement(target) {
    if (!target) return false;
    const tag = String(target.tagName || "").toUpperCase();
    return tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT" || target.isContentEditable;
  }

  function bootstrap() {
    const config = mergeConfig(true);
    const renderer = global.FIDS_RENDERER.createRenderer(config);

    const windowState = Object.assign(
      {
        x: 0,
        y: 0,
        width: config.windowWidth || 960,
        height: config.windowHeight || 520,
        opacity: config.windowOpacity ?? 0.96,
        layer: config.windowLayer || "normal",
        locked: Boolean(config.lockPosition),
        fullscreen: Boolean(config.startFullscreen),
        showInTaskbar: Boolean(config.showInTaskbar),
        autoStart: Boolean(config.autoStart),
        displayMode: config.displayMode === "sidebar" ? "sidebar" : "widget",
        sidebarEdge: config.sidebarEdge === "right" ? "right" : "left",
        sidebarWidth: Number(config.sidebarWidth) || 760,
        sidebarHeight: Number(config.sidebarHeight) || 0,
        sidebarAutoHide: config.sidebarAutoHide !== false,
        sidebarShowEdgeHandle: config.sidebarShowEdgeHandle !== false,
        sidebarButtonX: Number.isFinite(Number(config.sidebarButtonX)) ? Number(config.sidebarButtonX) : -1,
        sidebarButtonLocked: Boolean(config.sidebarButtonLocked),
        sidebarOpen: true,
        dataDir: "data\\",
        appVersion: "1.0.0",
        autoCheckUpdates: config.autoCheckUpdates !== false
      },
      global.FIDS_WINDOW_STATE && typeof global.FIDS_WINDOW_STATE === "object" ? global.FIDS_WINDOW_STATE : {}
    );

    renderer.setHostWindowState(windowState);

    const uiState = {
      mode: config.defaultView === "arr" ? "arr" : "dep",
      theme: config.theme === "splitflap" ? "splitflap" : "hkg",
      page: 0,
      paused: false
    };

    let pageCountdown = Math.max(0, Number(config.pageIntervalSeconds) || 0);
    let viewCountdown = Math.max(0, Number(config.autoSwitchViewSeconds) || 0);
    let pruneSeconds = 0;
    let pendingAirportFadeIn = false;
    let airportSwitchStartedAt = 0;

    function currentList() {
      return uiState.mode === "dep" ? store.state.departures : store.state.arrivals;
    }

    function syncNativeBadge() {
      const code = String(config.airportCode || "PEK").trim().toUpperCase();
      const shortLabel = config.airportName && String(config.airportName).trim()
        ? String(config.airportName).trim()
        : global.FIDS_DICT.getCityName(code).replace("/", "");
      postNative({
        type: "updateBadgeInfo",
        code,
        label: shortLabel || code,
        view: uiState.mode
      });
    }

    const store = global.FIDS_STORE.createFlightStore(config, {
      onData(_state, meta) {
        const list = currentList();
        const isApi = Boolean(meta && meta.source === "api");
        const hadRowsBefore = renderer.hasRenderedRows();
        const commitRender = () => renderer.renderFlights(currentList(), uiState, store.state, null);

        if (isApi) {
          const fromSettingsClose = pendingAirportFadeIn && (Date.now() - airportSwitchStartedAt < 220);
          pendingAirportFadeIn = false;
          renderer.transitionBoardUpdate(commitRender, {
            fromSettingsClose,
            kind: hadRowsBefore ? "api" : "switch"
          });
        } else if (pendingAirportFadeIn && (list.length > 0 || !store.state.inFlight)) {
          pendingAirportFadeIn = false;
          const fromSettingsClose = Date.now() - airportSwitchStartedAt < 220;
          renderer.transitionBoardUpdate(commitRender, {
            fromSettingsClose,
            kind: "switch"
          });
        } else if (!hadRowsBefore && list.length > 0) {
          renderer.transitionBoardUpdate(commitRender, {
            fromSettingsClose: false,
            kind: "switch"
          });
        } else {
          commitRender();
        }

        if (renderer.isPerfOpen()) renderer.updatePerfMetrics(store.state);
      },
      onStatusChange() {
        if (pendingAirportFadeIn && store.state.offline) {
          pendingAirportFadeIn = false;
        }
        if (!renderer.isBoardTransitioning() || store.state.offline) {
          renderer.renderFlights(currentList(), uiState, store.state, null);
        }
        if (renderer.isPerfOpen()) renderer.updatePerfMetrics(store.state);
      }
    });

    function resetTurnTimers() {
      pageCountdown = Math.max(0, Number(config.pageIntervalSeconds) || 0);
      viewCountdown = Math.max(0, Number(config.autoSwitchViewSeconds) || 0);
    }

    function switchMode(nextMode, opts) {
      const targetX = nextMode === "arr" ? renderer.getSegMaxX() : 0;
      if (uiState.mode === nextMode) {
        renderer.thumbSpring.animateTo(targetX, { damping: 1.0, response: 0.30, epsilon: 0.15 });
        return;
      }
      const prevMode = uiState.mode;
      pendingAirportFadeIn = false;
      uiState.mode = nextMode;
      uiState.page = 0;
      resetTurnTimers();
      syncNativeBadge();
      renderer.thumbSpring.animateTo(targetX, {
        damping: opts && opts.fromFlick ? 0.82 : 1.0,
        response: 0.32,
        velocity: opts && opts.velocity ? opts.velocity : renderer.thumbSpring.velocity,
        epsilon: 0.15
      });
      renderer.renderFlights(currentList(), uiState, store.state, prevMode === "dep" && nextMode === "arr" ? "next" : "prev");
      if (store.isDirectionStale(nextMode, Date.now())) {
        store.refresh("switch", nextMode);
      }
    }

    function changePage(delta) {
      if (config.singlePageMode !== false) return;
      const list = currentList();
      const totalPages = Math.max(1, Math.ceil(list.length / renderer.pageSize));
      if (totalPages <= 1) return;
      uiState.page = ((uiState.page + delta) % totalPages + totalPages) % totalPages;
      pageCountdown = Math.max(0, Number(config.pageIntervalSeconds) || 0);
      renderer.renderFlights(list, uiState, store.state, delta > 0 ? "next" : "prev");
    }

    function toggleTheme() {
      uiState.theme = uiState.theme === "hkg" ? "splitflap" : "hkg";
      config.theme = uiState.theme;
      renderer.renderFlights(currentList(), uiState, store.state, "next");
    }

    function togglePause() {
      uiState.paused = !uiState.paused;
      renderer.updateChrome(uiState, store.state);
    }

    function applyNewSettings(nextSettings) {
      const sourceChanged =
        String(nextSettings.airportCode || "").trim().toUpperCase() !== String(config.airportCode || "").trim().toUpperCase() ||
        nextSettings.provider !== config.provider ||
        nextSettings.apiKey !== config.apiKey ||
        nextSettings.customApiUrl !== config.customApiUrl;

      const networkChanged =
        Boolean(nextSettings.directConnect) !== Boolean(config.directConnect) ||
        String(nextSettings.preferredCloudflareIps || "") !== String(config.preferredCloudflareIps || "");

      Object.assign(config, nextSettings);
      uiState.theme = config.theme === "splitflap" ? "splitflap" : "hkg";
      resetTurnTimers();

      Object.assign(windowState, {
        displayMode: config.displayMode === "sidebar" ? "sidebar" : "widget",
        sidebarEdge: config.sidebarEdge === "right" ? "right" : "left",
        sidebarWidth: config.sidebarWidth,
        sidebarHeight: config.sidebarHeight,
        sidebarAutoHide: config.sidebarAutoHide,
        sidebarShowEdgeHandle: config.sidebarShowEdgeHandle,
        sidebarButtonX: config.sidebarButtonX,
        sidebarButtonLocked: config.sidebarButtonLocked,
        width: config.windowWidth,
        height: config.windowHeight,
        opacity: config.windowOpacity,
        layer: config.windowLayer,
        locked: config.lockPosition,
        showInTaskbar: config.showInTaskbar,
        autoStart: config.autoStart,
        autoCheckUpdates: config.autoCheckUpdates !== false
      });
      if (Number.isFinite(config.windowX)) windowState.x = config.windowX;
      if (Number.isFinite(config.windowY)) windowState.y = config.windowY;

      renderer.setHostWindowState(windowState);
      renderer.applyConfig();
      store.reconfigure(sourceChanged);
      syncNativeBadge();

      postNative({ type: "saveSettings", settings: nextSettings });

      if (sourceChanged) {
        pendingAirportFadeIn = true;
        airportSwitchStartedAt = Date.now();
        const cached = store.hydrateFromCache();
        const initialList = currentList();

        if (!cached) store.hydrateFromDiskCache();
        if (initialList.length > 0) {
          pendingAirportFadeIn = false;
        } else {
          store.state.inFlight = true;
        }

        renderer.transitionBoardUpdate(
          () => {
            renderer.resetScroll();
            renderer.renderFlights(currentList(), uiState, store.state, null);
          },
          { fromSettingsClose: true, kind: "switch" }
        );

        if (networkChanged) {
          window.setTimeout(() => store.refresh("manual", uiState.mode), 120);
        } else {
          store.refresh("manual", uiState.mode);
        }
      } else {
        renderer.renderFlights(currentList(), uiState, store.state, null);
        if (networkChanged) {
          /* 等宿主重建完 HttpClient 套接字池后立即验证一次拉取 */
          window.setTimeout(() => store.refresh("manual", uiState.mode), 120);
        }
      }
    }

    /* 设置面板实例化 */
    const settingsPanel = global.FIDS_SETTINGS.createSettingsPanel({
      getConfig: () => config,
      getWindowState: () => windowState,
      onOpenChange(isOpen) {
        postNative({ type: "settingsState", open: Boolean(isOpen) });
      },
      onPreviewOpacity(op) {
        postNative({ type: "setOpacity", opacity: op });
      },
      onPreviewBounds(bounds) {
        postNative(Object.assign({ type: "applyWindowBounds" }, bounds));
      },
      onPreviewSidebar(bounds) {
        postNative(Object.assign({ type: "previewSidebarBounds" }, bounds));
      },
      onPreviewTaskbarButton(payload) {
        postNative(Object.assign({ type: "previewTaskbarButton" }, payload));
      },
      onToggleFullscreen: toggleFullscreen,
      onResetBounds() {
        postNative({ type: "resetWindowBounds" });
      },
      onRefreshNow() {
        store.refresh("manual", uiState.mode);
      },
      onProbeCloudflareIps() {
        postNative({ type: "probeCloudflareIps" });
      },
      onOpenDataFolder() {
        postNative({ type: "openDataFolder" });
      },
      onCheckForUpdates() {
        const cached = updater && updater.getLatestInfo();
        if (cached && cached.hasUpdate) {
          settingsPanel.close(true);
          updater.open(cached);
          settingsPanel.onUpdateCheckResult(cached);
          return;
        }
        postNative({ type: "checkForUpdates", manual: true });
      },
      onSave(next) {
        applyNewSettings(next);
      },
      onResetAll() {
        const fresh = mergeConfig(false);
        applyNewSettings({
          airportCode: fresh.airportCode,
          airportName: fresh.airportName,
          provider: fresh.provider,
          apiKey: fresh.apiKey,
          customApiUrl: fresh.customApiUrl,
          refreshIntervalSeconds: fresh.refreshIntervalSeconds,
          directConnect: fresh.directConnect,
          preferredCloudflareIps: fresh.preferredCloudflareIps,
          theme: fresh.theme,
          defaultView: fresh.defaultView,
          autoFitRows: fresh.autoFitRows,
          pageSize: fresh.pageSize,
          departedLingerSeconds: fresh.departedLingerSeconds,
          autoSwitchViewSeconds: fresh.autoSwitchViewSeconds,
          singlePageMode: fresh.singlePageMode,
          allowOnlineAirlineLogoFallback: fresh.allowOnlineAirlineLogoFallback,
          windowWidth: fresh.windowWidth,
          windowHeight: fresh.windowHeight,
          displayMode: fresh.displayMode,
          sidebarEdge: fresh.sidebarEdge,
          sidebarWidth: fresh.sidebarWidth,
          sidebarHeight: fresh.sidebarHeight,
          sidebarAutoHide: fresh.sidebarAutoHide,
          sidebarShowEdgeHandle: fresh.sidebarShowEdgeHandle,
          sidebarButtonX: -1,
          sidebarButtonLocked: false,
          windowOpacity: fresh.windowOpacity,
          windowLayer: fresh.windowLayer,
          lockPosition: false,
          showInTaskbar: fresh.showInTaskbar,
          autoStart: false,
          autoCheckUpdates: true
        });
        postNative({ type: "resetWindowBounds" });
      }
    });

    /* 软件更新弹窗实例化 */
    const updater = global.FIDS_UPDATER
      ? global.FIDS_UPDATER.createUpdater({
          onOpenChange(isOpen) {
            postNative({ type: "updateModalState", open: Boolean(isOpen) });
          },
          onStartDownload() {
            postNative({ type: "startUpdateDownload" });
          },
          onCancelDownload() {
            postNative({ type: "cancelUpdateDownload" });
          },
          onSkipVersion(version) {
            postNative({ type: "skipUpdateVersion", version });
          },
          onOpenExternalUrl(url) {
            postNative({ type: "openExternalUrl", url });
          },
          onStatusUpdate(res) {
            settingsPanel.onUpdateCheckResult(res);
          }
        })
      : null;

    /* 无顶栏自由拖拽移动（按住表头或列表拖动 ≥4px 启动原生 120Hz 窗口拖拽）& 双击表头全屏 */
    let winDragCandidate = null;

    renderer.el.screen.addEventListener("pointerdown", (e) => {
      if (e.button !== 0) return;
      if (windowState.fullscreen || windowState.locked || windowState.displayMode === "sidebar") return;
      if (settingsPanel.isOpen() || (updater && updater.isOpen())) return;
      if (e.target && e.target.closest && e.target.closest(".no-drag, .resize-handle, .settings-backdrop, .update-backdrop, .ctx-menu, .perf-hud")) {
        return;
      }
      /* 点击在列表右侧滚动条上时保留原生滚动拖拽，不触发整窗移动 */
      if (renderer.el.rowsContainer && e.target === renderer.el.rowsContainer) {
        const rect = renderer.el.rowsContainer.getBoundingClientRect();
        if (e.clientX >= rect.right - 12) return;
      }
      winDragCandidate = { x: e.clientX, y: e.clientY };
    });

    global.addEventListener("pointermove", (e) => {
      if (!winDragCandidate) return;
      const dx = e.clientX - winDragCandidate.x;
      const dy = e.clientY - winDragCandidate.y;
      if (dx * dx + dy * dy >= 16) {
        winDragCandidate = null;
        postNative({ type: "startDrag" });
      }
    });

    global.addEventListener("pointerup", () => { winDragCandidate = null; });
    global.addEventListener("pointercancel", () => { winDragCandidate = null; });

    if (renderer.el.colhead) {
      renderer.el.colhead.addEventListener("dblclick", () => {
        toggleFullscreen();
      });
    }

    /* 无顶栏右键快捷菜单（右键任意位置即可打开设置、切换出/进港、锁定、置顶、全屏或退出） */
    const ctxMenu = document.getElementById("widget-context-menu");
    const ctxViewLabel = document.getElementById("ctx-view-label");
    const ctxModeLabel = document.getElementById("ctx-mode-label");
    const ctxEdgeLabel = document.getElementById("ctx-edge-label");
    const ctxLockLabel = document.getElementById("ctx-lock-label");
    const ctxLockMark = document.getElementById("ctx-lock-mark");
    const ctxPinLabel = document.getElementById("ctx-pin-label");
    const ctxPinMark = document.getElementById("ctx-pin-mark");
    const ctxFsLabel = document.getElementById("ctx-fs-label");

    function closeContextMenu() {
      if (ctxMenu) ctxMenu.classList.add("is-hidden");
    }

    function openContextMenu(clientX, clientY) {
      if (!ctxMenu) return;
      if (ctxViewLabel) ctxViewLabel.textContent = uiState.mode === "dep" ? "切换为进港航班" : "切换为出港航班";
      if (ctxModeLabel) ctxModeLabel.textContent = windowState.displayMode === "sidebar" ? "切换为桌面小组件" : "切换为弹出侧边栏";
      if (ctxEdgeLabel) ctxEdgeLabel.textContent = windowState.sidebarEdge === "right" ? "切换为从左侧弹出" : "切换为从右侧弹出";
      if (ctxLockLabel) ctxLockLabel.textContent = windowState.locked ? "解锁位置与大小" : "锁定位置与大小";
      if (ctxLockMark) ctxLockMark.textContent = windowState.locked ? "✓" : "";
      if (ctxPinLabel) ctxPinLabel.textContent = windowState.layer === "topmost" ? "取消始终置顶" : "始终置顶显示";
      if (ctxPinMark) ctxPinMark.textContent = windowState.layer === "topmost" ? "✓" : "";
      if (ctxFsLabel) ctxFsLabel.textContent = windowState.fullscreen ? "还原桌面小组件" : "全屏大屏模式";

      ctxMenu.classList.remove("is-hidden");
      ctxMenu.style.maxHeight = `${Math.max(120, window.innerHeight - 12)}px`;
      ctxMenu.scrollTop = 0;
      const mw = ctxMenu.offsetWidth || 200;
      const mh = ctxMenu.offsetHeight || 260;
      const left = Math.max(6, Math.min(clientX, window.innerWidth - mw - 6));
      const top = Math.max(6, Math.min(clientY, window.innerHeight - mh - 6));
      ctxMenu.style.left = `${left}px`;
      ctxMenu.style.top = `${top}px`;
    }

    renderer.el.screen.addEventListener("contextmenu", (e) => {
      if (e.target && e.target.closest && e.target.closest(".settings-backdrop, .update-backdrop")) return;
      e.preventDefault();
      openContextMenu(e.clientX, e.clientY);
    });

    if (ctxMenu) {
      ctxMenu.addEventListener("click", (e) => {
        const btn = e.target && e.target.closest ? e.target.closest("[data-act]") : null;
        if (!btn) return;
        const act = btn.dataset.act;
        closeContextMenu();
        if (act === "toggleView") switchMode(uiState.mode === "dep" ? "arr" : "dep");
        else if (act === "toggleDisplayMode") {
          const nextMode = windowState.displayMode === "sidebar" ? "widget" : "sidebar";
          windowState.displayMode = nextMode;
          config.displayMode = nextMode;
          renderer.setHostWindowState(windowState);
          postNative({ type: "setDisplayMode", mode: nextMode });
        } else if (act === "flipSidebarEdge") {
          const nextEdge = windowState.sidebarEdge === "right" ? "left" : "right";
          windowState.sidebarEdge = nextEdge;
          config.sidebarEdge = nextEdge;
          renderer.setHostWindowState(windowState);
          postNative({ type: "setSidebarEdge", edge: nextEdge });
        } else if (act === "closeSidebar") {
          postNative({ type: "closeSidebar" });
        } else if (act === "openSettings") settingsPanel.open();
        else if (act === "refresh") store.refresh("manual", uiState.mode);
        else if (act === "toggleLock") {
          const nextLocked = !windowState.locked;
          windowState.locked = nextLocked;
          config.lockPosition = nextLocked;
          renderer.setHostWindowState(windowState);
          postNative({ type: "setLockPosition", locked: nextLocked });
        } else if (act === "togglePin") {
          const nextLayer = windowState.layer === "topmost" ? "normal" : "topmost";
          windowState.layer = nextLayer;
          config.windowLayer = nextLayer;
          renderer.setHostWindowState(windowState);
          postNative({ type: "setWindowLayer", layer: nextLayer });
        } else if (act === "toggleFullscreen") toggleFullscreen();
        else if (act === "togglePerf") renderer.setPerfOpen(!renderer.isPerfOpen(), () => store.state);
        else if (act === "hideTray") postNative({ type: "minimizeToTray" });
        else if (act === "checkUpdates") {
          const cached = updater && updater.getLatestInfo();
          if (cached && cached.hasUpdate) {
            updater.open(cached);
          } else {
            if (updater) updater.showToast("正在检查软件更新…", false);
            postNative({ type: "checkForUpdates", manual: true });
          }
        }
        else if (act === "closeApp") postNative({ type: "closeApp" });
      });

      global.addEventListener("pointerdown", (e) => {
        if (!ctxMenu.classList.contains("is-hidden") && !ctxMenu.contains(e.target)) {
          closeContextMenu();
        }
      });
      global.addEventListener("blur", closeContextMenu);
    }

    /* 8 方向无边框缩放热区（侧边栏模式不受小组件锁定开关限制，支持直接拖拽边缘调宽/调高） */
    document.querySelectorAll(".resize-handle").forEach((handle) => {
      handle.addEventListener("pointerdown", (e) => {
        if (e.button !== 0) return;
        if (windowState.fullscreen) return;
        if (windowState.displayMode !== "sidebar" && windowState.locked) return;
        e.preventDefault();
        postNative({ type: "startResize", edge: handle.dataset.edge });
      });
    });

    /* 顶栏快捷按钮 */
    if (renderer.el.btnSettings) {
      renderer.el.btnSettings.addEventListener("click", () => {
        if (settingsPanel.isOpen()) settingsPanel.close(true);
        else settingsPanel.open();
      });
    }
    if (renderer.el.btnLock) {
      renderer.el.btnLock.addEventListener("click", () => {
        const nextLocked = !windowState.locked;
        windowState.locked = nextLocked;
        config.lockPosition = nextLocked;
        renderer.setHostWindowState(windowState);
        postNative({ type: "setLockPosition", locked: nextLocked });
      });
    }
    if (renderer.el.btnPin) {
      renderer.el.btnPin.addEventListener("click", () => {
        const nextLayer = windowState.layer === "topmost" ? "normal" : "topmost";
        windowState.layer = nextLayer;
        config.windowLayer = nextLayer;
        renderer.setHostWindowState(windowState);
        postNative({ type: "setWindowLayer", layer: nextLayer });
      });
    }
    if (renderer.el.btnFullscreen) {
      renderer.el.btnFullscreen.addEventListener("click", toggleFullscreen);
    }
    if (renderer.el.btnHide) {
      renderer.el.btnHide.addEventListener("click", () => postNative({ type: "minimizeToTray" }));
    }
    if (renderer.el.btnClose) {
      renderer.el.btnClose.addEventListener("click", () => postNative({ type: "closeApp" }));
    }

    /* 监听 C# 宿主回传的实时窗口状态与系统托盘菜单指令 */
    if (global.chrome && global.chrome.webview && typeof global.chrome.webview.addEventListener === "function") {
      global.chrome.webview.addEventListener("message", (ev) => {
        const msg = typeof ev.data === "string" ? (() => { try { return JSON.parse(ev.data); } catch (_) { return null; } })() : ev.data;
        if (!msg || typeof msg !== "object") return;
        if (msg.type === "windowState" && msg.state) {
          Object.assign(windowState, msg.state);
          renderer.setHostWindowState(windowState);
          settingsPanel.syncWindowBounds(windowState);
          renderer.thumbSpring.setImmediate(uiState.mode === "arr" ? renderer.getSegMaxX() : 0);
        } else if (msg.type === "airlineLogoCached" && msg.code) {
          renderer.onAirlineLogoCached(msg.code);
        } else if (msg.type === "sidebarMotion" && msg.phase) {
          renderer.playSidebarMotion(msg.phase, msg.edge || windowState.sidebarEdge);
        } else if (msg.type === "cloudflareProbeResult") {
          settingsPanel.onCloudflareProbeResult(msg);
        } else if (msg.type === "updateCheckResult") {
          if (updater) updater.handleCheckResult(msg);
        } else if (msg.type === "updateDownloadProgress") {
          if (updater) updater.handleDownloadProgress(msg);
        } else if (msg.type === "hostCommand") {
          if (msg.command === "openSettings") settingsPanel.open();
          else if (msg.command === "toggleView") switchMode(uiState.mode === "dep" ? "arr" : "dep");
          else if (msg.command === "refresh") store.refresh("manual", uiState.mode);
          else if (msg.command === "checkUpdates") {
            const cached = updater && updater.getLatestInfo();
            if (cached && cached.hasUpdate) {
              updater.open(cached);
            } else {
              if (updater) updater.showToast("正在检查软件更新…", false);
              postNative({ type: "checkForUpdates", manual: true });
            }
          }
        }
      });
    }

    /* 顶部出港/进港 1:1 指针拖拽与弹簧切换（仅在存在顶栏滑块时绑定） */
    const segTrack = renderer.el.segTrack;
    const segThumb = renderer.el.segThumb;
    let dragging = false;
    let dragStartX = 0;
    let grabOffset = 0;
    let dragMoved = false;
    let moveHistory = [];

    if (segTrack && segThumb) {
      segTrack.addEventListener("pointerdown", (e) => {
        e.stopPropagation();
        dragging = true;
        dragMoved = false;
        dragStartX = e.clientX;
        const rect = segTrack.getBoundingClientRect();
        renderer.activeSprings.delete(renderer.thumbSpring);
        grabOffset = e.clientX - (rect.left + 2 + renderer.thumbSpring.value);
        const w = segThumb.offsetWidth;
        if (grabOffset < 0 || grabOffset > w) grabOffset = w / 2;
        moveHistory = [{ x: e.clientX, t: performance.now() }];
        segTrack.setPointerCapture(e.pointerId);
      });

      segTrack.addEventListener("pointermove", (e) => {
        if (!dragging) return;
        if (Math.abs(e.clientX - dragStartX) > 5) dragMoved = true;
        const rect = segTrack.getBoundingClientRect();
        const maxX = renderer.getSegMaxX();
        const rawX = e.clientX - rect.left - 2 - grabOffset;
        let dx = rawX;
        if (rawX < 0) dx = -renderer.rubberband(-rawX, segThumb.offsetWidth, 0.55);
        else if (rawX > maxX) dx = maxX + renderer.rubberband(rawX - maxX, segThumb.offsetWidth, 0.55);
        renderer.thumbSpring.value = dx;
        renderer.thumbSpring.onUpdate(dx);
        const now = performance.now();
        moveHistory.push({ x: e.clientX, t: now });
        while (moveHistory.length > 4 && now - moveHistory[0].t > 120) moveHistory.shift();
      });

      const finishDrag = (e) => {
        if (!dragging) return;
        dragging = false;
        const maxX = renderer.getSegMaxX();
        const rect = segTrack.getBoundingClientRect();
        if (!dragMoved) {
          switchMode(e.clientX - rect.left < rect.width / 2 ? "dep" : "arr", { fromFlick: false });
          return;
        }
        let vx = 0;
        if (moveHistory.length >= 2) {
          const a = moveHistory[0];
          const b = moveHistory[moveHistory.length - 1];
          const dt = (b.t - a.t) / 1000;
          if (dt > 0.008) vx = (b.x - a.x) / dt;
        }
        const targetMode = renderer.thumbSpring.value + renderer.project(vx, 0.992) > maxX / 2 ? "arr" : "dep";
        const targetX = targetMode === "arr" ? maxX : 0;
        const hasFlick = Math.abs(vx) > 220;
        if (targetMode !== uiState.mode) {
          switchMode(targetMode, { fromFlick: hasFlick, velocity: vx });
        } else {
          renderer.thumbSpring.animateTo(targetX, {
            damping: hasFlick ? 0.82 : 1.0,
            response: 0.34,
            velocity: vx,
            epsilon: 0.15
          });
        }
      };

      segTrack.addEventListener("pointerup", finishDrag);
      segTrack.addEventListener("pointercancel", finishDrag);
    }

    /* 键盘快捷键（设置面板打开或输入框聚焦时自动屏蔽单字母快捷键，避免误触） */
    global.addEventListener("keydown", (e) => {
      if (e.key === "Escape") {
        if (ctxMenu && !ctxMenu.classList.contains("is-hidden")) {
          e.preventDefault();
          closeContextMenu();
          return;
        }
        if (updater && updater.isOpen()) {
          e.preventDefault();
          updater.close();
          return;
        }
        if (settingsPanel.isOpen()) {
          e.preventDefault();
          settingsPanel.close(true);
          return;
        }
        if (windowState.fullscreen) {
          exitFullscreen();
          return;
        }
        if (windowState.displayMode === "sidebar") {
          e.preventDefault();
          postNative({ type: "closeSidebar" });
          return;
        }
        exitFullscreen();
        return;
      }
      if (e.key === "F11") {
        e.preventDefault();
        toggleFullscreen();
        return;
      }
      if (settingsPanel.isOpen() || (updater && updater.isOpen()) || isEditableElement(e.target)) {
        return;
      }

      if (e.key === "s" || e.key === "S" || e.key === ",") {
        e.preventDefault();
        settingsPanel.open();
      } else if (e.key === "ArrowLeft") {
        switchMode("dep");
      } else if (e.key === "ArrowRight") {
        switchMode("arr");
      } else if (e.key === "ArrowUp" || e.key === "PageUp") {
        e.preventDefault();
        if (config.singlePageMode !== false) {
          renderer.scrollList(e.key === "PageUp" ? -260 : -92);
        } else {
          changePage(-1);
        }
      } else if (e.key === "ArrowDown" || e.key === "PageDown") {
        e.preventDefault();
        if (config.singlePageMode !== false) {
          renderer.scrollList(e.key === "PageDown" ? 260 : 92);
        } else {
          changePage(1);
        }
      } else if (e.key === "Home") {
        if (config.singlePageMode !== false) {
          e.preventDefault();
          renderer.resetScroll();
        }
      } else if (e.key === " ") {
        e.preventDefault();
        togglePause();
      } else if (e.key === "t" || e.key === "T") {
        toggleTheme();
      } else if (e.key === "r" || e.key === "R") {
        store.refresh("manual", uiState.mode);
      } else if (e.key === "p" || e.key === "P") {
        renderer.setPerfOpen(!renderer.isPerfOpen(), () => store.state);
      }
    });

    let lastWheelTs = 0;
    global.addEventListener("wheel", (e) => {
      if (settingsPanel.isOpen() || (updater && updater.isOpen())) return;
      if (ctxMenu && !ctxMenu.classList.contains("is-hidden")) return;
      const now = performance.now();
      if (now - lastWheelTs < 260) return;
      if (Math.abs(e.deltaY) < 16) return;
      lastWheelTs = now;
      changePage(e.deltaY > 0 ? 1 : -1);
    }, { passive: true });

    let resizeRaf = 0;
    function scheduleAdaptiveResize() {
      if (!resizeRaf) {
        resizeRaf = requestAnimationFrame(() => {
          resizeRaf = 0;
          if (renderer.syncAdaptiveRowPool() && !renderer.isDismissAnimating()) {
            renderer.renderFlights(currentList(), uiState, store.state, null);
          }
        });
      }
    }

    global.addEventListener("resize", () => {
      if (!dragging) {
        renderer.thumbSpring.setImmediate(uiState.mode === "arr" ? renderer.getSegMaxX() : 0);
      }
      if (ctxMenu && !ctxMenu.classList.contains("is-hidden")) {
        ctxMenu.style.maxHeight = `${Math.max(120, window.innerHeight - 12)}px`;
        const mw = ctxMenu.offsetWidth || 200;
        const mh = ctxMenu.offsetHeight || 260;
        const curLeft = parseFloat(ctxMenu.style.left) || 6;
        const curTop = parseFloat(ctxMenu.style.top) || 6;
        ctxMenu.style.left = `${Math.max(6, Math.min(curLeft, window.innerWidth - mw - 6))}px`;
        ctxMenu.style.top = `${Math.max(6, Math.min(curTop, window.innerHeight - mh - 6))}px`;
      }
      scheduleAdaptiveResize();
    });

    if (typeof ResizeObserver === "function" && renderer.el.rowsContainer) {
      new ResizeObserver(scheduleAdaptiveResize).observe(renderer.el.rowsContainer);
    }

    /* 网络在线/离线即时响应 */
    global.addEventListener("online", () => {
      store.refresh("online", uiState.mode);
    });

    global.addEventListener("offline", () => {
      const provider = global.FIDS_PROVIDERS.resolveProvider(config);
      if (provider.name !== "mock") {
        store.state.offline = true;
        store.state.lastError = "当前无网络连接";
        store.state.nextFetchTs = Date.now() + 5000;
        renderer.updateChrome(uiState, store.state);
      }
    });

    /* 全局唯一 1000ms 整秒对齐主调度器 */
    let masterTimer = 0;

    function stopMasterScheduler() {
      if (masterTimer) {
        clearTimeout(masterTimer);
        masterTimer = 0;
      }
    }

    function masterTick() {
      masterTimer = 0;
      if (document.hidden) return;

      const now = new Date();
      const nowMs = now.getTime();

      renderer.updateClock(now);

      if (store.advanceStatuses(nowMs)) {
        if (!renderer.isDismissAnimating() && !renderer.isBoardTransitioning()) {
          renderer.renderFlights(currentList(), uiState, store.state, null);
        }
      }

      if (!renderer.isDismissAnimating() && !renderer.isBoardTransitioning()) {
        const expired = store.popNextExpired(nowMs, uiState.mode);
        if (expired) {
          const activeList = currentList();
          const singlePage = config.singlePageMode !== false;
          const pageStart = singlePage ? 0 : uiState.page * renderer.pageSize;
          const pageEnd = singlePage ? renderer.renderSlots : pageStart + renderer.pageSize;
          if (expired.index >= pageStart && expired.index < pageEnd) {
            renderer.animateRowDismiss(expired.index - pageStart, activeList, uiState, store.state);
          } else {
            renderer.renderFlights(activeList, uiState, store.state, null);
          }
          if (renderer.isPerfOpen()) renderer.updatePerfMetrics(store.state);
        }
      }

      if (store.state.offline) {
        renderer.updateChrome(uiState, store.state);
      }

      if (store.state.nextFetchTs > 0 && nowMs >= store.state.nextFetchTs) {
        store.refresh("scheduled", uiState.mode);
      }

      pruneSeconds++;
      if (pruneSeconds >= 60) {
        pruneSeconds = 0;
        if (store.pruneExpired(nowMs) && !renderer.isDismissAnimating()) {
          renderer.renderFlights(currentList(), uiState, store.state, null);
        }
      }

      if (!uiState.paused && !renderer.isDismissAnimating() && !settingsPanel.isOpen()) {
        const list = currentList();
        const totalPages = Math.max(1, Math.ceil(list.length / renderer.pageSize));

        if (config.singlePageMode === false && config.pageIntervalSeconds > 0 && totalPages > 1) {
          pageCountdown--;
          if (pageCountdown <= 0) {
            pageCountdown = Number(config.pageIntervalSeconds);
            uiState.page = (uiState.page + 1) % totalPages;
            renderer.renderFlights(list, uiState, store.state, "next");
          }
        }

        if (config.autoSwitchViewSeconds > 0) {
          viewCountdown--;
          if (viewCountdown <= 0) {
            viewCountdown = Number(config.autoSwitchViewSeconds);
            switchMode(uiState.mode === "dep" ? "arr" : "dep");
          }
        }
      }

      const delay = 1000 - (Date.now() % 1000) + 8;
      masterTimer = window.setTimeout(masterTick, delay);
    }

    function startMasterScheduler() {
      stopMasterScheduler();
      masterTick();
    }

    document.addEventListener("visibilitychange", () => {
      const hidden = document.hidden;
      renderer.setPausedVisual(hidden);
      if (hidden) {
        stopMasterScheduler();
        store.abortInFlight();
      } else {
        startMasterScheduler();
        if (renderer.isPerfOpen()) renderer.startFpsLoop(() => store.state);
        if (store.state.offline || store.isDirectionStale(uiState.mode, Date.now())) {
          store.refresh("visible", uiState.mode);
        }
      }
    });

    /* 启动初始化 */
    const hasCache = store.hydrateFromCache();
    renderer.thumbSpring.setImmediate(uiState.mode === "arr" ? renderer.getSegMaxX() : 0);
    renderer.renderFlights(currentList(), uiState, store.state, null);
    if (!hasCache) {
      renderer.updateChrome(uiState, store.state);
      store.hydrateFromDiskCache();
    }
    startMasterScheduler();
    syncNativeBadge();
    store.refresh("init", uiState.mode);
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", bootstrap, { once: true });
  } else {
    bootstrap();
  }
})(window);
