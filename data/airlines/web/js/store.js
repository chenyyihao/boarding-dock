/**
 * 航班数据存储、单飞请求控制（Single-Flight）、指数退避、离线缓存与起飞 30 秒自动淘汰模块
 * - 同一时刻仅允许 1 个请求在途，超时或主动刷新立即用 AbortController 取消旧请求
 * - 断网 / 接口失败自动回退 localStorage 缓存并按 5s → 10s → 20s → 40s → 60s 退避重试
 * - 「已起飞」航班按 departedLingerSeconds（默认 30 秒）自动记录到期时刻，到期逐行移出并触发滑出动画
 * - 严格按时间窗口裁剪过期航班，杜绝长期运行内存持续增长
 */
(function (global) {
  "use strict";

  const BACKOFF_STEPS_SEC = [5, 10, 20, 40, 60];

  function createFlightStore(config, callbacks) {
    let providerId = "";
    let cacheKey = "";
    let dismissedStorageKey = "";
    let cacheFileName = "";
    let lingerSec = 30;
    let lingerMs = 30000;
    let pageSize = 9;

    function getPastWindowMs() {
      const raw = config.windowPastHours;
      if (raw === undefined || raw === null || raw === "") return 0;
      const n = Number(raw);
      return Number.isFinite(n) && n > 0 ? n * 3600000 : 0;
    }

    function getEffectiveRefreshMs(prov) {
      const cfgSec = Math.max(10, Number(config.refreshIntervalSeconds) || 60);
      if (prov && Number.isFinite(prov.maxAutoRefreshSeconds) && prov.maxAutoRefreshSeconds > 0) {
        return Math.min(cfgSec, prov.maxAutoRefreshSeconds) * 1000;
      }
      return cfgSec * 1000;
    }

    function syncDerivedConfig() {
      const prov = global.FIDS_PROVIDERS.resolveProvider(config);
      providerId = prov.name;
      const airportUpper = String(config.airportCode || "PEK").toUpperCase().replace(/[^A-Z0-9]/g, "") || "PEK";
      const safeProvider = String(providerId || "mock").replace(/[^a-z0-9]/gi, "").toLowerCase() || "mock";
      cacheKey = `fids_cache_v2_${airportUpper}_${safeProvider}`;
      dismissedStorageKey = `fids_dismissed_v1_${airportUpper}_${safeProvider}`;
      cacheFileName = `flights_${airportUpper}_${safeProvider}.json`;
      lingerSec = Math.max(0, Number(config.departedLingerSeconds ?? 30));
      lingerMs = lingerSec * 1000;
      const manualSize = Math.max(5, Math.min(44, Number(config.pageSize) || 9));
      const maxScroll = Math.max(10, Math.min(100, Number(config.maxScrollRows) || 44));
      pageSize = config.singlePageMode !== false ? maxScroll : (config.autoFitRows !== false ? Math.max(manualSize, 24) : manualSize);
    }

    syncDerivedConfig();

    const state = {
      departures: [],
      arrivals: [],
      isDemo: false,
      needsApiKey: false,
      providerLabel: global.FIDS_PROVIDERS.resolveProvider(config).label,
      offline: false,
      lastError: "",
      lastSuccessTs: 0,
      lastLatencyMs: 0,
      failureCount: 0,
      nextFetchTs: 0,
      inFlight: false
    };

    const fetchedAtByDir = { dep: 0, arr: 0 };

    /* 起飞/取消停留计时表：flightId -> expireAtMs；已滑出淘汰集合（跨重启持久化）：flightId -> dismissedTs */
    const lingerExpireMap = new Map();
    const dismissedMap = new Map();
    const seenActiveIds = new Set();

    const DISMISSED_TTL_MS = 24 * 3600000;

    function loadPersistedDismissed() {
      dismissedMap.clear();
      try {
        const raw = global.localStorage.getItem(dismissedStorageKey);
        if (!raw) return;
        const entries = JSON.parse(raw);
        mergeDismissedEntries(entries, Date.now());
      } catch (_) {
        /* 忽略异常 */
      }
    }

    function mergeDismissedEntries(entries, nowMs) {
      if (!Array.isArray(entries)) return;
      const cutoff = nowMs - DISMISSED_TTL_MS;
      for (let i = 0; i < entries.length; i++) {
        const pair = entries[i];
        if (!Array.isArray(pair) || pair.length < 2) continue;
        const id = String(pair[0] || "");
        const ts = Number(pair[1]) || 0;
        if (id && ts >= cutoff) {
          const prev = dismissedMap.get(id) || 0;
          if (ts > prev) dismissedMap.set(id, ts);
        }
      }
    }

    function savePersistedDismissed() {
      try {
        const nowMs = Date.now();
        const cutoff = nowMs - DISMISSED_TTL_MS;
        const list = [];
        for (const [id, ts] of dismissedMap.entries()) {
          if (ts >= cutoff) list.push([id, ts]);
          else dismissedMap.delete(id);
        }
        global.localStorage.setItem(dismissedStorageKey, JSON.stringify(list));
      } catch (_) {
        /* 忽略存储受限 */
      }
    }

    loadPersistedDismissed();

    function isAutoDismissStatus(status, direction) {
      if (status === "cancelled") return true;
      return direction === "dep" && status === "departed";
    }

    let activeController = null;
    let timeoutTimer = 0;

    /* 运行期间已在屏上等待起飞的航班，过预计时刻后保留 15 分钟等待真实接口确认起飞/延误/取消 */
    const LIVE_DEPARTURE_GRACE_MS = 15 * 60000;

    /**
     * 严格按「当前时刻以后」裁剪窗口：
     * - 默认 windowPastHours = 0，启动时仅保留计划或预计时刻 >= 当前时刻的航班
     * - 正在进行 30 秒滑出倒计时的航班允许留在窗口内直到动画完成
     * - 运行期间已在屏上展示的出港航班，在预计起飞时刻后宽限 15 分钟等待接口推送真实起飞状态
     */
    function pruneByWindow(list, nowMs) {
      if (!Array.isArray(list) || list.length === 0) return [];
      const minTs = nowMs - getPastWindowMs();
      const maxTs = nowMs + (Number(config.windowFutureHours) || 12) * 3600000;
      return list.filter((f) => {
        if (!f) return false;
        if (dismissedMap.has(f.id)) return false;
        const expireAt = lingerExpireMap.get(f.id);
        if (expireAt !== undefined && nowMs <= expireAt + 5000) {
          return true;
        }
        /* 运行期间已在屏上的航班刚变为「已起飞」或「取消」时，即使已过计划时刻仍保留交给 30 秒滑出动画 */
        if (seenActiveIds.has(f.id) && (f.status === "departed" || f.status === "cancelled")) {
          return true;
        }
        /* 官方机场接口（如香港机管局）明确推送正在登机/预备登机/最后召集/截止登机的延误航班，即使晚于原计划时刻也必须保留在屏 */
        if (
          f.hasOfficialGateStatus &&
          f.direction === "dep" &&
          (f.status === "boarding_soon" || f.status === "boarding" || f.status === "final" || f.status === "gate_closed") &&
          (f.scheduledTs || 0) >= nowMs - 8 * 3600000
        ) {
          return true;
        }
        const effectiveTs = Math.max(f.scheduledTs || 0, f.estimatedTs || 0);
        if (seenActiveIds.has(f.id) && f.direction === "dep" && effectiveTs >= nowMs - LIVE_DEPARTURE_GRACE_MS) {
          return true;
        }
        return effectiveTs >= minTs && f.scheduledTs <= maxTs;
      });
    }

    /**
     * 进港单页视窗优化：
     * - 优先展示临近到达及尚未落地的航班（含最近 25 分钟内刚到达的航班）
     * - 若免费接口返回的批次全为已到达航班，则取最近到达的 pageSize 条并按时刻升序展示，避免首屏停留在 2 小时前旧记录
     */
    function selectArrivalsForBoard(list, nowMs) {
      if (!Array.isArray(list) || list.length === 0) return [];
      if (config.singlePageMode === false || list.length <= pageSize) return list;

      const recentCutoff = nowMs - 25 * 60000;
      const upcomingOrRecent = list.filter(
        (f) => f && (f.status !== "landed" || (f.estimatedTs || f.scheduledTs) >= recentCutoff)
      );

      if (upcomingOrRecent.length >= pageSize) {
        return upcomingOrRecent;
      }
      if (upcomingOrRecent.length > 0) {
        const pickedIds = new Set(upcomingOrRecent.map((f) => f.id));
        const older = list.filter((f) => f && !pickedIds.has(f.id));
        const padCount = pageSize - upcomingOrRecent.length;
        return older.slice(-padCount).concat(upcomingOrRecent).sort((a, b) => a.scheduledTs - b.scheduledTs);
      }
      return list.slice(-pageSize);
    }

    /**
     * 处理「已起飞」（出港）与「取消」（出/进港）30 秒停留自动淘汰规则：
     * - 已经滑出消失过的航班不再重新出现
     * - 「取消」航班：首次出现在列表起保留 departedLingerSeconds（默认 30 秒），到期后向左滑出消失
     * - 运行期间刚切换为「已起飞」的航班：从此刻起完整保留 30 秒后向左滑出消失
     * - 首次启动时早已起飞超过 30 秒的历史已起飞航班：直接筛除，不堆积在首屏
     */
    function applyLingerPolicy(list, nowMs, direction, isDemoMode) {
      if (lingerMs <= 0) return list;

      const kept = [];
      for (let i = 0; i < list.length; i++) {
        const f = list[i];
        if (!f) continue;

        if (dismissedMap.has(f.id)) {
          continue;
        }

        if (isAutoDismissStatus(f.status, direction)) {
          let expireAt = lingerExpireMap.get(f.id);
          if (expireAt === undefined) {
            if (seenActiveIds.has(f.id)) {
              /* 运行期间刚切换为「已起飞」或「取消」：完整保留 30 秒后左滑消失 */
              expireAt = nowMs + lingerMs;
              lingerExpireMap.set(f.id, expireAt);
            } else if (f.status === "cancelled") {
              /* 首次载入的取消航班：早于当前时刻的旧取消直接过滤，仅对当前时刻及以后的取消航班保留 30 秒 */
              const refTs = Math.max(f.scheduledTs || 0, f.estimatedTs || 0);
              if (refTs < nowMs) {
                dismissedMap.set(f.id, nowMs);
                continue;
              }
              expireAt = nowMs + lingerMs;
              lingerExpireMap.set(f.id, expireAt);
            } else {
              /* 首次载入即处于「已起飞」：早于当前时刻或超过 30 秒的历史航班直接筛除 */
              const ageMs = nowMs - (f.estimatedTs || f.scheduledTs || 0);
              if (ageMs >= lingerMs) {
                dismissedMap.set(f.id, nowMs);
                continue;
              }
              expireAt = Math.max(nowMs + 2000, (f.estimatedTs || nowMs) + lingerMs);
              lingerExpireMap.set(f.id, expireAt);
            }
          }

          if (nowMs >= expireAt && nowMs - expireAt > 5000) {
            /* 息屏恢复等场景已超过到期时刻 5 秒以上时直接静默清理 */
            lingerExpireMap.delete(f.id);
            dismissedMap.set(f.id, nowMs);
            continue;
          }
          kept.push(f);
        } else {
          seenActiveIds.add(f.id);
          lingerExpireMap.delete(f.id);
          kept.push(f);
        }
      }

      savePersistedDismissed();
      return kept;
    }

    /**
     * 每秒检查当前视图是否有「已起飞」或「取消」满 30 秒的航班需要移出。
     * 每次仅返回最早到期的一条（{ flight, index }），确保多条同时到期时逐行错开播放左滑动画。
     */
    function popNextExpired(nowMs, direction) {
      if (lingerMs <= 0) return null;
      const dir = direction === "arr" ? "arr" : "dep";
      const targetList = dir === "arr" ? state.arrivals : state.departures;

      for (let i = 0; i < targetList.length; i++) {
        const f = targetList[i];
        if (!f || !isAutoDismissStatus(f.status, dir)) continue;
        const expireAt = lingerExpireMap.get(f.id);
        if (expireAt !== undefined && nowMs >= expireAt) {
          targetList.splice(i, 1);
          lingerExpireMap.delete(f.id);
          seenActiveIds.delete(f.id);
          dismissedMap.set(f.id, nowMs);
          savePersistedDismissed();
          saveCache();
          return { flight: f, index: i, direction: dir };
        }
      }
      return null;
    }

    /**
     * 按 ICAO / IATA 国际民航时长标准推算航站楼出港登机阶段（每秒随本地时钟更新，不额外消耗 API 额度）：
     * - 国际及港澳台地区航班（ICAO Annex 9 / IATA 标准）：
     *   ETD 前 ≤ 50 分钟 正在登机 · ≤ 25 分钟 催促登机 · ≤ 15 分钟 登机口关闭
     * - 国内航班（中国民航 / ICAO 区域标准）：
     *   ETD 前 ≤ 35 分钟 正在登机 · ≤ 20 分钟 催促登机 · ≤ 10 分钟 登机口关闭
     * - 延误判定严格遵循 ICAO D15（≥ 15 分钟）；真实接口返回的 延误/已起飞/取消 始终优先，绝不覆盖
     */
    function computeIcaoGateStatus(f, nowMs, isDemoMode) {
      /* 香港机管局等官方直连源自带真实航站楼登机现况，直接使用官方状态，绝不用本地推算覆盖 */
      if (f.hasOfficialGateStatus) return f.status;
      const baseStatus = f.apiStatus || f.status;
      if (!isDemoMode) {
        if (baseStatus !== "scheduled") return f.status;
      } else {
        if (f.status === "cancelled" || f.status === "delayed" || f.status === "departed") {
          return f.status;
        }
      }

      const targetTs = f.estimatedTs || f.scheduledTs || 0;
      const diffMin = (targetTs - nowMs) / 60000;
      const isIntl =
        typeof f.isInternational === "boolean"
          ? f.isInternational
          : global.FIDS_DICT.isInternationalRoute(config.airportCode, f.cityCode || "");

      const boardMin = isIntl ? 50 : 35;
      const finalMin = isIntl ? 25 : 20;
      const closeMin = isIntl ? 15 : 10;

      if (isDemoMode && diffMin <= 0) return "departed";
      if (diffMin <= closeMin) return "gate_closed";
      if (diffMin <= finalMin) return "final";
      if (diffMin <= boardMin) return "boarding";
      return "scheduled";
    }

    function applyIcaoStatusesToList(list, nowMs, isDemoMode) {
      let mutated = false;
      for (let i = 0; i < list.length; i++) {
        const f = list[i];
        if (!f) continue;
        const nextStatus = computeIcaoGateStatus(f, nowMs, isDemoMode);
        if (nextStatus !== f.status) {
          f.status = nextStatus;
          if (nextStatus === "departed" && lingerMs > 0 && !lingerExpireMap.has(f.id)) {
            lingerExpireMap.set(f.id, nowMs + lingerMs);
          }
          mutated = true;
        }
      }
      return mutated;
    }

    function advanceStatuses(nowMs) {
      return applyIcaoStatusesToList(state.departures, nowMs, state.isDemo);
    }

    function applyCachedPayload(parsed) {
      if (!parsed || !Array.isArray(parsed.departures) || !Array.isArray(parsed.arrivals)) return false;
      if (parsed.isDemo) return false;
      const nowMs = Date.now();
      if (Array.isArray(parsed.dismissed)) {
        mergeDismissedEntries(parsed.dismissed, nowMs);
      }
      state.departures = applyLingerPolicy(pruneByWindow(parsed.departures, nowMs), nowMs, "dep", false);
      applyIcaoStatusesToList(state.departures, nowMs, false);
      state.arrivals = selectArrivalsForBoard(
        applyLingerPolicy(pruneByWindow(parsed.arrivals, nowMs), nowMs, "arr", false),
        nowMs
      );
      state.lastSuccessTs = Number(parsed.savedAt) || 0;
      if (parsed.fetchedAtByDir) {
        fetchedAtByDir.dep = Number(parsed.fetchedAtByDir.dep) || 0;
        fetchedAtByDir.arr = Number(parsed.fetchedAtByDir.arr) || 0;
      }
      state.isDemo = false;
      state.providerLabel = parsed.providerLabel || "本地缓存";
      return state.departures.length > 0 || state.arrivals.length > 0;
    }

    function saveCache() {
      if (state.isDemo) return;
      const nowMs = Date.now();
      const cutoff = nowMs - DISMISSED_TTL_MS;
      const dismissedEntries = [];
      for (const [id, ts] of dismissedMap.entries()) {
        if (ts >= cutoff) dismissedEntries.push([id, ts]);
      }
      const payload = {
        savedAt: state.lastSuccessTs,
        fetchedAtByDir: { dep: fetchedAtByDir.dep, arr: fetchedAtByDir.arr },
        isDemo: state.isDemo,
        providerLabel: state.providerLabel,
        dismissed: dismissedEntries,
        departures: state.departures,
        arrivals: state.arrivals
      };
      let serialized = "";
      try {
        serialized = JSON.stringify(payload);
        global.localStorage.setItem(cacheKey, serialized);
      } catch (_) {
        /* 存储配额或隐私限制时静默降级 */
      }
      /* 同步持久化到统一目录 data/cache/{cacheFileName}（桌面壳内生效） */
      try {
        if (serialized && global.chrome && global.chrome.webview && typeof global.chrome.webview.postMessage === "function") {
          global.chrome.webview.postMessage(JSON.stringify({
            type: "saveCache",
            file: cacheFileName,
            payload: serialized
          }));
        }
      } catch (_) {
        /* 非桌面壳环境忽略 */
      }
    }

    function hydrateFromCache() {
      try {
        const raw = global.localStorage.getItem(cacheKey);
        if (!raw) return false;
        return applyCachedPayload(JSON.parse(raw));
      } catch (_) {
        return false;
      }
    }

    async function hydrateFromDiskCache() {
      try {
        const res = await fetch(`../data/cache/${cacheFileName}`, { cache: "no-store" });
        if (!res.ok) return false;
        const text = (await res.text()).replace(/^\uFEFF/, "");
        const parsed = JSON.parse(text);
        if (Array.isArray(parsed.dismissed)) {
          mergeDismissedEntries(parsed.dismissed, Date.now());
        }
        if (state.lastSuccessTs > 0 || state.departures.length > 0 || state.arrivals.length > 0) {
          return false;
        }
        const ok = applyCachedPayload(parsed);
        if (ok && callbacks && callbacks.onData) callbacks.onData(state, { source: "cache" });
        return ok;
      } catch (_) {
        return false;
      }
    }

    function isDirectionStale(dir, nowMs) {
      const d = dir === "arr" ? "arr" : "dep";
      const prov = global.FIDS_PROVIDERS.resolveProvider(config);
      const ttlMs = getEffectiveRefreshMs(prov);
      const last = fetchedAtByDir[d] || 0;
      if (!last) return true;
      return nowMs - last >= ttlMs;
    }

    function abortInFlight() {
      if (timeoutTimer) {
        clearTimeout(timeoutTimer);
        timeoutTimer = 0;
      }
      if (activeController) {
        activeController.abort();
        activeController = null;
      }
      state.inFlight = false;
    }

    function pruneExpired(nowMs) {
      const before = state.departures.length + state.arrivals.length;
      state.departures = pruneByWindow(state.departures, nowMs);
      state.arrivals = pruneByWindow(state.arrivals, nowMs);

      /* 定期清理超过 24 小时的历史淘汰记录，防止 Map/Set 随长时间运行累积 */
      const cutoff = nowMs - DISMISSED_TTL_MS;
      for (const [id, ts] of dismissedMap.entries()) {
        if (ts < cutoff) dismissedMap.delete(id);
      }
      const activeIds = new Set(
        state.departures.map((f) => f.id).concat(state.arrivals.map((f) => f.id))
      );
      for (const id of lingerExpireMap.keys()) {
        if (!activeIds.has(id)) lingerExpireMap.delete(id);
      }
      for (const id of seenActiveIds) {
        if (!activeIds.has(id)) seenActiveIds.delete(id);
      }

      return before !== state.departures.length + state.arrivals.length;
    }

    async function refresh(reason, activeDir) {
      const provider = global.FIDS_PROVIDERS.resolveProvider(config);
      const targetDir = activeDir === "arr" ? "arr" : "dep";
      const fetchDirs = provider.supportsPerDirection ? [targetDir] : ["dep", "arr"];

      if (!navigator.onLine && provider.name !== "mock") {
        markFailure(new Error("当前无网络连接"));
        return;
      }

      if (state.inFlight) {
        if (reason !== "manual" && reason !== "online" && reason !== "visible" && reason !== "switch") {
          return;
        }
        abortInFlight();
      }

      const controller = new AbortController();
      activeController = controller;
      state.inFlight = true;
      if (state.departures.length === 0 && state.arrivals.length === 0 && callbacks && callbacks.onStatusChange) {
        callbacks.onStatusChange(state);
      }
      const startedAt = performance.now();

      let timedOut = false;
      const timeoutMs = Math.max(5000, Number(config.requestTimeoutMs) || 25000);
      timeoutTimer = window.setTimeout(() => {
        if (activeController === controller) {
          timedOut = true;
          controller.abort();
        }
      }, timeoutMs);

      try {
        const result = await provider.fetchFlights(config.airportCode, {
          signal: controller.signal,
          windowPastHours: getPastWindowMs() / 3600000,
          windowFutureHours: Number(config.windowFutureHours) || 12,
          directions: fetchDirs,
          config
        });

        if (activeController !== controller) return;

        const nowMs = Date.now();
        const isDemoResult = Boolean(result.isDemo);
        state.lastLatencyMs = Math.max(1, Math.round(performance.now() - startedAt));
        if (Array.isArray(result.departures)) {
          let incomingDeps = result.departures;
          /* 当接口仅拉取 status=scheduled（避开白天高峰旧航班截断）时，原在屏临近起飞的航班若从列表消失，自动转入「已起飞」走完 30 秒左滑动画 */
          if (result.depStatusFilter === "scheduled" && state.departures.length > 0) {
            const incomingIds = new Set(incomingDeps.map((f) => f && f.id));
            const carryOver = [];
            for (let i = 0; i < state.departures.length; i++) {
              const prev = state.departures[i];
              if (!prev || incomingIds.has(prev.id) || dismissedMap.has(prev.id)) continue;
              if (lingerExpireMap.has(prev.id)) {
                carryOver.push(prev);
                continue;
              }
              if (seenActiveIds.has(prev.id) && prev.direction === "dep") {
                const targetTs = Math.max(prev.scheduledTs || 0, prev.estimatedTs || 0);
                if (nowMs >= targetTs - 15 * 60000) {
                  carryOver.push(Object.assign({}, prev, { apiStatus: "departed", status: "departed" }));
                }
              }
            }
            if (carryOver.length > 0) {
              incomingDeps = carryOver.concat(incomingDeps).sort((a, b) => a.scheduledTs - b.scheduledTs);
            }
          }
          state.departures = applyLingerPolicy(pruneByWindow(incomingDeps, nowMs), nowMs, "dep", isDemoResult);
          applyIcaoStatusesToList(state.departures, nowMs, isDemoResult);
          fetchedAtByDir.dep = nowMs;
        }
        if (Array.isArray(result.arrivals)) {
          state.arrivals = selectArrivalsForBoard(
            applyLingerPolicy(pruneByWindow(result.arrivals, nowMs), nowMs, "arr", isDemoResult),
            nowMs
          );
          fetchedAtByDir.arr = nowMs;
        }
        state.isDemo = false;
        state.needsApiKey = false;
        state.providerLabel = result.providerLabel || provider.label;
        state.lastSuccessTs = nowMs;
        state.offline = false;
        state.lastError = "";
        state.failureCount = 0;
        state.nextFetchTs = nowMs + getEffectiveRefreshMs(provider);

        state.inFlight = false;
        saveCache();
        if (callbacks && callbacks.onData) callbacks.onData(state, { source: "api", reason });
      } catch (err) {
        if (activeController !== controller) return;
        if (err && err.isConfigRequired) {
          state.inFlight = false;
          state.needsApiKey = true;
          state.offline = false;
          state.lastError = "";
          state.failureCount = 0;
          state.nextFetchTs = 0;
          if (callbacks && callbacks.onStatusChange) callbacks.onStatusChange(state);
          return;
        }
        if (timedOut) {
          markFailure(new Error(`接口响应超时（超过 ${Math.round(timeoutMs / 1000)} 秒）`));
          return;
        }
        if (err && err.name === "AbortError") return;
        const rawMsg = err && err.message ? String(err.message) : "";
        if (/failed to fetch|networkerror|load failed/i.test(rawMsg)) {
          markFailure(new Error("无法连接数据源服务器，请检查网络或代理"));
          return;
        }
        markFailure(err);
      } finally {
        if (activeController === controller) {
          clearTimeout(timeoutTimer);
          timeoutTimer = 0;
          activeController = null;
          state.inFlight = false;
        }
      }
    }

    function markFailure(err) {
      state.failureCount = Math.min(state.failureCount + 1, BACKOFF_STEPS_SEC.length);
      const baseDelaySec = BACKOFF_STEPS_SEC[state.failureCount - 1];
      const delaySec =
        err && Number.isFinite(err.retryAfterSeconds)
          ? Math.max(baseDelaySec, err.retryAfterSeconds)
          : baseDelaySec;

      if (state.departures.length === 0 && state.arrivals.length === 0) {
        hydrateFromCache();
      }

      const hasVisibleData = state.departures.length > 0 || state.arrivals.length > 0;
      const isHardError = Boolean(err && err.isHardError) || !navigator.onLine;
      /* 抗跨境偶发抖动：已有航班数据时，第 1 次瞬时网络超时/波动静默在 5 秒后自动补拉，不弹红条打扰；连续失败 ≥ 2 次或硬错误再提示离线 */
      const silentRetry = !isHardError && hasVisibleData && state.failureCount < 2;

      state.inFlight = false;
      state.offline = !silentRetry;
      state.lastError = err && err.message ? err.message : "网络连接失败";
      state.nextFetchTs = Date.now() + delaySec * 1000;

      if (callbacks && callbacks.onStatusChange) callbacks.onStatusChange(state);
    }

    function reconfigure(sourceChanged) {
      syncDerivedConfig();
      const prov = global.FIDS_PROVIDERS.resolveProvider(config);
      if (sourceChanged) {
        abortInFlight();
        state.departures = [];
        state.arrivals = [];
        state.isDemo = false;
        state.needsApiKey = false;
        state.providerLabel = prov.label;
        state.offline = false;
        state.lastError = "";
        state.lastSuccessTs = 0;
        state.failureCount = 0;
        state.nextFetchTs = 0;
        fetchedAtByDir.dep = 0;
        fetchedAtByDir.arr = 0;
        lingerExpireMap.clear();
        seenActiveIds.clear();
        loadPersistedDismissed();
      } else if (state.lastSuccessTs > 0) {
        state.nextFetchTs = state.lastSuccessTs + getEffectiveRefreshMs(prov);
      }
    }

    return {
      state,
      hydrateFromCache,
      hydrateFromDiskCache,
      isDirectionStale,
      reconfigure,
      refresh,
      abortInFlight,
      pruneExpired,
      popNextExpired,
      popNextExpiredDeparture: (nowMs) => popNextExpired(nowMs, "dep"),
      advanceStatuses,
      advanceDemoStatuses: advanceStatuses
    };
  }

  global.FIDS_STORE = { createFlightStore };
})(window);
