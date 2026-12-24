/**
 * 高性能增量渲染器 + 零空闲开销弹簧引擎 + 按需性能监测 HUD
 * - 固定行 DOM 节点池（启动时按 pageSize 一次性创建，严禁整表重建）
 * - 字段级 Diff：仅更新文本或样式真正变化的单元格，并统计本次刷新 Diff 命中数
 * - 航司真实离线方标采用三级降级：本地 data/airlines/*.png → 可选在线图床 → 无图纯文字
 * - 性能面板默认关闭（关闭时不运行 FPS rAF 循环）
 */
(function (global) {
  "use strict";

  const DICT = global.FIDS_DICT;
  const prefersReducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

  const STATUS_META = {
    scheduled:     { zh: "计划",       cls: "status-normal" },
    departed:      { zh: "已起飞",     cls: "status-normal" },
    inflight:      { zh: "飞行中",     cls: "status-normal" },
    landed:        { zh: "已到达",     cls: "status-normal" },
    boarding_soon: { zh: "预备登机",   cls: "status-prep" },
    boarding:      { zh: "正在登机",   cls: "status-boarding" },
    final:         { zh: "催促登机",   cls: "status-final" },
    gate_closed:   { zh: "登机口关闭", cls: "status-closed" },
    delayed:       { zh: "延误",       cls: "status-delay" },
    diverted:      { zh: "备降",       cls: "status-diverted" },
    cancelled:     { zh: "取消",       cls: "status-cancel" }
  };

  const WEEKDAYS = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];

  function pad2(n) {
    return String(n).padStart(2, "0");
  }

  function formatHMS(tsOrDate) {
    if (!tsOrDate) return "—";
    const d = tsOrDate instanceof Date ? tsOrDate : new Date(tsOrDate);
    if (Number.isNaN(d.getTime())) return "—";
    return `${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
  }

  /* =====================================================================
   * 轻量 Apple 风格弹簧引擎（静止自动停止 rAF，保证空闲 CPU ≈ 0%）
   * ===================================================================== */
  const activeSprings = new Set();
  let springRaf = 0;
  let lastSpringTs = 0;

  function createSpring(initialValue, onUpdate) {
    return {
      value: initialValue,
      target: initialValue,
      velocity: 0,
      damping: 1.0,
      response: 0.30,
      epsilon: 0.005,
      onUpdate,
      setImmediate(v) {
        this.value = v;
        this.target = v;
        this.velocity = 0;
        activeSprings.delete(this);
        this.onUpdate(v);
      },
      animateTo(target, opts) {
        this.target = target;
        if (opts && opts.damping !== undefined) this.damping = opts.damping;
        if (opts && opts.response !== undefined) this.response = opts.response;
        if (opts && opts.velocity !== undefined) this.velocity = opts.velocity;
        if (opts && opts.epsilon !== undefined) this.epsilon = opts.epsilon;
        if (prefersReducedMotion.matches || document.hidden) {
          this.setImmediate(target);
          return;
        }
        activeSprings.add(this);
        ensureSpringLoop();
      }
    };
  }

  function stepSprings(ts) {
    if (!lastSpringTs) lastSpringTs = ts;
    const dt = Math.min(0.032, (ts - lastSpringTs) / 1000);
    lastSpringTs = ts;
    for (const s of Array.from(activeSprings)) {
      const omega = (2 * Math.PI) / s.response;
      const accel = -(omega * omega) * (s.value - s.target) - 2 * s.damping * omega * s.velocity;
      s.velocity += accel * dt;
      s.value += s.velocity * dt;
      if (Math.abs(s.value - s.target) < s.epsilon && Math.abs(s.velocity) < s.epsilon * 2) {
        s.value = s.target;
        s.velocity = 0;
        activeSprings.delete(s);
      }
      s.onUpdate(s.value);
    }
    if (activeSprings.size > 0 && !document.hidden) {
      springRaf = requestAnimationFrame(stepSprings);
    } else {
      springRaf = 0;
      lastSpringTs = 0;
    }
  }

  function ensureSpringLoop() {
    if (!springRaf && activeSprings.size > 0 && !document.hidden) {
      lastSpringTs = 0;
      springRaf = requestAnimationFrame(stepSprings);
    }
  }

  function pauseSprings() {
    if (springRaf) {
      cancelAnimationFrame(springRaf);
      springRaf = 0;
      lastSpringTs = 0;
    }
  }

  function project(v, d) {
    const rate = d || 0.992;
    return (v / 1000) * rate / (1 - rate);
  }

  function rubberband(over, dim, c) {
    const k = c || 0.55;
    return (over * dim * k) / (dim + k * Math.abs(over));
  }

  /**
   * Apple WWDC 2018 临界阻尼弹簧解析采样（dampingRatio = 1.0, response = T 秒）：
   * 闭式解 x(t) = 1 - (1 + ωt)·e^(-ωt)，ω = 2π / response。
   * 预采样为 28 段 WAAPI 关键帧（easing: "linear"），100% 跑在 GPU 合成线程：
   * - 零速度平滑起手 + 连续物理惯性 + 指数级柔和落定，彻底消除通用 cubic-bezier 的机械起跳感
   * - 结束即由 fill: "backwards" 自动释放，空闲 CPU 占用严格为 0%
   */
  const APPLE_SPRING_SETTLE_CYCLES = 7.6; // ω·t = 7.6 对应 99.6% 物理收敛

  function appleSpringDurationMs(responseSec) {
    return Math.round((responseSec * APPLE_SPRING_SETTLE_CYCLES / (2 * Math.PI)) * 1000);
  }

  function sampleAppleCriticallyDamped(u) {
    if (u <= 0) return 0;
    if (u >= 1) return 1;
    const wt = u * APPLE_SPRING_SETTLE_CYCLES;
    const norm = 1 - (1 + APPLE_SPRING_SETTLE_CYCLES) * Math.exp(-APPLE_SPRING_SETTLE_CYCLES);
    return (1 - (1 + wt) * Math.exp(-wt)) / norm;
  }

  function buildAppleSpringFrames(cfg) {
    const steps = cfg.steps || 28;
    const fromY = cfg.fromY || 0;
    const toY = cfg.toY || 0;
    const fromScale = cfg.fromScale === undefined ? 1 : cfg.fromScale;
    const toScale = cfg.toScale === undefined ? 1 : cfg.toScale;
    const fromOpacity = cfg.fromOpacity === undefined ? 0 : cfg.fromOpacity;
    const toOpacity = cfg.toOpacity === undefined ? 1 : cfg.toOpacity;
    const opacityLead = cfg.opacityLead || 1;
    const hasTransform = fromY !== toY || fromScale !== toScale;

    const frames = new Array(steps + 1);
    for (let i = 0; i <= steps; i++) {
      const u = i / steps;
      const p = sampleAppleCriticallyDamped(u);
      const opP = opacityLead === 1
        ? p
        : sampleAppleCriticallyDamped(Math.min(1, u * opacityLead));
      const opacity = fromOpacity + (toOpacity - fromOpacity) * opP;
      const frame = { opacity: Number(opacity.toFixed(4)) };
      if (hasTransform) {
        const y = fromY + (toY - fromY) * p;
        if (fromScale === 1 && toScale === 1) {
          frame.transform = `translate3d(0, ${y.toFixed(2)}px, 0)`;
        } else {
          const sc = fromScale + (toScale - fromScale) * p;
          frame.transform = `translate3d(0, ${y.toFixed(2)}px, 0) scale(${sc.toFixed(4)})`;
        }
      }
      frames[i] = frame;
    }
    return frames;
  }

  const APPLE_FRAMES = {
    rowSwitchIn: buildAppleSpringFrames({ fromY: 12, toY: 0, fromOpacity: 0, toOpacity: 1, opacityLead: 1.18 }),
    rowApiIn: buildAppleSpringFrames({ fromY: 9, toY: 0, fromOpacity: 0, toOpacity: 1, opacityLead: 1.18 }),
    rowFadeOut: buildAppleSpringFrames({ fromY: 0, toY: -4, fromOpacity: 1, toOpacity: 0, steps: 22 }),
    headFromSettingsIn: buildAppleSpringFrames({ fromOpacity: 0.32, toOpacity: 1 }),
    headSoftIn: buildAppleSpringFrames({ fromOpacity: 0.62, toOpacity: 1 }),
    emptyEnter: buildAppleSpringFrames({ fromY: 10, toY: 0, fromScale: 0.985, toScale: 1, fromOpacity: 0, toOpacity: 1, opacityLead: 1.15 }),
    emptyEnterReduced: buildAppleSpringFrames({ fromOpacity: 0, toOpacity: 1 }),
    emptyExit: buildAppleSpringFrames({ fromY: 0, toY: 0, fromScale: 1, toScale: 0.985, fromOpacity: 1, toOpacity: 0 }),
    emptyExitReduced: buildAppleSpringFrames({ fromOpacity: 1, toOpacity: 0 }),
    reducedFadeIn: buildAppleSpringFrames({ fromOpacity: 0, toOpacity: 1 }),
    reducedFadeOut: buildAppleSpringFrames({ fromOpacity: 1, toOpacity: 0 })
  };

  const APPLE_DURATIONS = {
    rowSwitchIn: appleSpringDurationMs(0.56),   // damping 1.0, response 0.56s ≈ 677ms
    rowApiIn: appleSpringDurationMs(0.50),      // damping 1.0, response 0.50s ≈ 605ms
    rowFadeOut: appleSpringDurationMs(0.28),    // damping 1.0, response 0.28s ≈ 339ms
    headIn: appleSpringDurationMs(0.42),        // damping 1.0, response 0.42s ≈ 508ms
    emptyEnter: appleSpringDurationMs(0.42),    // damping 1.0, response 0.42s ≈ 508ms
    emptyExit: appleSpringDurationMs(0.32),     // damping 1.0, response 0.32s ≈ 387ms
    reducedIn: appleSpringDurationMs(0.38),     // damping 1.0, response 0.38s ≈ 460ms
    reducedOut: appleSpringDurationMs(0.22)     // damping 1.0, response 0.22s ≈ 266ms
  };

  /* =====================================================================
   * 增量大屏渲染器工厂
   * ===================================================================== */
  function createRenderer(config) {
    let pageSize = Math.max(5, Math.min(32, Number(config.pageSize) || 9));
    let maxScrollRows = Math.max(10, Math.min(100, Number(config.maxScrollRows) || 44));
    let renderSlots = config.singlePageMode !== false ? maxScrollRows : pageSize;

    const el = {
      screen: document.getElementById("fids-screen"),
      topbar: document.getElementById("fids-topbar"),
      colhead: document.getElementById("fids-colhead"),
      airportLogo: document.getElementById("airport-logo"),
      airportName: document.getElementById("airport-name"),
      demoBadge: document.getElementById("demo-badge"),
      offlineBadge: document.getElementById("offline-badge"),
      pausedBadge: document.getElementById("paused-badge"),
      viewSubtitle: document.getElementById("view-subtitle"),
      segTrack: document.getElementById("seg-track"),
      segThumb: document.getElementById("seg-thumb"),
      segDep: document.getElementById("seg-dep"),
      segArr: document.getElementById("seg-arr"),
      btnSettings: document.getElementById("btn-settings"),
      btnLock: document.getElementById("btn-lock"),
      btnPin: document.getElementById("btn-pin"),
      btnFullscreen: document.getElementById("btn-fullscreen"),
      btnHide: document.getElementById("btn-hide"),
      btnClose: document.getElementById("btn-close"),
      clockHm: document.getElementById("clock-hm"),
      clockS: document.getElementById("clock-s"),
      dateText: document.getElementById("fids-date"),
      pageSep: document.getElementById("page-sep"),
      pageIndicator: document.getElementById("page-indicator"),
      offlineBanner: document.getElementById("offline-banner"),
      offlineDetail: document.getElementById("offline-detail"),
      offlineRetry: document.getElementById("offline-retry"),
      colRoute: document.getElementById("col-route"),
      colGate: document.getElementById("col-gate"),
      rowsContainer: document.getElementById("flight-rows"),
      emptyOverlay: document.getElementById("empty-overlay"),
      emptyTitle: document.getElementById("empty-title"),
      emptySub: document.getElementById("empty-sub"),
      perfHud: document.getElementById("perf-hud"),
      hudTheme: document.getElementById("hud-theme"),
      hudFps: document.getElementById("hud-fps"),
      hudHeap: document.getElementById("hud-heap"),
      hudLatency: document.getElementById("hud-latency"),
      hudDiff: document.getElementById("hud-diff"),
      hudCount: document.getElementById("hud-count"),
      hudUpdated: document.getElementById("hud-updated"),
      hudSource: document.getElementById("hud-source")
    };

    function applyAirportBrand() {
      const fullName = DICT.getAirportFullName(config.airportCode, config.airportName);
      document.title = `${fullName} · 航班动态`;
      if (el.airportName) el.airportName.textContent = fullName;
      if (el.airportLogo) {
        const airportLogoUrl = DICT.resolveAirportLogoUrl(config.airportCode, config.airportLogo);
        if (airportLogoUrl) {
          el.airportLogo.src = airportLogoUrl;
          el.airportLogo.alt = fullName;
          el.airportLogo.classList.remove("is-hidden");
        } else {
          el.airportLogo.classList.add("is-hidden");
          el.airportLogo.removeAttribute("src");
        }
      }
    }

    if (el.airportLogo) {
      el.airportLogo.addEventListener("error", () => {
        el.airportLogo.classList.add("is-hidden");
      });
    }
    applyAirportBrand();

    /* 预建跨午夜分隔条与唯一可复用离场幽灵行（零动态创建/销毁，无内存泄漏） */
    const dayDivider = document.createElement("div");
    dayDivider.className = "day-divider is-hidden";
    dayDivider.textContent = "以下是次日航班";

    const exitGhost = document.createElement("div");
    exitGhost.className = "fids-row exit-ghost-row is-hidden";
    exitGhost.setAttribute("aria-hidden", "true");

    const rowPool = [];
    let prevSnapshots = [];

    function createRowNode(index) {
      const row = document.createElement("div");
      row.className = index % 2 === 1 ? "fids-row fids-row-data is-alt" : "fids-row fids-row-data";

      row.addEventListener("animationend", () => {
        row.classList.remove("anim-next", "anim-prev");
        row.style.animationDelay = "";
      });

      const cStd = document.createElement("div");
      cStd.className = "fids-cell fids-cell-center fids-num time-std col-std";
      const tStd = document.createElement("span");
      tStd.className = "flap-tile";
      cStd.appendChild(tStd);

      const cEtd = document.createElement("div");
      cEtd.className = "fids-cell fids-cell-center fids-num time-etd col-etd";
      const tEtd = document.createElement("span");
      tEtd.className = "flap-tile";
      cEtd.appendChild(tEtd);

      const cNo = document.createElement("div");
      cNo.className = "fids-cell fids-num col-no";
      const tNo = document.createElement("span");
      tNo.className = "flight-code flap-tile";
      cNo.appendChild(tNo);

      const cAir = document.createElement("div");
      cAir.className = "fids-cell col-air";
      const carrierWrap = document.createElement("span");
      carrierWrap.className = "carrier-wrap";
      const logoBox = document.createElement("span");
      logoBox.className = "carrier-logo-box is-hidden";
      const logoImg = document.createElement("img");
      logoImg.className = "carrier-logo-img";
      logoImg.decoding = "async";
      logoImg.alt = "";
      logoImg.addEventListener("error", () => {
        const fallbackUrl = logoImg.dataset.fallbackSrc || "";
        if (fallbackUrl && logoImg.src !== fallbackUrl && navigator.onLine) {
          logoImg.dataset.fallbackSrc = "";
          logoImg.src = fallbackUrl;
          return;
        }
        logoBox.classList.add("is-hidden");
      });
      logoBox.appendChild(logoImg);
      const carrierName = document.createElement("span");
      carrierName.className = "carrier-name";
      carrierWrap.append(logoBox, carrierName);
      cAir.appendChild(carrierWrap);

      const cRoute = document.createElement("div");
      cRoute.className = "fids-cell col-route";
      const cityTxt = document.createElement("span");
      cityTxt.className = "city-name";
      cRoute.appendChild(cityTxt);

      const cGate = document.createElement("div");
      cGate.className = "gate-cell fids-num col-gate";

      const cAcft = document.createElement("div");
      cAcft.className = "fids-cell fids-cell-center fids-num acft-code col-acft";

      const cStatus = document.createElement("div");
      cStatus.className = "status-cell col-status";
      const statusTxt = document.createElement("span");
      statusTxt.className = "status-text status-normal";
      statusTxt.addEventListener("animationend", () => {
        statusTxt.classList.remove("anim-status-change");
      });
      cStatus.appendChild(statusTxt);

      row.append(cStd, cEtd, cNo, cAir, cRoute, cGate, cAcft, cStatus);
      return {
        row, tStd, tEtd, tNo, logoBox, logoImg, carrierName, cityTxt, cGate, cAcft, statusTxt
      };
    }

    function computeIdealRowHeight() {
      const w = Math.max(520, window.innerWidth || 960);
      return Math.max(38, Math.min(64, Math.round(28 + w * 0.02)));
    }

    function syncRowPoolSize(nextPoolSize) {
      const target = Math.max(5, Math.min(100, Number(nextPoolSize) || 44));
      while (rowPool.length < target) {
        const item = createRowNode(rowPool.length);
        el.rowsContainer.insertBefore(item.row, dayDivider);
        rowPool.push(item);
        prevSnapshots.push(null);
      }
      while (rowPool.length > target) {
        const popped = rowPool.pop();
        if (popped && popped.row.parentNode) popped.row.parentNode.removeChild(popped.row);
        prevSnapshots.pop();
      }
      renderSlots = target;
    }

    /**
     * 根据当前窗口/侧边栏高度自适应单行高度与视口可见行数：
     * - 滚动模式（默认）：首屏精准落满整行不截半，下方可平滑向下滚动查看更多航班（上限 44 条）
     * - 分页模式：按视口高度动态决定每页显示行数
     */
    function syncAdaptiveRowPool() {
      const singlePage = config.singlePageMode !== false;
      maxScrollRows = Math.max(10, Math.min(100, Number(config.maxScrollRows) || 44));
      const targetRowH = computeIdealRowHeight();
      const maxRowH = Math.round(targetRowH * 1.24);
      const badgeH = Math.max(22, Math.min(36, Math.round(targetRowH * 0.62)));
      const rowsH = el.rowsContainer ? el.rowsContainer.clientHeight : 0;

      const visibleRows =
        config.autoFitRows !== false && rowsH >= 120
          ? Math.max(5, Math.min(32, Math.round(rowsH / targetRowH)))
          : Math.max(5, Math.min(32, Number(config.pageSize) || 9));

      const exactRowH = rowsH >= 120 ? Math.min(maxRowH, rowsH / visibleRows) : targetRowH;

      if (el.rowsContainer) {
        el.rowsContainer.classList.toggle("is-scrollable", singlePage);
        el.rowsContainer.style.setProperty("--row-h", `${exactRowH.toFixed(2)}px`);
        el.rowsContainer.style.setProperty("--row-max-h", `${maxRowH}px`);
        el.rowsContainer.style.setProperty("--status-badge-h", `${badgeH}px`);
      }

      const prevPageSize = pageSize;
      const prevRenderSlots = renderSlots;
      pageSize = visibleRows;
      const desiredPool = singlePage ? maxScrollRows : visibleRows;
      if (desiredPool !== rowPool.length) {
        syncRowPoolSize(desiredPool);
      } else {
        renderSlots = desiredPool;
      }
      return prevPageSize !== pageSize || prevRenderSlots !== renderSlots;
    }

    el.rowsContainer.appendChild(dayDivider);
    el.rowsContainer.appendChild(exitGhost);
    syncRowPoolSize(renderSlots);
    syncAdaptiveRowPool();

    /* 离场滑出与下方顺位上移动画状态（保证随时可中断、不叠加） */
    let dismissShiftTimer = 0;
    let dismissCleanupTimer = 0;
    let dismissAnimating = false;

    function cancelDismissAnimation() {
      if (dismissShiftTimer) {
        clearTimeout(dismissShiftTimer);
        dismissShiftTimer = 0;
      }
      if (dismissCleanupTimer) {
        clearTimeout(dismissCleanupTimer);
        dismissCleanupTimer = 0;
      }
      dismissAnimating = false;
      exitGhost.classList.add("is-hidden");
      exitGhost.classList.remove("anim-dismiss-left");
      exitGhost.textContent = "";
      for (let i = 0; i < rowPool.length; i++) {
        const r = rowPool[i].row;
        r.classList.remove("anim-shift-up");
        r.style.transition = "";
        r.style.transitionDelay = "";
        r.style.transform = "";
        r.style.opacity = "";
      }
    }

    /* 分段滑块 & HUD 弹簧（无顶栏时安全空操作） */
    function getSegMaxX() {
      if (!el.segTrack || !el.segThumb) return 0;
      return Math.max(0, el.segTrack.clientWidth - 4 - el.segThumb.offsetWidth);
    }

    const thumbSpring = createSpring(0, (x) => {
      if (el.segThumb) {
        el.segThumb.style.transform = `translate3d(${x.toFixed(2)}px, 0, 0)`;
      }
    });

    const hudSpring = createSpring(0, (p) => {
      const clamped = Math.max(0, Math.min(1.04, p));
      const scale = 0.94 + 0.06 * clamped;
      const ty = (1 - Math.min(1, p)) * -4;
      el.perfHud.style.opacity = String(Math.max(0, Math.min(1, p)));
      el.perfHud.style.transform = `translate3d(0, ${ty.toFixed(2)}px, 0) scale(${scale.toFixed(4)})`;
    });

    /* Apple 流体侧边栏内容随动弹簧：与宿主的 DwmFlush VSync 弹簧同步，仅动 GPU transform / opacity，静止彻底清空合成层 */
    let sidebarMotionEdge = "left";
    let pendingSidebarOpenEdge = "";
    let rowCascadeAnims = [];
    let emptyFadeOutAnim = null;
    let fadeOutTimer = 0;
    let pendingBoardCommit = null;
    let lastRolloverIdx = -1;
    let renderedRowCount = 0;

    function cancelEmptyFadeOut() {
      if (emptyFadeOutAnim) {
        const anim = emptyFadeOutAnim;
        emptyFadeOutAnim = null;
        try { anim.cancel(); } catch (_) {}
      }
      if (el.emptyOverlay) {
        el.emptyOverlay.classList.toggle("is-hidden", renderedRowCount > 0);
      }
    }

    function cancelBoardFadeOut(flushCommit) {
      if (fadeOutTimer) {
        clearTimeout(fadeOutTimer);
        fadeOutTimer = 0;
      }
      const commit = pendingBoardCommit;
      pendingBoardCommit = null;
      cancelEmptyFadeOut();
      if (flushCommit && commit) {
        commit();
      }
    }

    function cancelRowCascade() {
      for (let i = 0; i < rowCascadeAnims.length; i++) {
        try { rowCascadeAnims[i].cancel(); } catch (_) {}
      }
      rowCascadeAnims = [];
      for (let i = 0; i < rowPool.length; i++) {
        const r = rowPool[i].row;
        r.classList.remove("anim-next", "anim-prev");
        r.style.animationDelay = "";
      }
    }

    function getVisibleRowRange() {
      const totalSlots = rowPool.length;
      if (totalSlots === 0) return { start: 0, end: 0 };
      const container = el.rowsContainer;
      if (!container || !container.classList.contains("is-scrollable") || container.scrollTop <= 0) {
        return { start: 0, end: Math.min(totalSlots, pageSize + 2) };
      }
      const viewTop = container.scrollTop;
      const viewBottom = viewTop + container.clientHeight;
      let start = -1;
      let end = 0;
      for (let i = 0; i < totalSlots; i++) {
        const row = rowPool[i].row;
        if (!row || row.classList.contains("is-hidden")) continue;
        const top = row.offsetTop;
        const bottom = top + row.offsetHeight;
        if (bottom >= viewTop && top <= viewBottom) {
          if (start === -1) start = i;
          end = i + 1;
        } else if (start !== -1 && top > viewBottom) {
          break;
        }
      }
      if (start === -1) return { start: 0, end: Math.min(totalSlots, pageSize + 2) };
      return { start, end: Math.min(totalSlots, end + 1) };
    }

    function applySidebarContentVisual(p) {
      const targets = [el.colhead, el.rowsContainer];
      if (Math.abs(p - 1) < 0.001 && !activeSprings.has(sidebarContentSpring)) {
        for (let i = 0; i < targets.length; i++) {
          const t = targets[i];
          if (!t) continue;
          t.style.transform = "";
          t.style.opacity = "";
          t.style.transformOrigin = "";
        }
        return;
      }
      const clamped = Math.max(0, Math.min(1.02, p));
      const op = Math.max(0, Math.min(1, 0.25 + 0.75 * clamped));
      if (prefersReducedMotion.matches) {
        for (let i = 0; i < targets.length; i++) {
          const t = targets[i];
          if (!t) continue;
          t.style.transform = "";
          t.style.opacity = String(op);
        }
        return;
      }
      const dir = sidebarMotionEdge === "right" ? 1 : -1;
      const tx = (1 - clamped) * 26 * dir;
      const sc = 0.978 + 0.022 * clamped;
      const origin = sidebarMotionEdge === "right" ? "right bottom" : "left bottom";
      for (let i = 0; i < targets.length; i++) {
        const t = targets[i];
        if (!t) continue;
        t.style.transformOrigin = origin;
        t.style.transform = `translate3d(${tx.toFixed(2)}px, 0, 0) scale(${sc.toFixed(4)})`;
        t.style.opacity = String(op);
      }
    }

    const sidebarContentSpring = createSpring(1, applySidebarContentVisual);

    function playSidebarMotion(phase, edge) {
      sidebarMotionEdge = edge === "right" ? "right" : "left";
      cancelRowCascade();

      if (phase === "settled") {
        pendingSidebarOpenEdge = "";
        sidebarContentSpring.setImmediate(1);
        return;
      }

      if (phase === "open") {
        if (document.hidden) {
          /* 若 Show() 首帧消息早于 WebView2 visibilitychange 到达，先预置起手位，可见瞬间立刻起跳 */
          pendingSidebarOpenEdge = sidebarMotionEdge;
          sidebarContentSpring.setImmediate(0);
          return;
        }
        pendingSidebarOpenEdge = "";
        if (!activeSprings.has(sidebarContentSpring)) {
          sidebarContentSpring.setImmediate(0);
        }
        sidebarContentSpring.animateTo(1, {
          damping: 0.88,
          response: 0.40,
          epsilon: 0.002
        });

        /* 航班行轻量级联跟手入场（仅作用于当前首屏可见行，14ms 步进，仅动 compositor transform/opacity） */
        if (!prefersReducedMotion.matches && typeof Element !== "undefined" && Element.prototype.animate) {
          const dir = sidebarMotionEdge === "right" ? 1 : -1;
          const cascadeLimit = Math.min(rowPool.length, pageSize + 1);
          for (let i = 0; i < cascadeLimit; i++) {
            const row = rowPool[i].row;
            if (!row || row.classList.contains("is-hidden")) continue;
            const delay = Math.min(112, i * 14);
            const anim = row.animate(
              [
                { transform: `translate3d(${16 * dir}px, 0, 0)`, opacity: 0.42 },
                { transform: "translate3d(0, 0, 0)", opacity: 1 }
              ],
              {
                duration: 300,
                delay,
                easing: "cubic-bezier(0.23, 1, 0.32, 1)",
                fill: "backwards"
              }
            );
            rowCascadeAnims.push(anim);
          }
        }
      } else if (phase === "close") {
        pendingSidebarOpenEdge = "";
        sidebarContentSpring.animateTo(0, {
          damping: 1.0,
          response: 0.20,
          epsilon: 0.005
        });
      }
    }

    /**
     * 遵循 Apple Design（WWDC 2018 流体交互）临界阻尼弹簧曲线的 GPU 淡入动画：
     * - 采用真实临界阻尼弹簧（damping 1.0，零回弹过冲、平滑起步、指数羽化落定），不透明度略领先位移收敛呈现自然「浮现感」
     * - 航班行仅做垂直 translate3d + opacity，保持香港机场明黄登机口竖带绝对笔直零畸变
     * - 仅对当前滚动视口内的可见行做舒缓错峰淡入，大列表（44 行）依然满帧、空闲零开销
     * - 遵循 prefers-reduced-motion（自动降级为无位移纯临界阻尼淡入）
     */
    function playBoardFadeIn(opts) {
      cancelDismissAnimation();
      cancelRowCascade();
      if (document.hidden || typeof Element === "undefined" || !Element.prototype.animate) return;

      const hasRows = Boolean(opts && opts.hasRows);
      const fromSettingsClose = Boolean(opts && opts.fromSettingsClose);
      const isApiRefresh = opts && opts.kind === "api";
      const overlapDelay = Number(opts && opts.overlapDelayMs) || 0;
      const baseDelay = (fromSettingsClose ? 70 : 0) + overlapDelay;

      if (!hasRows) {
        if (!el.emptyOverlay || el.emptyOverlay.classList.contains("is-hidden")) return;
        const frames = prefersReducedMotion.matches ? APPLE_FRAMES.emptyEnterReduced : APPLE_FRAMES.emptyEnter;
        const duration = prefersReducedMotion.matches ? APPLE_DURATIONS.reducedIn : APPLE_DURATIONS.emptyEnter;
        const anim = el.emptyOverlay.animate(frames, {
          duration,
          delay: fromSettingsClose ? 55 : 0,
          easing: "linear",
          fill: "backwards"
        });
        rowCascadeAnims.push(anim);
        return;
      }

      if (prefersReducedMotion.matches) {
        if (el.rowsContainer) {
          const anim = el.rowsContainer.animate(APPLE_FRAMES.reducedFadeIn, {
            duration: APPLE_DURATIONS.reducedIn,
            delay: baseDelay,
            easing: "linear",
            fill: "backwards"
          });
          rowCascadeAnims.push(anim);
        }
        return;
      }

      if (!isApiRefresh && el.colhead) {
        const headFrames = fromSettingsClose ? APPLE_FRAMES.headFromSettingsIn : APPLE_FRAMES.headSoftIn;
        const headAnim = el.colhead.animate(headFrames, {
          duration: APPLE_DURATIONS.headIn,
          delay: fromSettingsClose ? 45 : 0,
          easing: "linear",
          fill: "backwards"
        });
        rowCascadeAnims.push(headAnim);
      }

      const range = getVisibleRowRange();
      const rowFrames = isApiRefresh ? APPLE_FRAMES.rowApiIn : APPLE_FRAMES.rowSwitchIn;
      const rowDuration = isApiRefresh ? APPLE_DURATIONS.rowApiIn : APPLE_DURATIONS.rowSwitchIn;
      const stepDelay = isApiRefresh ? 30 : 36;
      const maxStagger = isApiRefresh ? 300 : 360;

      let visIdx = 0;
      for (let i = range.start; i < range.end; i++) {
        const row = rowPool[i].row;
        if (!row || row.classList.contains("is-hidden")) continue;
        const delay = baseDelay + Math.min(maxStagger, visIdx * stepDelay);
        const anim = row.animate(rowFrames, {
          duration: rowDuration,
          delay,
          easing: "linear",
          fill: "backwards"
        });
        rowCascadeAnims.push(anim);
        visIdx++;
      }

      if (
        !dayDivider.classList.contains("is-hidden") &&
        lastRolloverIdx > 0 &&
        lastRolloverIdx >= range.start &&
        lastRolloverIdx < range.end
      ) {
        const divDelay = baseDelay + Math.min(maxStagger, (lastRolloverIdx - range.start) * stepDelay);
        const divAnim = dayDivider.animate(rowFrames, {
          duration: rowDuration,
          delay: divDelay,
          easing: "linear",
          fill: "backwards"
        });
        rowCascadeAnims.push(divAnim);
      }
    }

    /**
     * Apple Design 临界阻尼弹簧淡出 → 更新数据 → 淡入编排：
     * - 打断续接（Presentation Value）：若旧动画未播完即被新刷新打断，先读取屏幕实时 opacity 再平滑淡出，绝不闪回 1.0
     * - 屏上已有航班行时：先按临界阻尼弹簧（response 0.28s）柔缓淡出，在 265ms 收敛衔接点切换数据并按弹簧曲线错峰淡入
     * - 屏上为加载遮罩时：遮罩按临界阻尼弹簧交叉淡出（response 0.32s），与新航班行重叠 90ms 丝滑衔接
     */
    function transitionBoardUpdate(commitFn, opts) {
      /* 在取消在途动画之前，先捕获当前屏幕实时可见透明度（Apple 流体交互原则：始终从当前呈现值起跳） */
      const hadRowsBefore = renderedRowCount > 0;
      const wasEmptyVisible = Boolean(el.emptyOverlay && !el.emptyOverlay.classList.contains("is-hidden"));
      const rangeBefore = hadRowsBefore ? getVisibleRowRange() : { start: 0, end: 0 };
      const liveOpacities = new Map();
      if (hadRowsBefore && !document.hidden) {
        if (prefersReducedMotion.matches && el.rowsContainer) {
          const op = Number.parseFloat(global.getComputedStyle(el.rowsContainer).opacity);
          liveOpacities.set(el.rowsContainer, Number.isFinite(op) ? Math.max(0, Math.min(1, op)) : 1);
        } else {
          for (let i = rangeBefore.start; i < rangeBefore.end; i++) {
            const row = rowPool[i].row;
            if (!row || row.classList.contains("is-hidden")) continue;
            const op = Number.parseFloat(global.getComputedStyle(row).opacity);
            liveOpacities.set(row, Number.isFinite(op) ? Math.max(0, Math.min(1, op)) : 1);
          }
          if (!dayDivider.classList.contains("is-hidden") && lastRolloverIdx >= rangeBefore.start && lastRolloverIdx < rangeBefore.end) {
            const op = Number.parseFloat(global.getComputedStyle(dayDivider).opacity);
            liveOpacities.set(dayDivider, Number.isFinite(op) ? Math.max(0, Math.min(1, op)) : 1);
          }
        }
      }

      cancelDismissAnimation();
      cancelBoardFadeOut(false);
      cancelRowCascade();

      const fromSettingsClose = Boolean(opts && opts.fromSettingsClose);
      const isApiRefresh = opts && opts.kind === "api";

      if (document.hidden || typeof Element === "undefined" || !Element.prototype.animate) {
        if (commitFn) commitFn();
        return;
      }

      if (hadRowsBefore) {
        const fadeOutMs = prefersReducedMotion.matches ? APPLE_DURATIONS.reducedOut : APPLE_DURATIONS.rowFadeOut;
        const swapDelayMs = prefersReducedMotion.matches ? 210 : 265;
        const leadDelay = fromSettingsClose ? 35 : 0;

        if (prefersReducedMotion.matches) {
          if (el.rowsContainer) {
            const startOp = liveOpacities.has(el.rowsContainer) ? liveOpacities.get(el.rowsContainer) : 1;
            const frames = startOp >= 0.98
              ? APPLE_FRAMES.reducedFadeOut
              : buildAppleSpringFrames({ fromOpacity: startOp, toOpacity: 0, steps: 20 });
            const anim = el.rowsContainer.animate(frames, {
              duration: fadeOutMs,
              delay: leadDelay,
              easing: "linear",
              fill: "forwards"
            });
            rowCascadeAnims.push(anim);
          }
        } else {
          for (let i = rangeBefore.start; i < rangeBefore.end; i++) {
            const row = rowPool[i].row;
            if (!row || row.classList.contains("is-hidden")) continue;
            const startOp = liveOpacities.has(row) ? liveOpacities.get(row) : 1;
            const frames = startOp >= 0.98
              ? APPLE_FRAMES.rowFadeOut
              : buildAppleSpringFrames({ fromY: 0, toY: -4, fromOpacity: startOp, toOpacity: 0, steps: 22 });
            const anim = row.animate(frames, {
              duration: fadeOutMs,
              delay: leadDelay,
              easing: "linear",
              fill: "forwards"
            });
            rowCascadeAnims.push(anim);
          }
          if (
            !dayDivider.classList.contains("is-hidden") &&
            lastRolloverIdx > 0 &&
            lastRolloverIdx >= rangeBefore.start &&
            lastRolloverIdx < rangeBefore.end
          ) {
            const startOp = liveOpacities.has(dayDivider) ? liveOpacities.get(dayDivider) : 1;
            const divFrames = startOp >= 0.98
              ? APPLE_FRAMES.rowFadeOut
              : buildAppleSpringFrames({ fromY: 0, toY: -4, fromOpacity: startOp, toOpacity: 0, steps: 22 });
            const divAnim = dayDivider.animate(divFrames, {
              duration: fadeOutMs,
              delay: leadDelay,
              easing: "linear",
              fill: "forwards"
            });
            rowCascadeAnims.push(divAnim);
          }
        }

        pendingBoardCommit = () => {
          if (commitFn) commitFn();
        };
        fadeOutTimer = window.setTimeout(() => {
          fadeOutTimer = 0;
          const commit = pendingBoardCommit;
          pendingBoardCommit = null;
          cancelRowCascade();
          if (commit) commit();
          playBoardFadeIn({
            hasRows: renderedRowCount > 0,
            fromSettingsClose: false,
            kind: isApiRefresh && renderedRowCount > 0 ? "api" : "switch"
          });
        }, leadDelay + swapDelayMs);
        return;
      }

      if (commitFn) commitFn();
      const hasRowsNow = renderedRowCount > 0;
      if (wasEmptyVisible && hasRowsNow && el.emptyOverlay) {
        el.emptyOverlay.classList.remove("is-hidden");
        const exitFrames = prefersReducedMotion.matches ? APPLE_FRAMES.emptyExitReduced : APPLE_FRAMES.emptyExit;
        const exitDuration = prefersReducedMotion.matches ? APPLE_DURATIONS.reducedOut : APPLE_DURATIONS.emptyExit;
        const curAnim = el.emptyOverlay.animate(exitFrames, {
          duration: exitDuration,
          easing: "linear",
          fill: "forwards"
        });
        emptyFadeOutAnim = curAnim;
        curAnim.onfinish = () => {
          if (emptyFadeOutAnim === curAnim) {
            emptyFadeOutAnim = null;
            el.emptyOverlay.classList.add("is-hidden");
            try { curAnim.cancel(); } catch (_) {}
          }
        };
      }

      playBoardFadeIn({
        hasRows: hasRowsNow,
        fromSettingsClose,
        overlapDelayMs: wasEmptyVisible && hasRowsNow ? 90 : 0,
        kind: "switch"
      });
    }

    /* 已向桌面宿主触发后台自动缓存的航司集合（本次会话去重） */
    const requestedAutoCache = new Set();

    function requestAutoCacheLogo(code) {
      if (!code || !/^[A-Z0-9]{2}$/.test(code)) return;
      if (requestedAutoCache.has(code)) return;
      if (!global.chrome || !global.chrome.webview || typeof global.chrome.webview.postMessage !== "function") return;
      requestedAutoCache.add(code);
      try {
        global.chrome.webview.postMessage(JSON.stringify({ type: "cacheAirlineLogo", code }));
      } catch (_) {
        /* 忽略 */
      }
    }

    /* 解析航司图标路径（本地 data/airlines/*.png → 在线兜底并后台自动落盘缓存 → 隐藏图框） */
    function applyCarrierLogo(c, carrierCode, airlineName) {
      const code = String(carrierCode || "").toUpperCase();
      c.logoImg.alt = airlineName || code;
      c.logoImg.dataset.carrierCode = code;
      if (code && DICT.LOCAL_AIRLINE_LOGOS.has(code)) {
        const localUrl = `../data/airlines/${code}.png`;
        c.logoImg.dataset.fallbackSrc = config.allowOnlineAirlineLogoFallback
          ? `https://pics.avs.io/al_square/64/64/${code}.png`
          : "";
        c.logoBox.classList.remove("is-hidden");
        if (c.logoImg.getAttribute("src") !== localUrl) {
          c.logoImg.src = localUrl;
        }
      } else if (code && config.allowOnlineAirlineLogoFallback && navigator.onLine) {
        requestAutoCacheLogo(code);
        const cdnUrl = `https://pics.avs.io/al_square/64/64/${code}.png`;
        c.logoImg.dataset.fallbackSrc = `https://images.kiwi.com/airlines/64/${code}.png`;
        c.logoBox.classList.remove("is-hidden");
        if (c.logoImg.getAttribute("src") !== cdnUrl) {
          c.logoImg.src = cdnUrl;
        }
      } else {
        c.logoImg.dataset.fallbackSrc = "";
        c.logoBox.classList.add("is-hidden");
        c.logoImg.removeAttribute("src");
      }
    }

    /* 桌面宿主后台下载并标准化落盘完成后，即时热切换当前屏上对应航司为本地离线 PNG */
    function onAirlineLogoCached(rawCode) {
      const code = String(rawCode || "").trim().toUpperCase();
      if (!code) return;
      DICT.LOCAL_AIRLINE_LOGOS.add(code);
      const localUrl = `../data/airlines/${code}.png`;
      for (let i = 0; i < rowPool.length; i++) {
        const c = rowPool[i];
        if (c.logoImg.dataset.carrierCode === code) {
          c.logoImg.dataset.fallbackSrc = "";
          c.logoBox.classList.remove("is-hidden");
          if (c.logoImg.getAttribute("src") !== localUrl) {
            c.logoImg.src = localUrl;
          }
        }
      }
    }

    function triggerRowAnim(row, animCls, delayMs) {
      if (prefersReducedMotion.matches || document.hidden) return;
      row.classList.remove("anim-next", "anim-prev");
      row.style.animationDelay = `${delayMs}ms`;
      void row.offsetWidth;
      row.classList.add(animCls);
    }

    let lastDiffCells = 0;

    function updateClock(now) {
      if (el.clockHm) el.clockHm.textContent = `${pad2(now.getHours())}:${pad2(now.getMinutes())}`;
      if (el.clockS) el.clockS.textContent = `:${pad2(now.getSeconds())}`;
      if (el.dateText) el.dateText.textContent = `${now.getFullYear()}年${pad2(now.getMonth() + 1)}月${pad2(now.getDate())}日 ${WEEKDAYS[now.getDay()]}`;
    }

    function updateChrome(uiState, storeState) {
      const isDep = uiState.mode === "dep";
      el.screen.classList.toggle("mode-dep", isDep);
      el.screen.classList.toggle("mode-arr", !isDep);
      el.screen.classList.toggle("theme-hkg", uiState.theme === "hkg");
      el.screen.classList.toggle("theme-splitflap", uiState.theme === "splitflap");

      if (el.viewSubtitle) el.viewSubtitle.textContent = isDep ? "出港航班动态" : "进港航班动态";
      el.colRoute.textContent = isDep ? "目的地" : "出发地";
      el.colGate.textContent = isDep ? "登机口" : "行李转盘";

      if (el.segDep) {
        el.segDep.classList.toggle("is-active", isDep);
        el.segDep.setAttribute("aria-selected", String(isDep));
      }
      if (el.segArr) {
        el.segArr.classList.toggle("is-active", !isDep);
        el.segArr.setAttribute("aria-selected", String(!isDep));
      }

      if (el.demoBadge) el.demoBadge.classList.toggle("is-hidden", !storeState.isDemo);
      if (el.offlineBadge) el.offlineBadge.classList.toggle("is-hidden", !storeState.offline);
      if (el.pausedBadge) el.pausedBadge.classList.toggle("is-hidden", !uiState.paused);

      el.offlineBanner.classList.toggle("is-hidden", !storeState.offline);
      if (storeState.offline) {
        const synced = storeState.lastSuccessTs ? formatHMS(storeState.lastSuccessTs) : "暂无缓存";
        const remainSec = Math.max(0, Math.ceil((storeState.nextFetchTs - Date.now()) / 1000));
        el.offlineDetail.textContent = `网络或数据源异常（${storeState.lastError || "连接中断"}），当前展示缓存数据 · 上次更新 ${synced}`;
        el.offlineRetry.textContent = remainSec > 0 ? `自动重连中 · ${remainSec} 秒后重试` : "正在尝试重连...";
      }

      el.hudTheme.textContent = uiState.theme === "hkg" ? "香港航蓝" : "机械翻牌";
    }

    function renderFlights(list, uiState, storeState, swapDirection) {
      if (swapDirection) {
        cancelBoardFadeOut(false);
        cancelDismissAnimation();
        cancelRowCascade();
        if (el.rowsContainer) el.rowsContainer.scrollTop = 0;
      }
      const singlePage = config.singlePageMode !== false;
      const total = list.length;
      const totalPages = singlePage ? 1 : Math.max(1, Math.ceil(total / pageSize));
      const safePage = singlePage ? 0 : ((uiState.page % totalPages) + totalPages) % totalPages;
      uiState.page = safePage;

      if (el.pageSep && el.pageIndicator) {
        const showPager = !singlePage && totalPages > 1;
        el.pageSep.classList.toggle("is-hidden", !showPager);
        el.pageIndicator.classList.toggle("is-hidden", !showPager);
        if (showPager) {
          el.pageIndicator.textContent = `第 ${safePage + 1} / ${totalPages} 页`;
        }
      }

      const activeLimit = singlePage ? maxScrollRows : pageSize;
      if (rowPool.length !== activeLimit) {
        syncRowPoolSize(activeLimit);
      }

      const slice = singlePage
        ? list.slice(0, maxScrollRows)
        : list.slice(safePage * pageSize, (safePage + 1) * pageSize);

      /* 当滚动条出现时同步给表头留出 6px 右边距，确保表头与下方登机口黄带 100% 像素对齐 */
      el.screen.classList.toggle("has-scroll", singlePage && slice.length > pageSize);
      el.emptyOverlay.classList.toggle("is-hidden", total > 0);
      if (total === 0) {
        const airportFullName = DICT.getAirportFullName(config.airportCode, config.airportName);
        if (storeState.needsApiKey) {
          el.emptyTitle.textContent = "请先配置 AirLabs API Key";
          el.emptySub.textContent = "右键打开「设置 → 机场与数据源」填入个人 Key，或切换香港（HKG）免 Key 查看实时航班";
        } else {
          el.emptyTitle.textContent = storeState.inFlight
            ? `正在加载 ${airportFullName} 航班数据...`
            : "当前时间窗暂无航班";
          el.emptySub.textContent = storeState.offline
            ? "已进入离线自动重连模式，网络恢复后将自动刷新"
            : "按 R 键可立即重新拉取，或按 ← / → 切换出港与进港视图";
        }
      }

      /* 仅当当前页出现从「今天」跨入「次日」的分界时定位次日黄条，零冗余 DOM 改动 */
      let rolloverIdx = -1;
      for (let i = 1; i < slice.length; i++) {
        if (!slice[i - 1].isNextDay && slice[i].isNextDay) {
          rolloverIdx = i;
          break;
        }
      }
      lastRolloverIdx = rolloverIdx;
      if (rolloverIdx > 0) {
        const anchorRow = rowPool[rolloverIdx].row;
        if (dayDivider.nextSibling !== anchorRow) {
          el.rowsContainer.insertBefore(dayDivider, anchorRow);
        }
        dayDivider.classList.remove("is-hidden");
      } else {
        dayDivider.classList.add("is-hidden");
      }

      let changed = 0;

      for (let i = 0; i < activeLimit; i++) {
        const item = slice[i] || null;
        const prev = prevSnapshots[i];
        const c = rowPool[i];

        if (!item) {
          c.row.classList.add("is-hidden", "is-empty-slot");
          if (prev !== null) {
            c.tStd.textContent = "";
            c.tEtd.textContent = "";
            c.tNo.textContent = "";
            c.tNo.style.borderLeftColor = "transparent";
            c.logoBox.classList.add("is-hidden");
            c.carrierName.textContent = "";
            c.cityTxt.textContent = "";
            c.cGate.textContent = "";
            c.cGate.className = "gate-cell fids-num col-gate is-empty";
            c.cAcft.textContent = "";
            c.statusTxt.textContent = "";
            c.statusTxt.className = "status-text status-normal";
            prevSnapshots[i] = null;
            changed += 8;
          }
          continue;
        }

        c.row.classList.remove("is-hidden", "is-empty-slot");
        if (prev === null) {
          c.tNo.style.borderLeftColor = "";
        }

        const sameFlight = Boolean(prev && prev.id === item.id);

        if (!prev || prev.scheduledTime !== item.scheduledTime) {
          c.tStd.textContent = item.scheduledTime;
          changed++;
        }
        if (!prev || prev.estimatedTime !== item.estimatedTime || prev.status !== item.status) {
          c.tEtd.textContent = item.estimatedTime;
          c.tEtd.style.color =
            item.status === "delayed" || item.status === "diverted"
              ? "#f7d93a"
              : item.status === "cancelled"
                ? "#f87171"
                : item.estimatedTime === item.scheduledTime
                  ? "rgba(255,255,255,0.46)"
                  : "#4ade80";
          changed++;
        }
        if (!prev || prev.flightNo !== item.flightNo) {
          c.tNo.textContent = item.flightNo;
          changed++;
        }
        if (!prev || prev.carrierCode !== item.carrierCode || prev.airlineName !== item.airlineName) {
          c.carrierName.textContent = item.airlineName;
          applyCarrierLogo(c, item.carrierCode, item.airlineName);
          changed++;
        }
        if (!prev || prev.cityName !== item.cityName) {
          c.cityTxt.textContent = item.cityName;
          changed++;
        }
        if (!prev || prev.gateOrBelt !== item.gateOrBelt) {
          c.cGate.textContent = item.gateOrBelt || "N/A";
          c.cGate.className = "gate-cell fids-num col-gate";
          if (!item.gateOrBelt) c.cGate.classList.add("is-empty");
          changed++;
        }
        if (!prev || prev.aircraft !== item.aircraft) {
          c.cAcft.textContent = item.aircraft;
          changed++;
        }
        if (!prev || prev.status !== item.status || prev.estimatedTime !== item.estimatedTime || prev.divertTo !== item.divertTo) {
          const meta = STATUS_META[item.status] || STATUS_META.scheduled;
          let text = meta.zh;
          if (item.status === "delayed" && item.estimatedTime && item.estimatedTime !== "—") {
            text = `延误 ${item.estimatedTime}`;
          } else if (item.status === "diverted" && item.divertTo) {
            text = `备降 ${item.divertTo}`;
          }
          c.statusTxt.className = `status-text ${meta.cls}`;
          c.statusTxt.textContent = text;
          if (sameFlight && !prefersReducedMotion.matches && !document.hidden) {
            c.statusTxt.classList.add("anim-status-change");
          }
          changed++;
        }

        prevSnapshots[i] = {
          id: item.id,
          scheduledTime: item.scheduledTime,
          estimatedTime: item.estimatedTime,
          flightNo: item.flightNo,
          carrierCode: item.carrierCode,
          airlineName: item.airlineName,
          cityName: item.cityName,
          gateOrBelt: item.gateOrBelt,
          aircraft: item.aircraft,
          status: item.status,
          divertTo: item.divertTo
        };

        if (swapDirection && i < pageSize) {
          triggerRowAnim(c.row, swapDirection === "prev" ? "anim-prev" : "anim-next", i * 15);
        }
      }

      renderedRowCount = slice.length;
      lastDiffCells = changed;
      el.hudDiff.textContent = `${changed} / ${activeLimit * 8}`;
      updateChrome(uiState, storeState);
    }

    /**
     * 参考手机删除消息动效的 GPU 编排（仅动 transform / opacity，绝不触发布局重排）：
     * - 0ms   : 离场幽灵行在原位以 260ms 向左滑出并淡出（Lead）
     * - 85ms  : 重叠介入，更新固定 DOM 池并以 FLIP 将下方所有行平滑上移 1 行高补位（Support）
     * - 480ms : 清理全部行内 transform 与幽灵层，恢复静态零 CPU 占用
     */
    function animateRowDismiss(slotIdx, updatedList, uiState, storeState) {
      cancelBoardFadeOut(true);
      cancelDismissAnimation();
      cancelRowCascade();

      if (
        prefersReducedMotion.matches ||
        document.hidden ||
        slotIdx < 0 ||
        slotIdx >= rowPool.length
      ) {
        renderFlights(updatedList, uiState, storeState, null);
        return;
      }

      const targetRow = rowPool[slotIdx].row;
      const rowTop = targetRow.offsetTop;
      const rowHeight = targetRow.offsetHeight;
      const scrollTop = el.rowsContainer ? el.rowsContainer.scrollTop : 0;
      const viewH = el.rowsContainer ? el.rowsContainer.clientHeight : 0;
      const inViewport = viewH <= 0 || (rowTop + rowHeight >= scrollTop && rowTop <= scrollTop + viewH);
      if (!rowHeight || !inViewport) {
        renderFlights(updatedList, uiState, storeState, null);
        return;
      }

      dismissAnimating = true;

      /* 1. 将离场行当前画面快照复制到可复用幽灵层，覆盖在原像素位置 */
      exitGhost.style.top = `${rowTop}px`;
      exitGhost.style.height = `${rowHeight}px`;
      exitGhost.style.background = global.getComputedStyle(targetRow).backgroundColor;
      exitGhost.innerHTML = targetRow.innerHTML;
      exitGhost.classList.remove("is-hidden", "anim-dismiss-left");

      /* 隐藏底层原行，避免幽灵左滑期间出现重影 */
      targetRow.style.opacity = "0";

      /* 启动 Lead 向左滑出（0ms → 260ms） */
      void exitGhost.offsetWidth;
      exitGhost.classList.add("anim-dismiss-left");

      /* 2. 在 85ms（幽灵已滑出约半程）重叠启动下方顺位上移 */
      dismissShiftTimer = window.setTimeout(() => {
        dismissShiftTimer = 0;
        targetRow.style.opacity = "";

        /* 增量 Diff 更新数据到固定节点池 */
        renderFlights(updatedList, uiState, storeState, null);

        /* FLIP 反向起点：仅对 slotIdx 起可见范围内的后续行施加平滑上移 */
        const shiftEnd = Math.min(rowPool.length, slotIdx + pageSize + 2);
        for (let i = slotIdx; i < shiftEnd; i++) {
          const r = rowPool[i].row;
          if (r.classList.contains("is-hidden")) continue;
          r.classList.remove("anim-shift-up");
          r.style.transition = "none";
          r.style.transitionDelay = "0ms";
          r.style.transform = `translate3d(0, ${rowHeight}px, 0)`;
          if (i === shiftEnd - 1 && !r.classList.contains("is-empty-slot")) {
            r.style.opacity = "0";
          }
        }

        /* 单次强制同步样式后，释放整组平滑滑回 translate3d(0,0,0) */
        void el.rowsContainer.offsetHeight;

        for (let i = slotIdx; i < shiftEnd; i++) {
          const r = rowPool[i].row;
          if (r.classList.contains("is-hidden")) continue;
          const tailDelay = Math.min(48, (i - slotIdx) * 8);
          r.style.transition = "";
          r.style.transitionDelay = `${tailDelay}ms`;
          r.classList.add("anim-shift-up");
          r.style.transform = "translate3d(0, 0, 0)";
          r.style.opacity = "";
        }

        dismissCleanupTimer = window.setTimeout(() => {
          cancelDismissAnimation();
        }, 420);
      }, 85);
    }

    /* =====================================================================
     * 按需性能调试 HUD（关闭时彻底停止 rAF，零额外 CPU 占用）
     * ===================================================================== */
    let perfOpen = false;
    let fpsRaf = 0;
    let frameCount = 0;
    let fpsStart = 0;

    function updatePerfMetrics(storeState) {
      if (performance && performance.memory) {
        const used = (performance.memory.usedJSHeapSize / 1048576).toFixed(1);
        const total = (performance.memory.totalJSHeapSize / 1048576).toFixed(0);
        el.hudHeap.textContent = `${used} / ${total} MB`;
      } else {
        el.hudHeap.textContent = "不支持采样";
      }
      el.hudLatency.textContent = `${storeState.lastLatencyMs} 毫秒`;
      el.hudDiff.textContent = `${lastDiffCells} / ${renderSlots * 8}`;
      el.hudCount.textContent = `出港 ${storeState.departures.length} / 进港 ${storeState.arrivals.length}`;
      el.hudUpdated.textContent = storeState.lastSuccessTs ? formatHMS(storeState.lastSuccessTs) : "尚未完成";
      el.hudSource.textContent = storeState.offline ? `${storeState.providerLabel}（离线）` : storeState.providerLabel;
      el.hudSource.style.color = storeState.offline ? "#f87171" : "#f7d93a";
    }

    function startFpsLoop(getStoreState) {
      if (fpsRaf || !perfOpen || document.hidden) return;
      fpsStart = 0;
      frameCount = 0;
      const tick = (ts) => {
        if (!perfOpen || document.hidden) {
          fpsRaf = 0;
          return;
        }
        if (!fpsStart) fpsStart = ts;
        frameCount++;
        const dt = ts - fpsStart;
        if (dt >= 500) {
          const fps = Math.round((frameCount * 1000) / dt);
          el.hudFps.textContent = `${fps} 帧/秒`;
          el.hudFps.style.color = fps >= 55 ? "#4ade80" : fps >= 40 ? "#f7d93a" : "#f87171";
          frameCount = 0;
          fpsStart = ts;
          updatePerfMetrics(getStoreState());
        }
        fpsRaf = requestAnimationFrame(tick);
      };
      fpsRaf = requestAnimationFrame(tick);
    }

    function stopFpsLoop() {
      if (fpsRaf) {
        cancelAnimationFrame(fpsRaf);
        fpsRaf = 0;
      }
    }

    function setPerfOpen(open, getStoreState) {
      perfOpen = Boolean(open);
      el.perfHud.classList.toggle("is-open", perfOpen);
      el.perfHud.setAttribute("aria-hidden", String(!perfOpen));
      hudSpring.animateTo(perfOpen ? 1 : 0, {
        damping: 1.0,
        response: perfOpen ? 0.28 : 0.20,
        epsilon: 0.005
      });
      if (perfOpen) {
        updatePerfMetrics(getStoreState());
        startFpsLoop(getStoreState);
      } else {
        stopFpsLoop();
      }
    }

    function setPausedVisual(hidden) {
      el.screen.classList.toggle("fids-paused", hidden);
      if (hidden) {
        cancelBoardFadeOut(true);
        cancelDismissAnimation();
        cancelRowCascade();
        pauseSprings();
        stopFpsLoop();
      } else {
        if (pendingSidebarOpenEdge) {
          const edge = pendingSidebarOpenEdge;
          pendingSidebarOpenEdge = "";
          playSidebarMotion("open", edge);
        }
        ensureSpringLoop();
      }
    }

    function applyConfig() {
      cancelDismissAnimation();
      applyAirportBrand();
      syncAdaptiveRowPool();
      for (let i = 0; i < prevSnapshots.length; i++) {
        prevSnapshots[i] = null;
      }
    }

    function setHostWindowState(ws) {
      if (!ws) return;
      const isSidebar = ws.displayMode === "sidebar";
      const sbEdge = ws.sidebarEdge === "right" ? "right" : "left";
      el.screen.classList.toggle("is-desktop-host", Boolean(global.FIDS_IS_DESKTOP_HOST));
      el.screen.classList.toggle("is-fullscreen", Boolean(ws.fullscreen));
      el.screen.classList.toggle("is-locked", Boolean(ws.locked));
      el.screen.classList.toggle("is-sidebar-mode", isSidebar);
      el.screen.classList.toggle("sidebar-edge-left", isSidebar && sbEdge === "left");
      el.screen.classList.toggle("sidebar-edge-right", isSidebar && sbEdge === "right");

      if (el.btnLock) {
        el.btnLock.classList.toggle("is-active", Boolean(ws.locked));
        const icoLocked = el.btnLock.querySelector(".ico-locked");
        const icoUnlocked = el.btnLock.querySelector(".ico-unlocked");
        if (icoLocked && icoUnlocked) {
          icoLocked.classList.toggle("is-hidden", !ws.locked);
          icoUnlocked.classList.toggle("is-hidden", Boolean(ws.locked));
        }
      }
      if (el.btnPin) {
        el.btnPin.classList.toggle("is-active", ws.layer === "topmost");
      }
      if (el.btnFullscreen) {
        el.btnFullscreen.classList.toggle("is-active", Boolean(ws.fullscreen));
      }
    }

    function scrollList(deltaPx) {
      if (!el.rowsContainer) return;
      el.rowsContainer.scrollBy({
        top: deltaPx,
        behavior: prefersReducedMotion.matches ? "auto" : "smooth"
      });
    }

    function resetScroll() {
      if (el.rowsContainer) el.rowsContainer.scrollTop = 0;
    }

    return {
      el,
      get pageSize() { return pageSize; },
      get renderSlots() { return renderSlots; },
      thumbSpring,
      getSegMaxX,
      project,
      rubberband,
      activeSprings,
      applyConfig,
      syncAdaptiveRowPool,
      scrollList,
      resetScroll,
      onAirlineLogoCached,
      setHostWindowState,
      playSidebarMotion,
      playBoardFadeIn,
      transitionBoardUpdate,
      playAirportSwitchFadeIn: playBoardFadeIn,
      hasRenderedRows: () => renderedRowCount > 0,
      isBoardTransitioning: () => fadeOutTimer !== 0,
      updateClock,
      updateChrome,
      renderFlights,
      animateRowDismiss,
      cancelDismissAnimation,
      isDismissAnimating: () => dismissAnimating,
      setPerfOpen,
      isPerfOpen: () => perfOpen,
      startFpsLoop,
      stopFpsLoop,
      updatePerfMetrics,
      setPausedVisual
    };
  }

  global.FIDS_RENDERER = { createRenderer };
})(window);
