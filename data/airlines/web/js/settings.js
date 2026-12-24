/**
 * 桌面小组件设置面板控制器
 * - 支持窗口尺寸/坐标自定义与实时预览、不透明度、桌面层级、位置锁定、开机自启
 * - 支持机场三字码、数据源、API Key、刷新间隔、主题、同屏行数、起飞停留秒数等热更新
 * - 桌面壳内自动持久化到 data\settings.json；浏览器模式下自动持久化到 localStorage
 */
(function (global) {
  "use strict";

  const BROWSER_SETTINGS_KEY = "fids_user_settings_v1";

  function createSettingsPanel(opts) {
    const el = {
      backdrop: document.getElementById("settings-backdrop"),
      panel: document.getElementById("settings-panel"),
      closeBtn: document.getElementById("sp-close"),
      cancelBtn: document.getElementById("sp-cancel"),
      saveBtn: document.getElementById("sp-save"),
      resetAllBtn: document.getElementById("sp-reset-all"),
      resetBoundsBtn: document.getElementById("sp-reset-bounds"),
      resetSidebarBtn: document.getElementById("sp-reset-sidebar"),
      refreshNowBtn: document.getElementById("sp-refresh-now"),
      openFolderBtn: document.getElementById("sp-open-folder"),
      dataPath: document.getElementById("sp-data-path"),
      appVersion: document.getElementById("sp-app-version"),
      updateStatus: document.getElementById("sp-update-status"),
      checkUpdateBtn: document.getElementById("sp-check-update"),
      autoUpdate: document.getElementById("set-auto-update"),
      tabs: Array.from(document.querySelectorAll(".sp-tab")),
      panes: Array.from(document.querySelectorAll(".sp-pane")),
      modeBtns: Array.from(document.querySelectorAll("[data-mode]")),
      sbEdgeBtns: Array.from(document.querySelectorAll("[data-sb-edge]")),
      sbSizeChips: Array.from(document.querySelectorAll("[data-sb-size]")),
      tbPresetChips: Array.from(document.querySelectorAll("[data-tb-preset]")),
      widgetSection: document.getElementById("sp-widget-section"),
      sidebarSection: document.getElementById("sp-sidebar-section"),
      sizeChips: Array.from(document.querySelectorAll("[data-size]")),
      airportChips: Array.from(document.querySelectorAll("[data-airport]")),
      layerBtns: Array.from(document.querySelectorAll("[data-layer]")),

      winX: document.getElementById("set-win-x"),
      winY: document.getElementById("set-win-y"),
      winW: document.getElementById("set-win-w"),
      winH: document.getElementById("set-win-h"),
      sbW: document.getElementById("set-sb-w"),
      sbH: document.getElementById("set-sb-h"),
      sbHandle: document.getElementById("set-sb-handle"),
      sbBtnLock: document.getElementById("set-sb-btn-lock"),
      sbBtnLockRow: document.getElementById("sp-tb-lock-row"),
      sbBtnPosField: document.getElementById("sp-tb-pos-field"),
      sbBtnX: document.getElementById("set-sb-btn-x"),
      sbBtnXVal: document.getElementById("set-sb-btn-x-val"),
      sbAutoHide: document.getElementById("set-sb-autohide"),
      opacity: document.getElementById("set-opacity"),
      opacityVal: document.getElementById("set-opacity-val"),
      lock: document.getElementById("set-lock"),
      taskbar: document.getElementById("set-taskbar"),
      autoStart: document.getElementById("set-autostart"),

      airport: document.getElementById("set-airport"),
      airportName: document.getElementById("set-airport-name"),
      apiKey: document.getElementById("set-apikey"),
      toggleKeyBtn: document.getElementById("sp-toggle-key"),
      refresh: document.getElementById("set-refresh"),
      directConnect: document.getElementById("set-direct-connect"),
      cfIps: document.getElementById("set-cf-ips"),
      probeCfBtn: document.getElementById("sp-probe-cf"),
      cfStatus: document.getElementById("sp-cf-status"),

      theme: document.getElementById("set-theme"),
      view: document.getElementById("set-view"),
      autoFitRows: document.getElementById("set-autofit-rows"),
      pageSizeField: document.getElementById("sp-pagesize-field"),
      pageSize: document.getElementById("set-pagesize"),
      pageSizeVal: document.getElementById("set-pagesize-val"),
      linger: document.getElementById("set-linger"),
      autoSwitch: document.getElementById("set-autoswitch"),
      singlePage: document.getElementById("set-singlepage"),
      onlineLogo: document.getElementById("set-online-logo")
    };

    let open = false;
    let selectedMode = "widget";
    let selectedSbEdge = "left";
    let selectedLayer = "normal";
    let opacityBeforeOpen = 0.96;
    let sidebarBeforeOpen = null;
    let selectedTaskbarBtnX = -1;
    let taskbarBeforeOpen = null;

    function setSelectedMode(mode) {
      selectedMode = mode === "sidebar" ? "sidebar" : "widget";
      el.modeBtns.forEach((b) => {
        b.classList.toggle("is-active", b.dataset.mode === selectedMode);
      });
      if (el.widgetSection) el.widgetSection.classList.toggle("is-hidden", selectedMode === "sidebar");
      if (el.sidebarSection) el.sidebarSection.classList.toggle("is-hidden", selectedMode !== "sidebar");
    }

    function setSelectedSbEdge(edge) {
      selectedSbEdge = edge === "right" ? "right" : "left";
      el.sbEdgeBtns.forEach((b) => {
        b.classList.toggle("is-active", b.dataset.sbEdge === selectedSbEdge);
      });
    }

    function setActiveTab(tabName) {
      el.tabs.forEach((t) => {
        const active = t.dataset.tab === tabName;
        t.classList.toggle("is-active", active);
        t.setAttribute("aria-selected", String(active));
      });
      el.panes.forEach((p) => {
        p.classList.toggle("is-active", p.dataset.pane === tabName);
      });
    }

    function setSelectedLayer(layer) {
      selectedLayer = layer === "bottom" || layer === "topmost" ? layer : "normal";
      el.layerBtns.forEach((b) => {
        b.classList.toggle("is-active", b.dataset.layer === selectedLayer);
      });
    }

    function updateAutoFitRowsVisibility() {
      if (!el.pageSizeField || !el.autoFitRows) return;
      el.pageSizeField.classList.toggle("is-hidden", Boolean(el.autoFitRows.checked));
    }

    function updateTaskbarPosVisibility() {
      const show = !el.sbHandle || Boolean(el.sbHandle.checked);
      if (el.sbBtnPosField) el.sbBtnPosField.classList.toggle("is-hidden", !show);
      if (el.sbBtnLockRow) el.sbBtnLockRow.classList.toggle("is-hidden", !show);
    }

    function renderTaskbarPosControl(offsetDip, currentDip, maxDip) {
      const safeMax = Math.max(100, Number.isFinite(maxDip) ? Math.round(maxDip) : 1400);
      selectedTaskbarBtnX = Number.isFinite(offsetDip) && offsetDip >= 0 ? Math.round(offsetDip) : -1;
      const sliderVal = selectedTaskbarBtnX >= 0
        ? Math.max(0, Math.min(safeMax, selectedTaskbarBtnX))
        : Math.max(0, Math.min(safeMax, Number.isFinite(currentDip) ? Math.round(currentDip) : 12));
      if (el.sbBtnX) {
        el.sbBtnX.max = String(safeMax);
        el.sbBtnX.value = String(sliderVal);
      }
      if (el.sbBtnXVal) {
        el.sbBtnXVal.textContent = selectedTaskbarBtnX >= 0 ? `距左 ${selectedTaskbarBtnX} px` : "自动适配";
      }
    }

    function syncWindowBounds(ws) {
      if (!ws) return;
      if (Number.isFinite(ws.x)) el.winX.value = String(Math.round(ws.x));
      if (Number.isFinite(ws.y)) el.winY.value = String(Math.round(ws.y));
      if (Number.isFinite(ws.width)) el.winW.value = String(Math.round(ws.width));
      if (Number.isFinite(ws.height)) el.winH.value = String(Math.round(ws.height));
      if (el.sbW && Number.isFinite(ws.sidebarWidth)) el.sbW.value = String(Math.round(ws.sidebarWidth));
      if (el.sbH && Number.isFinite(ws.sidebarHeight)) el.sbH.value = String(Math.round(ws.sidebarHeight));
      if (Number.isFinite(ws.sidebarButtonX) || Number.isFinite(ws.sidebarButtonMaxX)) {
        renderTaskbarPosControl(ws.sidebarButtonX, ws.sidebarButtonCurrentX, ws.sidebarButtonMaxX);
      }
      if (el.sbBtnLock && typeof ws.sidebarButtonLocked === "boolean") {
        el.sbBtnLock.checked = ws.sidebarButtonLocked;
      }
      if (ws.dataDir) el.dataPath.textContent = ws.dataDir;
      if (el.appVersion && ws.appVersion) el.appVersion.textContent = `v${ws.appVersion}`;
    }

    function populateFromCurrent() {
      const cfg = opts.getConfig();
      const ws = opts.getWindowState();

      setSelectedMode(ws.displayMode || cfg.displayMode || "widget");
      setSelectedSbEdge(ws.sidebarEdge || cfg.sidebarEdge || "left");
      syncWindowBounds(ws);
      if (el.sbW && !el.sbW.value) el.sbW.value = String(Math.max(520, Number(cfg.sidebarWidth) || 760));
      if (el.sbH && el.sbH.value === "") el.sbH.value = String(Math.max(0, Number(cfg.sidebarHeight) || 0));
      sidebarBeforeOpen = {
        edge: selectedSbEdge,
        width: parseInt(el.sbW && el.sbW.value, 10) || 760,
        height: parseInt(el.sbH && el.sbH.value, 10) || 0
      };
      if (el.sbHandle) el.sbHandle.checked = (ws.sidebarShowEdgeHandle ?? cfg.sidebarShowEdgeHandle) !== false;
      if (el.sbBtnLock) el.sbBtnLock.checked = Boolean(ws.sidebarButtonLocked ?? cfg.sidebarButtonLocked);
      renderTaskbarPosControl(
        Number.isFinite(ws.sidebarButtonX) ? ws.sidebarButtonX : (Number.isFinite(cfg.sidebarButtonX) ? cfg.sidebarButtonX : -1),
        ws.sidebarButtonCurrentX,
        ws.sidebarButtonMaxX
      );
      taskbarBeforeOpen = {
        offsetDip: selectedTaskbarBtnX,
        locked: Boolean(el.sbBtnLock && el.sbBtnLock.checked)
      };
      updateTaskbarPosVisibility();
      if (el.sbAutoHide) el.sbAutoHide.checked = (ws.sidebarAutoHide ?? cfg.sidebarAutoHide) !== false;
      const op = Number.isFinite(ws.opacity) ? ws.opacity : Number(cfg.windowOpacity ?? 0.96);
      opacityBeforeOpen = op;
      const opPct = Math.round(Math.max(0.5, Math.min(1, op)) * 100);
      el.opacity.value = String(opPct);
      el.opacityVal.textContent = `${opPct}%`;

      setSelectedLayer(ws.layer || cfg.windowLayer || "normal");
      el.lock.checked = Boolean(ws.locked ?? cfg.lockPosition);
      el.taskbar.checked = Boolean(ws.showInTaskbar ?? cfg.showInTaskbar);
      el.autoStart.checked = Boolean(ws.autoStart ?? cfg.autoStart);

      el.airport.value = String(cfg.airportCode || "PEK").toUpperCase();
      el.airportName.value = String(cfg.airportName || "");
      el.apiKey.value = String(cfg.apiKey || "");
      el.apiKey.type = "password";
      el.toggleKeyBtn.textContent = "显示";
      el.refresh.value = String(Math.max(30, Number(cfg.refreshIntervalSeconds) || 300));
      if (el.directConnect) el.directConnect.checked = cfg.directConnect !== false;
      if (el.cfIps) el.cfIps.value = String(cfg.preferredCloudflareIps || "");
      if (el.cfStatus) {
        el.cfStatus.textContent = "仅对本软件内 AirLabs / 香港机场生效；优选 IP 若超时或失效会自动无缝回退系统 DNS。";
      }
      if (el.probeCfBtn) {
        el.probeCfBtn.disabled = false;
        el.probeCfBtn.textContent = "一键测速优选";
      }

      el.theme.value = cfg.theme === "splitflap" ? "splitflap" : "hkg";
      el.view.value = cfg.defaultView === "arr" ? "arr" : "dep";
      if (el.autoFitRows) el.autoFitRows.checked = cfg.autoFitRows !== false;
      const ps = Math.max(5, Math.min(28, Number(cfg.pageSize) || 9));
      el.pageSize.value = String(ps);
      el.pageSizeVal.textContent = `${ps} 行`;
      updateAutoFitRowsVisibility();
      el.linger.value = String(Math.max(0, Number(cfg.departedLingerSeconds ?? 30)));
      el.autoSwitch.value = String(Math.max(0, Number(cfg.autoSwitchViewSeconds) || 0));
      el.singlePage.checked = cfg.singlePageMode !== false;
      el.onlineLogo.checked = cfg.allowOnlineAirlineLogoFallback !== false;
      if (el.autoUpdate) el.autoUpdate.checked = (ws.autoCheckUpdates ?? cfg.autoCheckUpdates) !== false;
      if (el.appVersion && ws.appVersion) el.appVersion.textContent = `v${ws.appVersion}`;
    }

    function collectFormSettings() {
      const code = String(el.airport.value || "").trim().toUpperCase().replace(/[^A-Z0-9]/g, "").slice(0, 3) || "PEK";
      const pageSize = Math.max(5, Math.min(28, parseInt(el.pageSize.value, 10) || 9));
      const refreshSec = Math.max(30, Math.min(3600, parseInt(el.refresh.value, 10) || 300));
      const lingerSec = Math.max(0, Math.min(300, parseInt(el.linger.value, 10) || 0));
      const autoSwitchSec = Math.max(0, Math.min(600, parseInt(el.autoSwitch.value, 10) || 0));
      const opacity = Math.max(0.5, Math.min(1, (parseInt(el.opacity.value, 10) || 96) / 100));

      const winW = Math.max(520, parseInt(el.winW.value, 10) || 960);
      const winH = Math.max(280, parseInt(el.winH.value, 10) || 520);
      const winX = parseInt(el.winX.value, 10);
      const winY = parseInt(el.winY.value, 10);
      const sbW = Math.max(520, Math.min(1800, parseInt(el.sbW && el.sbW.value, 10) || 760));
      const rawSbH = parseInt(el.sbH && el.sbH.value, 10);
      const sbH = Number.isFinite(rawSbH) && rawSbH > 0 ? Math.max(280, Math.min(2160, rawSbH)) : 0;

      const out = {
        displayMode: selectedMode,
        sidebarEdge: selectedSbEdge,
        sidebarWidth: sbW,
        sidebarHeight: sbH,
        sidebarAutoHide: Boolean(el.sbAutoHide && el.sbAutoHide.checked),
        sidebarShowEdgeHandle: Boolean(el.sbHandle && el.sbHandle.checked),
        sidebarButtonX: selectedTaskbarBtnX,
        sidebarButtonLocked: Boolean(el.sbBtnLock && el.sbBtnLock.checked),
        airportCode: code,
        airportName: String(el.airportName.value || "").trim(),
        provider: "airlabs",
        apiKey: String(el.apiKey.value || "").trim(),
        customApiUrl: String((opts.getConfig() && opts.getConfig().customApiUrl) || "").trim(),
        refreshIntervalSeconds: refreshSec,
        directConnect: el.directConnect ? Boolean(el.directConnect.checked) : true,
        preferredCloudflareIps: el.cfIps ? String(el.cfIps.value || "").trim() : "",
        theme: el.theme.value === "splitflap" ? "splitflap" : "hkg",
        defaultView: el.view.value === "arr" ? "arr" : "dep",
        autoFitRows: el.autoFitRows ? Boolean(el.autoFitRows.checked) : true,
        pageSize,
        departedLingerSeconds: lingerSec,
        autoSwitchViewSeconds: autoSwitchSec,
        singlePageMode: Boolean(el.singlePage.checked),
        allowOnlineAirlineLogoFallback: Boolean(el.onlineLogo.checked),
        windowWidth: winW,
        windowHeight: winH,
        windowOpacity: Number(opacity.toFixed(2)),
        windowLayer: selectedLayer,
        lockPosition: Boolean(el.lock.checked),
        showInTaskbar: Boolean(el.taskbar.checked),
        autoStart: Boolean(el.autoStart.checked),
        autoCheckUpdates: el.autoUpdate ? Boolean(el.autoUpdate.checked) : true
      };
      if (Number.isFinite(winX)) out.windowX = winX;
      if (Number.isFinite(winY)) out.windowY = winY;
      return out;
    }

    function openPanel(initialTab) {
      populateFromCurrent();
      if (initialTab) setActiveTab(initialTab);
      open = true;
      el.backdrop.classList.add("is-open");
      el.backdrop.setAttribute("aria-hidden", "false");
      if (opts.onOpenChange) opts.onOpenChange(true);
    }

    function closePanel(restorePreview) {
      if (!open) return;
      open = false;
      el.backdrop.classList.remove("is-open");
      el.backdrop.setAttribute("aria-hidden", "true");
      if (opts.onOpenChange) opts.onOpenChange(false);
      if (restorePreview && opts.onPreviewOpacity) {
        opts.onPreviewOpacity(opacityBeforeOpen);
      }
      if (restorePreview && sidebarBeforeOpen && opts.onPreviewSidebar) {
        const ws = opts.getWindowState();
        if (ws && ws.displayMode === "sidebar") {
          opts.onPreviewSidebar(sidebarBeforeOpen);
        }
      }
      if (restorePreview && taskbarBeforeOpen && opts.onPreviewTaskbarButton) {
        const ws = opts.getWindowState();
        if (ws && ws.displayMode === "sidebar") {
          opts.onPreviewTaskbarButton(taskbarBeforeOpen);
        }
      }
    }

    /* 选项卡切换 */
    el.tabs.forEach((btn) => {
      btn.addEventListener("click", () => setActiveTab(btn.dataset.tab));
    });

    /* 显示形态模式切换（小组件 / 弹出侧边栏） */
    el.modeBtns.forEach((btn) => {
      btn.addEventListener("click", () => setSelectedMode(btn.dataset.mode));
    });

    /* 侧边栏停靠方向切换与尺寸实时预览 */
    function previewSidebarIfActive() {
      const ws = opts.getWindowState();
      if (!ws || ws.displayMode !== "sidebar" || !opts.onPreviewSidebar) return;
      const w = Math.max(520, Math.min(1800, parseInt(el.sbW && el.sbW.value, 10) || 760));
      const rawH = parseInt(el.sbH && el.sbH.value, 10);
      const h = Number.isFinite(rawH) && rawH > 0 ? Math.max(280, Math.min(2160, rawH)) : 0;
      if (el.sbW) el.sbW.value = String(w);
      if (el.sbH) el.sbH.value = String(h);
      opts.onPreviewSidebar({ edge: selectedSbEdge, width: w, height: h });
    }

    el.sbEdgeBtns.forEach((btn) => {
      btn.addEventListener("click", () => {
        setSelectedSbEdge(btn.dataset.sbEdge);
        previewSidebarIfActive();
      });
    });

    el.sbSizeChips.forEach((chip) => {
      chip.addEventListener("click", () => {
        const parts = String(chip.dataset.sbSize || "").split("x").map((n) => parseInt(n, 10));
        if (parts.length === 2 && Number.isFinite(parts[0]) && Number.isFinite(parts[1])) {
          if (el.sbW) el.sbW.value = String(parts[0]);
          if (el.sbH) el.sbH.value = String(parts[1]);
          previewSidebarIfActive();
        }
      });
    });

    [el.sbW, el.sbH].forEach((input) => {
      if (!input) return;
      input.addEventListener("change", previewSidebarIfActive);
    });

    if (el.resetSidebarBtn) {
      el.resetSidebarBtn.addEventListener("click", () => {
        if (el.sbW) el.sbW.value = "760";
        if (el.sbH) el.sbH.value = "0";
        previewSidebarIfActive();
      });
    }

    /* 任务栏按钮显示开关、预设定位与实时拖动滑块 */
    if (el.sbHandle) {
      el.sbHandle.addEventListener("change", updateTaskbarPosVisibility);
    }

    el.tbPresetChips.forEach((chip) => {
      chip.addEventListener("click", () => {
        const preset = chip.dataset.tbPreset || "auto";
        if (preset === "auto") {
          selectedTaskbarBtnX = -1;
          if (el.sbBtnXVal) el.sbBtnXVal.textContent = "自动适配";
        }
        if (opts.onPreviewTaskbarButton) {
          opts.onPreviewTaskbarButton({
            preset,
            locked: Boolean(el.sbBtnLock && el.sbBtnLock.checked)
          });
        }
      });
    });

    if (el.sbBtnX) {
      el.sbBtnX.addEventListener("input", () => {
        const val = Math.max(0, parseInt(el.sbBtnX.value, 10) || 0);
        selectedTaskbarBtnX = val;
        if (el.sbBtnXVal) el.sbBtnXVal.textContent = `距左 ${val} px`;
        if (opts.onPreviewTaskbarButton) {
          opts.onPreviewTaskbarButton({
            offsetDip: val,
            locked: Boolean(el.sbBtnLock && el.sbBtnLock.checked)
          });
        }
      });
    }

    /* 快捷尺寸预设 */
    el.sizeChips.forEach((chip) => {
      chip.addEventListener("click", () => {
        const val = chip.dataset.size;
        if (val === "fullscreen") {
          if (opts.onToggleFullscreen) opts.onToggleFullscreen();
          return;
        }
        const parts = val.split("x").map((n) => parseInt(n, 10));
        if (parts.length === 2 && Number.isFinite(parts[0]) && Number.isFinite(parts[1])) {
          el.winW.value = String(parts[0]);
          el.winH.value = String(parts[1]);
          if (opts.onPreviewBounds) {
            opts.onPreviewBounds({
              x: parseInt(el.winX.value, 10),
              y: parseInt(el.winY.value, 10),
              width: parts[0],
              height: parts[1]
            });
          }
        }
      });
    });

    /* 精确 X/Y/W/H 输入变化即时预览 */
    [el.winX, el.winY, el.winW, el.winH].forEach((input) => {
      input.addEventListener("change", () => {
        if (!opts.onPreviewBounds) return;
        const w = Math.max(520, parseInt(el.winW.value, 10) || 960);
        const h = Math.max(280, parseInt(el.winH.value, 10) || 520);
        const x = parseInt(el.winX.value, 10);
        const y = parseInt(el.winY.value, 10);
        el.winW.value = String(w);
        el.winH.value = String(h);
        opts.onPreviewBounds({ x, y, width: w, height: h });
      });
    });

    /* 透明度实时预览 */
    el.opacity.addEventListener("input", () => {
      const pct = parseInt(el.opacity.value, 10) || 96;
      el.opacityVal.textContent = `${pct}%`;
      if (opts.onPreviewOpacity) opts.onPreviewOpacity(pct / 100);
    });

    /* 桌面层级分段按钮 */
    el.layerBtns.forEach((btn) => {
      btn.addEventListener("click", () => setSelectedLayer(btn.dataset.layer));
    });

    /* 常用机场快捷选片 */
    el.airportChips.forEach((chip) => {
      chip.addEventListener("click", () => {
        el.airport.value = chip.dataset.airport;
        el.airportName.value = "";
      });
    });

    /* API Key 显示/隐藏 */
    el.toggleKeyBtn.addEventListener("click", () => {
      const hidden = el.apiKey.type === "password";
      el.apiKey.type = hidden ? "text" : "password";
      el.toggleKeyBtn.textContent = hidden ? "隐藏" : "显示";
    });

    /* 行数自适应开关与滑块读数 */
    if (el.autoFitRows) {
      el.autoFitRows.addEventListener("change", updateAutoFitRowsVisibility);
    }
    el.pageSize.addEventListener("input", () => {
      el.pageSizeVal.textContent = `${el.pageSize.value} 行`;
    });

    /* 重置位置与大小、立即刷新、打开目录 */
    el.resetBoundsBtn.addEventListener("click", () => {
      if (opts.onResetBounds) opts.onResetBounds();
    });
    el.refreshNowBtn.addEventListener("click", () => {
      if (opts.onRefreshNow) opts.onRefreshNow();
    });
    if (el.probeCfBtn) {
      el.probeCfBtn.addEventListener("click", () => {
        if (!opts.onProbeCloudflareIps) return;
        el.probeCfBtn.disabled = true;
        el.probeCfBtn.textContent = "测速中...";
        if (el.cfStatus) el.cfStatus.textContent = "正在并发探测 Cloudflare 官方边缘节点 TLS 握手延迟（零 API 额度消耗）...";
        opts.onProbeCloudflareIps();
      });
    }
    el.openFolderBtn.addEventListener("click", () => {
      if (opts.onOpenDataFolder) opts.onOpenDataFolder();
    });
    if (el.checkUpdateBtn) {
      el.checkUpdateBtn.addEventListener("click", () => {
        if (!opts.onCheckForUpdates) return;
        el.checkUpdateBtn.disabled = true;
        el.checkUpdateBtn.textContent = "检查中…";
        if (el.updateStatus) el.updateStatus.textContent = "正在连接 GitHub Releases 检查最新版本…";
        opts.onCheckForUpdates();
      });
    }

    /* 关闭 / 取消 / 恢复默认 / 保存并应用 */
    el.closeBtn.addEventListener("click", () => closePanel(true));
    el.cancelBtn.addEventListener("click", () => closePanel(true));
    el.backdrop.addEventListener("pointerdown", (e) => {
      if (e.target === el.backdrop) closePanel(true);
    });

    el.saveBtn.addEventListener("click", () => {
      const next = collectFormSettings();
      try {
        global.localStorage.setItem(BROWSER_SETTINGS_KEY, JSON.stringify(next));
      } catch (_) {
        /* 忽略存储受限 */
      }
      opacityBeforeOpen = next.windowOpacity;
      if (opts.onSave) opts.onSave(next);
      closePanel(false);
    });

    el.resetAllBtn.addEventListener("click", () => {
      try {
        global.localStorage.removeItem(BROWSER_SETTINGS_KEY);
      } catch (_) {
        /* 忽略 */
      }
      if (opts.onResetAll) opts.onResetAll();
      populateFromCurrent();
    });

    function onCloudflareProbeResult(res) {
      if (el.probeCfBtn) {
        el.probeCfBtn.disabled = false;
        el.probeCfBtn.textContent = "一键测速优选";
      }
      if (!res || !res.ok || !Array.isArray(res.items) || res.items.length === 0) {
        if (el.cfStatus) el.cfStatus.textContent = "未测得可用优选节点，已保持默认系统 DNS（请检查当前网络连接）。";
        return;
      }
      if (el.cfIps && res.recommended) {
        el.cfIps.value = res.recommended;
      }
      const summary = res.items.map((x) => `${x.ip} (${x.ms}ms)`).join(" · ");
      if (el.cfStatus) {
        el.cfStatus.textContent = `已自动填入最快节点：${summary}，点击「保存并应用」即可生效。`;
      }
    }

    function onUpdateCheckResult(res) {
      if (el.checkUpdateBtn) {
        el.checkUpdateBtn.disabled = false;
        el.checkUpdateBtn.textContent = res && res.hasUpdate ? `查看 v${res.latestVersion}` : "检查更新";
      }
      if (!el.updateStatus) return;
      if (!res) return;
      if (!res.ok && res.error) {
        el.updateStatus.textContent = res.error;
      } else if (res.hasUpdate) {
        el.updateStatus.textContent = `发现新版本 v${res.latestVersion}，点击右侧按钮查看更新内容并一键升级`;
      } else if (res.noReleaseYet) {
        el.updateStatus.textContent = `当前已是最新版本 v${res.currentVersion}（暂未发布线上更新）`;
      } else {
        el.updateStatus.textContent = `当前已是最新版本 v${res.currentVersion}`;
      }
    }

    return {
      open: openPanel,
      close: closePanel,
      isOpen: () => open,
      syncWindowBounds,
      onCloudflareProbeResult,
      onUpdateCheckResult
    };
  }

  function loadBrowserSavedSettings() {
    try {
      const raw = global.localStorage.getItem(BROWSER_SETTINGS_KEY);
      if (!raw) return null;
      const parsed = JSON.parse(raw);
      return parsed && typeof parsed === "object" ? parsed : null;
    } catch (_) {
      return null;
    }
  }

  global.FIDS_SETTINGS = {
    createSettingsPanel,
    loadBrowserSavedSettings
  };
})(window);
