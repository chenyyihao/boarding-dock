/**
 * 独立航班数据源抽象层 (Data Provider Abstraction Layer)
 * -------------------------------------------------------------------
 * 所有数据源均实现统一接口：
 *   fetchFlights(airportCode, { signal, windowPastHours, windowFutureHours, config })
 *   -> Promise<{ departures: FlightRecord[], arrivals: FlightRecord[], isDemo: boolean, providerLabel: string }>
 *
 * 扩展新数据源（如飞常准企业接口）只需新增一个 Provider 对象并注册到 PROVIDERS 即可，无需改动 UI。
 */
(function (global) {
  "use strict";

  const DICT = global.FIDS_DICT;

  function pad2(n) {
    return String(n).padStart(2, "0");
  }

  function formatHM(date) {
    if (!(date instanceof Date) || Number.isNaN(date.getTime())) return "—";
    return `${pad2(date.getHours())}:${pad2(date.getMinutes())}`;
  }

  function formatDateKey(date) {
    if (!(date instanceof Date) || Number.isNaN(date.getTime())) return "0000-00-00";
    return `${date.getFullYear()}-${pad2(date.getMonth() + 1)}-${pad2(date.getDate())}`;
  }

  function formatFlightNumber(rawCode, fallbackCarrier) {
    const clean = String(rawCode || "").trim().toUpperCase().replace(/\s+/g, "");
    if (!clean) return "—";
    const m = clean.match(/^([A-Z0-9]{2})(\d+[A-Z]?)$/);
    if (m) return `${m[1]} ${m[2]}`;
    if (fallbackCarrier && /^\d+$/.test(clean)) {
      return `${String(fallbackCarrier).toUpperCase()} ${clean}`;
    }
    return clean;
  }

  function extractCarrierCode(flightNo, explicitCode) {
    if (explicitCode && String(explicitCode).trim()) {
      return String(explicitCode).trim().toUpperCase().slice(0, 2);
    }
    const clean = String(flightNo || "").trim().toUpperCase().replace(/\s+/g, "");
    const m = clean.match(/^([A-Z0-9]{2})\d/);
    return m ? m[1] : "";
  }

  function sanitizeAircraft(raw) {
    if (!raw) return "—";
    const str = String(raw).trim().toUpperCase();
    if (!str || str === "UNKNOWN") return "—";
    /* 将常见英文机型全称精简为标准四字码风格 */
    if (/777-300ER/.test(str)) return "B77W";
    if (/787-9/.test(str)) return "B789";
    if (/787-10/.test(str)) return "B78X";
    if (/787-8/.test(str)) return "B788";
    if (/747-8/.test(str)) return "B748";
    if (/737-800|737 MAX 8/.test(str)) return "B738";
    if (/350-900/.test(str)) return "A359";
    if (/330-300/.test(str)) return "A333";
    if (/330-200/.test(str)) return "A332";
    if (/321/.test(str)) return "A321";
    if (/320/.test(str)) return "A320";
    if (/380/.test(str)) return "A388";
    if (/919/.test(str)) return "C919";
    if (/ARJ21|C909/.test(str)) return "C909";
    return str.length > 6 ? str.slice(0, 6) : str;
  }

  function mapStatus(rawStatus, direction, scheduledTs, estimatedTs) {
    const s = String(rawStatus || "").trim().toLowerCase();
    if (s.includes("cancel")) return "cancelled";
    if (s.includes("divert")) return "diverted";
    if (s === "boarding_soon" || s === "boarding soon") return "boarding_soon";
    if (s.includes("close") && s.includes("gate")) return "gate_closed";
    if (s.includes("final") || s.includes("lastcall") || s.includes("closing")) return "final";
    if (s.includes("board") || s.includes("gateopen")) return "boarding";
    if (s.includes("delay")) return "delayed";
    if (s.includes("land") || s.includes("arriv")) {
      return direction === "dep" ? "departed" : "landed";
    }
    if (s.includes("depart")) return direction === "dep" ? "departed" : "inflight";
    if (s.includes("enroute") || s.includes("active") || s.includes("airborne") || s.includes("inflight")) {
      return direction === "dep" ? "departed" : "inflight";
    }
    /* 若无明确状态字段但预计时间晚于计划 15 分钟以上，归为延误 */
    if (scheduledTs && estimatedTs && estimatedTs - scheduledTs >= 15 * 60 * 1000) {
      return "delayed";
    }
    return "scheduled";
  }

  /**
   * 统一字段清洗器：确保任何残缺、异常接口数据都不会导致前端崩溃或 NaN
   */
  function normalizeFlight(raw, direction, todayKey) {
    const scheduledDate = raw.scheduledTs ? new Date(raw.scheduledTs) : null;
    const estimatedDate = raw.estimatedTs ? new Date(raw.estimatedTs) : scheduledDate;
    const schedTs = scheduledDate && !Number.isNaN(scheduledDate.getTime()) ? scheduledDate.getTime() : Date.now();
    const estTs = estimatedDate && !Number.isNaN(estimatedDate.getTime()) ? estimatedDate.getTime() : schedTs;

    const carrierCode = extractCarrierCode(raw.flightNo, raw.carrierCode);
    const flightNo = formatFlightNumber(raw.flightNo, carrierCode);
    const dateKey = formatDateKey(new Date(schedTs));
    const status = mapStatus(raw.status, direction, schedTs, estTs);

    const std = formatHM(new Date(schedTs));
    const etd = status === "cancelled" ? "—" : formatHM(new Date(estTs));
    const gateRaw = raw.gateOrBelt ? String(raw.gateOrBelt).trim().toUpperCase() : "";
    const gateOrBelt = status === "cancelled" || status === "diverted" ? "" : gateRaw;

    const isInternational =
      typeof raw.isInternational === "boolean"
        ? raw.isInternational
        : DICT.isInternationalRoute(raw.originIata, raw.destIata || raw.cityCode, raw.originIcao, raw.destIcao);

    return {
      id: `${flightNo.replace(/\s+/g, "")}_${dateKey}_${direction}`,
      direction,
      flightNo,
      carrierCode,
      airlineName: DICT.getAirlineName(carrierCode, raw.airlineName),
      cityCode: String(raw.cityCode || "").trim().toUpperCase(),
      cityName: raw.cityDisplayName || DICT.getCityName(raw.cityCode || raw.cityName),
      isInternational,
      hasOfficialGateStatus: Boolean(raw.hasOfficialGateStatus),
      scheduledTs: schedTs,
      estimatedTs: estTs,
      scheduledDate: dateKey,
      scheduledTime: std,
      estimatedTime: etd,
      apiStatus: status,
      status,
      gateOrBelt,
      divertTo: raw.divertTo ? DICT.getCityName(raw.divertTo) : "",
      aircraft: sanitizeAircraft(raw.aircraft),
      isNextDay: dateKey > todayKey
    };
  }

  /* =====================================================================
   * Provider 1: AeroDataBox API (RapidAPI)
   * 单次请求即可返回完整进出港、登机口、行李转盘、机型与动态状态
   * ===================================================================== */
  function toLocalIsoMinute(date) {
    return `${date.getFullYear()}-${pad2(date.getMonth() + 1)}-${pad2(date.getDate())}T${pad2(date.getHours())}:${pad2(date.getMinutes())}`;
  }

  function parseAeroTime(block) {
    if (!block) return null;
    const raw = block.utc || block.local;
    if (!raw) return null;
    const t = Date.parse(raw);
    return Number.isNaN(t) ? null : t;
  }

  const AeroDataBoxProvider = {
    name: "aerodatabox",
    label: "AeroDataBox 实时接口",
    async fetchFlights(airportCode, opts) {
      const cfg = opts.config;
      const now = Date.now();
      const from = new Date(now - (opts.windowPastHours || 2) * 3600000);
      const to = new Date(now + Math.min(10, opts.windowFutureHours || 6) * 3600000);
      const host = cfg.aeroDataBoxHost || "aerodatabox.p.rapidapi.com";
      const url =
        `https://${host}/flights/airports/iata/${encodeURIComponent(airportCode)}` +
        `/${toLocalIsoMinute(from)}/${toLocalIsoMinute(to)}` +
        `?withLeg=true&direction=Both&withCancelled=true&withCodeshared=false&withCargo=false&withPrivate=false`;

      const res = await fetch(url, {
        method: "GET",
        signal: opts.signal,
        headers: {
          "X-RapidAPI-Key": cfg.apiKey,
          "X-RapidAPI-Host": host
        }
      });

      if (res.status === 429) {
        const retryAfter = parseInt(res.headers.get("Retry-After") || "90", 10);
        const err = new Error("接口触发限流");
        err.retryAfterSeconds = Number.isFinite(retryAfter) ? retryAfter : 90;
        throw err;
      }
      if (!res.ok) {
        throw new Error(`接口返回异常状态码 ${res.status}`);
      }

      const data = await res.json();
      const todayKey = formatDateKey(new Date(now));

      const mapList = (arr, direction) => {
        if (!Array.isArray(arr)) return [];
        return arr
          .map((f) => {
            const selfLeg = direction === "dep" ? f.departure : f.arrival;
            const otherLeg = direction === "dep" ? f.arrival : f.departure;
            const schedTs = parseAeroTime(selfLeg && selfLeg.scheduledTime);
            const estTs =
              parseAeroTime(selfLeg && selfLeg.runwayTime) ||
              parseAeroTime(selfLeg && selfLeg.revisedTime) ||
              schedTs;
            return normalizeFlight(
              {
                flightNo: f.number,
                carrierCode: f.airline && f.airline.iata,
                airlineName: f.airline && f.airline.name,
                cityCode: otherLeg && otherLeg.airport && otherLeg.airport.iata,
                cityName: otherLeg && otherLeg.airport && (otherLeg.airport.municipalityName || otherLeg.airport.name),
                scheduledTs: schedTs,
                estimatedTs: estTs,
                status: f.status,
                gateOrBelt: direction === "dep" ? (selfLeg && selfLeg.gate) : (selfLeg && selfLeg.baggageBelt),
                aircraft: f.aircraft && f.aircraft.model
              },
              direction,
              todayKey
            );
          })
          .sort((a, b) => a.scheduledTs - b.scheduledTs);
      };

      return {
        departures: mapList(data.departures, "dep"),
        arrivals: mapList(data.arrivals, "arr"),
        isDemo: false,
        providerLabel: "AeroDataBox 实时"
      };
    }
  };

  /* =====================================================================
   * Provider 3: Aviationstack API
   * ===================================================================== */
  const AviationstackProvider = {
    name: "aviationstack",
    label: "Aviationstack 实时接口",
    async fetchFlights(airportCode, opts) {
      const cfg = opts.config;
      const proto = cfg.aviationstackProtocol === "https" ? "https" : "http";
      const base = `${proto}://api.aviationstack.com/v1/flights?access_key=${encodeURIComponent(cfg.apiKey)}&limit=60`;

      const [depRes, arrRes] = await Promise.all([
        fetch(`${base}&dep_iata=${encodeURIComponent(airportCode)}`, { signal: opts.signal }),
        fetch(`${base}&arr_iata=${encodeURIComponent(airportCode)}`, { signal: opts.signal })
      ]);

      if (depRes.status === 429 || arrRes.status === 429) {
        const err = new Error("接口触发限流");
        err.retryAfterSeconds = 90;
        throw err;
      }
      if (!depRes.ok || !arrRes.ok) {
        throw new Error(`接口返回异常状态码 ${depRes.status}/${arrRes.status}`);
      }

      const [depJson, arrJson] = await Promise.all([depRes.json(), arrRes.json()]);
      if (depJson.error) throw new Error(depJson.error.message || "出港接口错误");
      if (arrJson.error) throw new Error(arrJson.error.message || "进港接口错误");

      const todayKey = formatDateKey(new Date());
      const mapList = (rows, direction) => {
        if (!Array.isArray(rows)) return [];
        return rows
          .map((item) => {
            const selfLeg = direction === "dep" ? item.departure : item.arrival;
            const otherLeg = direction === "dep" ? item.arrival : item.departure;
            const schedTs = selfLeg && selfLeg.scheduled ? Date.parse(selfLeg.scheduled) : null;
            const estTs =
              (selfLeg && (selfLeg.actual || selfLeg.estimated) ? Date.parse(selfLeg.actual || selfLeg.estimated) : null) ||
              schedTs;
            const delayed = selfLeg && Number(selfLeg.delay) >= 15;
            return normalizeFlight(
              {
                flightNo: (item.flight && (item.flight.iata || item.flight.number)) || "",
                carrierCode: item.airline && item.airline.iata,
                airlineName: item.airline && item.airline.name,
                cityCode: otherLeg && otherLeg.iata,
                cityName: otherLeg && otherLeg.airport,
                scheduledTs: schedTs,
                estimatedTs: estTs,
                status: delayed && item.flight_status === "scheduled" ? "delayed" : item.flight_status,
                gateOrBelt: direction === "dep" ? (selfLeg && selfLeg.gate) : (selfLeg && selfLeg.baggage),
                aircraft: item.aircraft && (item.aircraft.iata || item.aircraft.icao)
              },
              direction,
              todayKey
            );
          })
          .sort((a, b) => a.scheduledTs - b.scheduledTs);
      };

      return {
        departures: mapList(depJson.data, "dep"),
        arrivals: mapList(arrJson.data, "arr"),
        isDemo: false,
        providerLabel: "Aviationstack 实时"
      };
    }
  };

  /* =====================================================================
   * Provider 3b: AirLabs API v9（免费注册即送 1000 次/月，无需信用卡）
   * - 支持按当前视图（出港 / 进港）按需单向拉取，节省 50% 月度额度
   * - 出港带 status=scheduled 跳过白天高峰前 100 条已起飞旧记录，确保 24 小时永不空屏
   * - 进港优先拉取 status=active（飞行中即将降落），深夜稀疏时段自动补充 status=scheduled
   * - 自动过滤代码共享重复项（cs_flight_iata），仅保留实际承运航班
   * - 优先使用 Unix 秒级时间戳，杜绝跨时区解析误差
   * ===================================================================== */
  const AirLabsProvider = {
    name: "airlabs",
    label: "AirLabs 实时接口",
    supportsPerDirection: true,
    async fetchFlights(airportCode, opts) {
      const cfg = opts.config;
      if (!cfg.apiKey || !String(cfg.apiKey).trim()) {
        const err = new Error("未配置 AirLabs API Key");
        err.isConfigRequired = true;
        err.isHardError = true;
        throw err;
      }
      const base = `https://airlabs.co/api/v9/schedules?api_key=${encodeURIComponent(cfg.apiKey)}`;
      const dirs = Array.isArray(opts.directions) && opts.directions.length > 0 ? opts.directions : ["dep", "arr"];
      const wantDep = dirs.includes("dep");
      const wantArr = dirs.includes("arr");

      const fetchOne = async (paramName, statusFilter, label) => {
        const timeoutMs = Math.max(5000, Number(cfg.requestTimeoutMs) || 25000);
        let json;

        if (hasWebViewNativeBridge()) {
          const msg = await sendNativeFetchRequest(
            "fetchAirLabsFlights",
            "airLabsResponse",
            {
              paramName,
              airport: airportCode,
              status: statusFilter || "",
              apiKey: cfg.apiKey,
              timeoutMs
            },
            opts.signal
          );
          if (!msg.ok) {
            if (msg.status === 429) {
              const err = new Error("AirLabs 接口触发限流");
              err.retryAfterSeconds = 120;
              err.isHardError = true;
              throw err;
            }
            const err = new Error(msg.error || `AirLabs ${label}接口返回状态码 ${msg.status || 0}`);
            if (msg.timedOut) err.isTimeout = true;
            throw err;
          }
          try {
            json = JSON.parse(msg.body || "{}");
          } catch (_) {
            throw new Error(`AirLabs ${label}接口数据解析失败`);
          }
        } else {
          const statusPart = statusFilter ? `&status=${encodeURIComponent(statusFilter)}` : "";
          const res = await fetch(`${base}&${paramName}=${encodeURIComponent(airportCode)}${statusPart}`, { signal: opts.signal });
          if (res.status === 429) {
            const err = new Error("AirLabs 接口触发限流");
            err.retryAfterSeconds = 120;
            err.isHardError = true;
            throw err;
          }
          if (!res.ok) {
            throw new Error(`AirLabs ${label}接口返回状态码 ${res.status}`);
          }
          json = await res.json();
        }

        if (json && json.error) {
          const code = String(json.error.code || "").toLowerCase();
          const msg = json.error.message || `${label}接口错误`;
          const isLimit = code.includes("limit") || code.includes("exceeded");
          const isKey = code.includes("key");
          const err = new Error(
            isLimit
              ? "AirLabs 月度额度已用尽"
              : isKey
                ? "AirLabs API Key 无效"
                : msg
          );
          if (isLimit) {
            err.retryAfterSeconds = 300;
            err.isHardError = true;
          } else if (isKey) {
            err.isHardError = true;
          }
          throw err;
        }
        return json;
      };

      const tasks = [];
      if (wantDep) tasks.push(fetchOne("dep_iata", "scheduled", "出港"));
      if (wantArr) tasks.push(fetchOne("arr_iata", "active", "进港"));
      const responses = await Promise.all(tasks);

      let depJson = null;
      let arrJson = null;
      let arrSchedJson = null;
      let idx = 0;
      if (wantDep) depJson = responses[idx++];
      if (wantArr) arrJson = responses[idx++];

      const nowMs = Date.now();
      const todayKey = formatDateKey(new Date(nowMs));
      const parseAirLabsTs = (isoStr, unixSec) => {
        if (unixSec !== null && unixSec !== undefined && Number.isFinite(Number(unixSec)) && Number(unixSec) > 0) {
          return Number(unixSec) * 1000;
        }
        if (!isoStr) return null;
        const normalized = String(isoStr).includes("T") ? String(isoStr) : String(isoStr).replace(" ", "T");
        const t = Date.parse(normalized);
        return Number.isNaN(t) ? null : t;
      };

      const mapList = (rows, direction) => {
        if (!Array.isArray(rows) || rows.length === 0) return [];
        /* 仅保留实际承运航班，过滤同一班次的多条代码共享重复记录 */
        const operating = rows.filter((item) => item && !item.cs_flight_iata && !item.cs_flight_number);
        const source = operating.length > 0 ? operating : rows;
        const seenIds = new Set();
        const mapped = [];

        for (let i = 0; i < source.length; i++) {
          const item = source[i];
          if (!item) continue;
          const isDep = direction === "dep";
          const schedTs = isDep
            ? parseAirLabsTs(item.dep_time, item.dep_time_ts)
            : parseAirLabsTs(item.arr_time, item.arr_time_ts);
          const estTs = isDep
            ? parseAirLabsTs(item.dep_actual || item.dep_estimated, item.dep_actual_ts || item.dep_estimated_ts) || schedTs
            : parseAirLabsTs(item.arr_actual || item.arr_estimated, item.arr_actual_ts || item.arr_estimated_ts) || schedTs;

          const rawSt = String(item.status || "scheduled").trim().toLowerCase();
          const dirDelay = Number(isDep ? item.dep_delayed : item.arr_delayed) || 0;
          const calcDelay = schedTs && estTs ? Math.round((estTs - schedTs) / 60000) : 0;
          const delayMin = Math.max(dirDelay, calcDelay);

          let finalStatus = rawSt;
          if (rawSt === "cancelled") {
            finalStatus = "cancelled";
          } else if (isDep) {
            if (rawSt === "active" || rawSt === "landed") {
              finalStatus = "departed";
            } else if (delayMin >= 15) {
              finalStatus = "delayed";
            } else {
              finalStatus = "scheduled";
            }
          } else {
            if (rawSt === "landed") {
              finalStatus = "landed";
            } else if (delayMin >= 15) {
              finalStatus = "delayed";
            } else if (rawSt === "active") {
              finalStatus = "inflight";
            } else {
              finalStatus = "scheduled";
            }
          }

          const record = normalizeFlight(
            {
              flightNo: item.flight_iata || item.flight_number || "",
              carrierCode: item.airline_iata,
              airlineName: item.airline_name,
              originIata: item.dep_iata || (isDep ? airportCode : ""),
              destIata: item.arr_iata || (isDep ? "" : airportCode),
              originIcao: item.dep_icao,
              destIcao: item.arr_icao,
              cityCode: isDep ? item.arr_iata : item.dep_iata,
              cityName: isDep ? item.arr_iata : item.dep_iata,
              scheduledTs: schedTs,
              estimatedTs: estTs,
              status: finalStatus,
              gateOrBelt: isDep ? item.dep_gate : item.arr_baggage,
              aircraft: item.aircraft_icao
            },
            direction,
            todayKey
          );

          if (!seenIds.has(record.id)) {
            seenIds.add(record.id);
            mapped.push(record);
          }
        }

        mapped.sort((a, b) => a.scheduledTs - b.scheduledTs);
        return mapped;
      };

      let arrivalsList = null;
      if (wantArr) {
        arrivalsList = mapList(arrJson && arrJson.response, "arr");
        const minWanted = Math.min(6, Number(cfg.pageSize) || 9);
        const upcomingArrCount = arrivalsList.filter((f) => Math.max(f.scheduledTs, f.estimatedTs) >= nowMs).length;
        /* 深夜稀疏时段在飞进港航班不足时，自动补查一次 scheduled 计划进港并合并去重 */
        if (upcomingArrCount < minWanted) {
          try {
            arrSchedJson = await fetchOne("arr_iata", "scheduled", "进港计划");
            const extra = mapList(arrSchedJson && arrSchedJson.response, "arr");
            const existingIds = new Set(arrivalsList.map((f) => f.id));
            for (let i = 0; i < extra.length; i++) {
              if (!existingIds.has(extra[i].id)) {
                existingIds.add(extra[i].id);
                arrivalsList.push(extra[i]);
              }
            }
            arrivalsList.sort((a, b) => a.scheduledTs - b.scheduledTs);
          } catch (_) {
            /* 补充查询失败时保留已有在飞航班，不影响正常展示 */
          }
        }
      }

      const latestResp = arrSchedJson || arrJson || depJson;
      const remain =
        latestResp &&
        latestResp.request &&
        latestResp.request.key &&
        Number.isFinite(Number(latestResp.request.key.limits_total))
          ? Number(latestResp.request.key.limits_total)
          : null;

      const out = {
        isDemo: false,
        depStatusFilter: wantDep ? "scheduled" : "",
        providerLabel: remain !== null ? `AirLabs 实时（余 ${remain} 次）` : "AirLabs 实时"
      };
      if (wantDep) out.departures = mapList(depJson && depJson.response, "dep");
      if (wantArr) out.arrivals = arrivalsList || [];
      return out;
    }
  };

  /* =====================================================================
   * 桌面壳原生 C# 直连通道桥接（AirLabs 与香港机管局共用）：
   * - 走 .NET 10 SocketsHttpHandler（HTTP/2 连接池 + 强制国内直连 + 优选 IP 自动回退 DNS）
   * - 支持 AbortSignal 即时通知 C# 取消底层套接字，杜绝孤儿连接
   * ===================================================================== */
  const nativePendingReqs = new Map();
  let nativeReqSeq = 0;
  let nativeListenerBound = false;

  function hasWebViewNativeBridge() {
    return Boolean(global.chrome && global.chrome.webview && typeof global.chrome.webview.postMessage === "function");
  }

  function ensureNativeBridgeListener() {
    if (nativeListenerBound) return;
    if (!global.chrome || !global.chrome.webview || typeof global.chrome.webview.addEventListener !== "function") {
      return;
    }
    nativeListenerBound = true;
    global.chrome.webview.addEventListener("message", (ev) => {
      const msg =
        typeof ev.data === "string"
          ? (() => { try { return JSON.parse(ev.data); } catch (_) { return null; } })()
          : ev.data;
      if (!msg || !msg.reqId) return;
      if (msg.type !== "hkgFlightsResponse" && msg.type !== "airLabsResponse") return;
      const pending = nativePendingReqs.get(msg.reqId);
      if (!pending || pending.expectType !== msg.type) return;
      nativePendingReqs.delete(msg.reqId);
      if (pending.cleanup) pending.cleanup();
      pending.resolve(msg);
    });
  }

  function sendNativeFetchRequest(reqType, expectType, extraPayload, signal) {
    if (signal && signal.aborted) {
      return Promise.reject(new DOMException("请求已取消", "AbortError"));
    }
    ensureNativeBridgeListener();
    return new Promise((resolve, reject) => {
      const reqId = `nf_${Date.now()}_${++nativeReqSeq}`;
      const onAbort = () => {
        if (nativePendingReqs.delete(reqId)) {
          try {
            global.chrome.webview.postMessage(JSON.stringify({ type: "cancelNativeFetch", reqId }));
          } catch (_) {
            /* 忽略 */
          }
          reject(new DOMException("请求已取消", "AbortError"));
        }
      };
      const cleanup = () => {
        if (signal) signal.removeEventListener("abort", onAbort);
      };
      if (signal) signal.addEventListener("abort", onAbort, { once: true });
      nativePendingReqs.set(reqId, { expectType, resolve, reject, cleanup });
      try {
        global.chrome.webview.postMessage(
          JSON.stringify(Object.assign({ type: reqType, reqId }, extraPayload))
        );
      } catch (err) {
        nativePendingReqs.delete(reqId);
        cleanup();
        reject(err);
      }
    });
  }

  function fetchHkgDayRaw(dateStr, isArrival, signal, timeoutMs) {
    if (signal && signal.aborted) {
      return Promise.reject(new DOMException("请求已取消", "AbortError"));
    }

    if (hasWebViewNativeBridge()) {
      return sendNativeFetchRequest(
        "fetchHkgFlights",
        "hkgFlightsResponse",
        {
          date: dateStr,
          arrival: Boolean(isArrival),
          timeoutMs: Math.max(5000, Number(timeoutMs) || 15000)
        },
        signal
      ).then((msg) => {
        if (!msg.ok) {
          const err = new Error(msg.error || `香港机场接口返回异常 (${msg.status || 0})`);
          if (msg.timedOut) err.isTimeout = true;
          throw err;
        }
        try {
          return JSON.parse(msg.body || "[]");
        } catch (_) {
          throw new Error("香港机场接口返回数据解析失败");
        }
      });
    }

    /* 非桌面壳环境（如调试脚本）直接调用公开接口 */
    const url =
      `https://www.hongkongairport.com/flightinfo-rest/rest/flights/past` +
      `?date=${encodeURIComponent(dateStr)}&lang=zh_CN&cargo=false&arrival=${isArrival ? "true" : "false"}`;
    return fetch(url, { signal }).then((res) => {
      if (!res.ok) throw new Error(`香港机场接口返回状态码 ${res.status}`);
      return res.json();
    });
  }

  function getHkgDateInfo(nowMs) {
    const hkgNow = new Date(nowMs + 8 * 3600000);
    const fmt = (d) => `${d.getUTCFullYear()}-${pad2(d.getUTCMonth() + 1)}-${pad2(d.getUTCDate())}`;
    const todayStr = fmt(hkgNow);
    const tomorrowStr = fmt(new Date(nowMs + (8 + 24) * 3600000));
    return {
      todayStr,
      tomorrowStr,
      hour: hkgNow.getUTCHours()
    };
  }

  function parseHkgTs(dateStr, hhmm) {
    if (!dateStr || !hhmm) return null;
    const m = String(hhmm).trim().match(/^(\d{1,2}):(\d{2})$/);
    if (!m) return null;
    const t = Date.parse(`${dateStr}T${pad2(Number(m[1]))}:${m[2]}:00+08:00`);
    return Number.isNaN(t) ? null : t;
  }

  function parseHkgStatusTime(statusText, bucketDateStr, schedTs) {
    if (!statusText) return null;
    const m = String(statusText).match(/(\d{1,2}:\d{2})(?:\s*\((\d{2})\/(\d{2})\/(\d{4})\))?/);
    if (!m) return null;
    const hm = m[1];
    const explicitDate = m[2] && m[3] && m[4] ? `${m[4]}-${m[3]}-${m[2]}` : "";
    let ts = parseHkgTs(explicitDate || bucketDateStr, hm);
    if (ts === null) return null;
    /* 未携带显式日期的跨午夜预计/实飞时刻校准 */
    if (!explicitDate && schedTs) {
      if (ts < schedTs - 6 * 3600000) ts += 24 * 3600000;
      else if (ts > schedTs + 18 * 3600000) ts -= 24 * 3600000;
    }
    return ts;
  }

  function mapHkgStatus(rawStatus, isDep, schedTs, estTs, nowMs) {
    const text = String(rawStatus || "").trim();
    const low = text.toLowerCase();
    if (text.includes("取消") || low.includes("cancel")) return "cancelled";

    if (isDep) {
      if (text.includes("启航") || text.includes("起飞") || low.includes("depart")) return "departed";
      if (text.includes("截止登机") || text.includes("登机口关闭") || text.includes("闸口已关闭") || low.includes("gate closed")) {
        return "gate_closed";
      }
      if (text.includes("最后召集") || low.includes("final")) return "final";
      if (text.includes("现正登机") || text.includes("正在登机") || (low.includes("boarding") && !text.includes("预备"))) {
        return "boarding";
      }
      if (text.includes("预备登机") || low.includes("boarding soon")) return "boarding_soon";
      if (text.includes("延误") || text.includes("延迟") || low.includes("delay")) return "delayed";
      if (schedTs && estTs && estTs - schedTs >= 15 * 60000) return "delayed";
      return "scheduled";
    }

    if (text.includes("备降") || text.includes("转飞") || low.includes("divert")) return "diverted";
    if (text.includes("到闸口") || text.includes("着陆") || text.includes("抵港") || text.includes("已到达") || low.includes("at gate") || low.includes("land")) {
      return "landed";
    }
    if (text.includes("延误") || text.includes("延迟") || low.includes("delay")) return "delayed";
    if (schedTs && estTs && estTs - schedTs >= 15 * 60000) return "delayed";
    if ((text.includes("预计") || low.includes("est")) && estTs && estTs - nowMs <= 90 * 60000) {
      return "inflight";
    }
    return "scheduled";
  }

  function mapHkgBuckets(dayPayloads, direction, nowMs) {
    const isDep = direction === "dep";
    const todayKey = formatDateKey(new Date(nowMs));
    const seenIds = new Set();
    const mapped = [];

    for (let p = 0; p < dayPayloads.length; p++) {
      const buckets = dayPayloads[p];
      if (!Array.isArray(buckets)) continue;
      for (let b = 0; b < buckets.length; b++) {
        const bucket = buckets[b];
        if (!bucket || !Array.isArray(bucket.list)) continue;
        const bucketDate = String(bucket.date || "").trim();
        if (!/^\d{4}-\d{2}-\d{2}$/.test(bucketDate)) continue;

        for (let i = 0; i < bucket.list.length; i++) {
          const item = bucket.list[i];
          if (!item || !Array.isArray(item.flight) || item.flight.length === 0) continue;
          const primary = item.flight[0];
          if (!primary || !primary.no) continue;

          const schedTs = parseHkgTs(bucketDate, item.time);
          if (!schedTs) continue;

          const rawStatus = String(item.status || "").trim();
          const parsedEst = parseHkgStatusTime(rawStatus, bucketDate, schedTs);
          const estTs = parsedEst || schedTs;
          const status = mapHkgStatus(rawStatus, isDep, schedTs, estTs, nowMs);

          const rawCodes = isDep ? item.destination : item.origin;
          const codes = Array.isArray(rawCodes)
            ? rawCodes.map((c) => String(c || "").trim().toUpperCase()).filter(Boolean)
            : [];
          const cityCode = codes.length > 0 ? codes[codes.length - 1] : "";
          const cityDisplayName =
            codes.length > 1
              ? codes.map((c) => DICT.getCityName(c).split("/")[0]).join(" / ")
              : "";

          const record = normalizeFlight(
            {
              flightNo: primary.no,
              carrierCode: "",
              originIata: isDep ? "HKG" : cityCode,
              destIata: isDep ? cityCode : "HKG",
              cityCode,
              cityDisplayName,
              isInternational: true,
              hasOfficialGateStatus: true,
              scheduledTs: schedTs,
              estimatedTs: estTs,
              status,
              gateOrBelt: isDep ? item.gate : item.baggage,
              aircraft: ""
            },
            direction,
            todayKey
          );

          if (!seenIds.has(record.id)) {
            seenIds.add(record.id);
            mapped.push(record);
          }
        }
      }
    }

    mapped.sort((a, b) => a.scheduledTs - b.scheduledTs);
    return mapped;
  }

  const HKGOfficialProvider = {
    name: "hkg",
    label: "香港机管局官方实时",
    supportsPerDirection: true,
    maxAutoRefreshSeconds: 60,
    async fetchFlights(airportCode, opts) {
      const dirs = Array.isArray(opts.directions) && opts.directions.length > 0 ? opts.directions : ["dep", "arr"];
      const wantDep = dirs.includes("dep");
      const wantArr = dirs.includes("arr");
      const nowMs = Date.now();
      const { todayStr, tomorrowStr, hour } = getHkgDateInfo(nowMs);
      const includeTomorrow = hour >= 18;

      const timeoutMs = Math.max(8000, Number(opts.config && opts.config.requestTimeoutMs) || 20000);
      const fetchDir = async (isArrival) => {
        if (!includeTomorrow) {
          const todayData = await fetchHkgDayRaw(todayStr, isArrival, opts.signal, timeoutMs);
          return [todayData];
        }
        const results = await Promise.allSettled([
          fetchHkgDayRaw(todayStr, isArrival, opts.signal, timeoutMs),
          fetchHkgDayRaw(tomorrowStr, isArrival, opts.signal, timeoutMs)
        ]);
        if (results[0].status === "rejected") {
          throw results[0].reason;
        }
        const payloads = [results[0].value];
        if (results[1].status === "fulfilled") {
          payloads.push(results[1].value);
        }
        return payloads;
      };

      const tasks = [];
      if (wantDep) tasks.push(fetchDir(false));
      if (wantArr) tasks.push(fetchDir(true));
      const dirPayloads = await Promise.all(tasks);

      const out = {
        isDemo: false,
        providerLabel: "香港机管局官方实时（免费无限次）"
      };
      let idx = 0;
      if (wantDep) out.departures = mapHkgBuckets(dirPayloads[idx++], "dep", nowMs);
      if (wantArr) out.arrivals = mapHkgBuckets(dirPayloads[idx++], "arr", nowMs);
      return out;
    }
  };

  /* =====================================================================
   * Provider 4: 自定义代理接口（如对接飞常准或自建中转服务）
   * ===================================================================== */
  const CustomProxyProvider = {
    name: "custom",
    label: "自定义接口",
    async fetchFlights(airportCode, opts) {
      const cfg = opts.config;
      const url = String(cfg.customApiUrl || "").replace("{airport}", encodeURIComponent(airportCode));
      if (!url) throw new Error("未配置自定义接口地址");
      const headers = {};
      if (cfg.apiKey) headers["Authorization"] = `Bearer ${cfg.apiKey}`;

      const res = await fetch(url, { signal: opts.signal, headers });
      if (res.status === 429) {
        const err = new Error("接口触发限流");
        err.retryAfterSeconds = 60;
        throw err;
      }
      if (!res.ok) throw new Error(`自定义接口返回 ${res.status}`);
      const data = await res.json();
      const todayKey = formatDateKey(new Date());
      const normalizeArr = (arr, dir) =>
        (Array.isArray(arr) ? arr : [])
          .map((item) => normalizeFlight(item, dir, todayKey))
          .sort((a, b) => a.scheduledTs - b.scheduledTs);

      return {
        departures: normalizeArr(data.departures, "dep"),
        arrivals: normalizeArr(data.arrivals, "arr"),
        isDemo: Boolean(data.isDemo),
        providerLabel: data.providerLabel || "自定义实时接口"
      };
    }
  };

  const PROVIDERS = {
    airlabs: AirLabsProvider,
    hkg: HKGOfficialProvider,
    aerodatabox: AeroDataBoxProvider,
    aviationstack: AviationstackProvider,
    custom: CustomProxyProvider
  };

  function resolveProvider(config) {
    const requested = String(config.provider || "airlabs").trim().toLowerCase();
    const airport = String(config.airportCode || "").trim().toUpperCase();
    if (requested === "custom") return PROVIDERS.custom;
    /* 香港机场（HKG）自动路由至香港机管局免费官方实时源（0 额度消耗 · 真实登机口与官方登机状态） */
    if (airport === "HKG") return PROVIDERS.hkg;
    if (requested !== "hkg" && PROVIDERS[requested]) {
      return PROVIDERS[requested];
    }
    return PROVIDERS.airlabs;
  }

  global.FIDS_PROVIDERS = {
    PROVIDERS,
    resolveProvider,
    normalizeFlight,
    mapHkgBuckets,
    formatHM,
    formatDateKey
  };
})(window);
