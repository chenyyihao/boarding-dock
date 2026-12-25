import Foundation
import Network
import Security
import os

struct CloudflareProbeItem: Sendable {
    let ip: String
    let latencyMs: Int
}

struct NativeFetchResult: Sendable {
    let ok: Bool
    let status: Int
    let body: String
    let error: String
    let timedOut: Bool
}

/// macOS 原生直连网络引擎：
/// - 支持强制绕过系统代理（connectionProxyDictionary = [:]）与超时静默单次重试
/// - 使用 Apple Network.framework 对 24 个官方 Cloudflare Anycast 节点进行真实 TLS SNI 握手测速（0 API 额度）
/// - 支持按 reqId 随时取消在途请求（响应前端 AbortController）
actor DirectNetworkService {
    private static let officialCloudflareCandidates: [String] = [
        "104.21.16.1", "104.21.32.1", "104.21.48.1", "104.21.64.1", "104.21.80.1",
        "104.16.51.111", "104.16.132.229", "104.16.248.249",
        "104.17.148.22", "104.17.209.9",
        "104.18.2.161", "104.18.3.161", "104.18.26.120",
        "104.26.10.1", "104.26.12.1",
        "162.159.135.42", "162.159.136.42",
        "172.64.147.1", "172.64.155.1",
        "172.67.128.1", "172.67.168.1", "172.67.210.1",
        "188.114.96.3", "188.114.97.3"
    ]

    private static let probeQueue = DispatchQueue(
        label: "io.github.chenyyihao.boarding-dock.cfprobe",
        qos: .userInitiated,
        attributes: .concurrent
    )

    private var directConnect: Bool
    private var activeSession: URLSession
    private var inFlightTasks: [String: Task<Void, Never>] = [:]

    init(directConnect: Bool) {
        self.directConnect = directConnect
        self.activeSession = Self.makeSession(directConnect: directConnect)
    }

    func reconfigure(directConnect: Bool) {
        guard self.directConnect != directConnect else { return }
        self.directConnect = directConnect
        let old = activeSession
        activeSession = Self.makeSession(directConnect: directConnect)
        old.finishTasksAndInvalidate()
    }

    func registerTask(reqId: String, task: Task<Void, Never>) {
        inFlightTasks[reqId]?.cancel()
        inFlightTasks[reqId] = task
    }

    func finishTask(reqId: String) {
        inFlightTasks.removeValue(forKey: reqId)
    }

    func cancelRequest(reqId: String) {
        inFlightTasks.removeValue(forKey: reqId)?.cancel()
    }

    func cancelAll() {
        for (_, task) in inFlightTasks { task.cancel() }
        inFlightTasks.removeAll()
    }

    func fetchHkgFlights(dateStr: String, isArrival: Bool, timeoutMs: Int) async -> NativeFetchResult {
        guard dateStr.range(of: #"^\d{4}-\d{2}-\d{2}$"#, options: .regularExpression) != nil else {
            return NativeFetchResult(ok: false, status: 400, body: "", error: "日期格式无效", timedOut: false)
        }
        let urlStr = "https://www.hongkongairport.com/flightinfo-rest/rest/flights/past?date=\(dateStr)&lang=zh_CN&cargo=false&arrival=\(isArrival ? "true" : "false")"
        return await executeGet(urlString: urlStr, timeoutMs: timeoutMs, label: "香港机场接口")
    }

    func fetchAirLabsFlights(
        paramName: String,
        airport: String,
        statusFilter: String,
        apiKey: String,
        timeoutMs: Int
    ) async -> NativeFetchResult {
        let cleanAirport = airport.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
        let cleanStatus = statusFilter.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let cleanKey = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)

        let allowedStatuses: Set<String> = ["", "scheduled", "active", "landed", "cancelled"]
        guard (paramName == "dep_iata" || paramName == "arr_iata"),
              cleanAirport.range(of: #"^[A-Z0-9]{3}$"#, options: .regularExpression) != nil,
              allowedStatuses.contains(cleanStatus),
              !cleanKey.isEmpty, cleanKey.count <= 128 else {
            return NativeFetchResult(ok: false, status: 400, body: "", error: "AirLabs 请求参数无效", timedOut: false)
        }

        var comps = URLComponents(string: "https://airlabs.co/api/v9/schedules")!
        var items = [
            URLQueryItem(name: "api_key", value: cleanKey),
            URLQueryItem(name: paramName, value: cleanAirport)
        ]
        if !cleanStatus.isEmpty {
            items.append(URLQueryItem(name: "status", value: cleanStatus))
        }
        comps.queryItems = items
        guard let urlStr = comps.url?.absoluteString else {
            return NativeFetchResult(ok: false, status: 400, body: "", error: "AirLabs URL 构造失败", timedOut: false)
        }
        return await executeGet(urlString: urlStr, timeoutMs: timeoutMs, label: "AirLabs 接口")
    }

    private func executeGet(urlString: String, timeoutMs: Int, label: String) async -> NativeFetchResult {
        guard let url = URL(string: urlString) else {
            return NativeFetchResult(ok: false, status: 400, body: "", error: "无效请求地址", timedOut: false)
        }

        let clampedSec = Double(min(max(timeoutMs, 5000), 45000)) / 1000.0
        let firstTimeout = min(9.5, max(5.0, clampedSec * 0.55))

        // 首次采用较短预算，若遇到跨境偶发丢包/超时（未产生任何 HTTP 响应，0 额度损耗）重建连接池重试一次
        for attempt in 0..<2 {
            if Task.isCancelled {
                return NativeFetchResult(ok: false, status: 0, body: "", error: "请求已取消", timedOut: false)
            }
            let session = activeSession
            var req = URLRequest(url: url)
            req.httpMethod = "GET"
            req.cachePolicy = .reloadIgnoringLocalCacheData
            req.timeoutInterval = attempt == 0 ? firstTimeout : clampedSec

            do {
                let (data, resp) = try await session.data(for: req)
                let status = (resp as? HTTPURLResponse)?.statusCode ?? 0
                let body = String(data: data, encoding: .utf8) ?? ""
                if (200..<300).contains(status) {
                    return NativeFetchResult(ok: true, status: status, body: body, error: "", timedOut: false)
                }
                return NativeFetchResult(ok: false, status: status, body: body, error: "\(label)返回状态码 \(status)", timedOut: false)
            } catch let urlErr as URLError {
                if urlErr.code == .cancelled || Task.isCancelled {
                    return NativeFetchResult(ok: false, status: 0, body: "", error: "请求已取消", timedOut: false)
                }
                if attempt == 0 {
                    let old = activeSession
                    activeSession = Self.makeSession(directConnect: directConnect)
                    old.finishTasksAndInvalidate()
                    continue
                }
                let isTimeout = urlErr.code == .timedOut
                let sec = max(1, Int(round(clampedSec)))
                let msg = isTimeout ? "接口响应超时（超过 \(sec) 秒）" : urlErr.localizedDescription
                return NativeFetchResult(ok: false, status: 0, body: "", error: msg, timedOut: isTimeout)
            } catch {
                if Task.isCancelled {
                    return NativeFetchResult(ok: false, status: 0, body: "", error: "请求已取消", timedOut: false)
                }
                return NativeFetchResult(ok: false, status: 0, body: "", error: error.localizedDescription, timedOut: false)
            }
        }

        return NativeFetchResult(ok: false, status: 0, body: "", error: "网络连接失败", timedOut: false)
    }

    /// 并发探测官方 Cloudflare Anycast 边缘节点对 airlabs.co 的真实 TCP + TLS 握手耗时（0 API 额度）
    nonisolated func probeCloudflareIps(targetHost: String = "airlabs.co") async -> [CloudflareProbeItem] {
        await withTaskGroup(of: CloudflareProbeItem?.self) { group in
            for ip in Self.officialCloudflareCandidates {
                group.addTask {
                    await Self.probeSingleIP(ip, targetHost: targetHost, timeoutSec: 2.4)
                }
            }
            var results: [CloudflareProbeItem] = []
            for await item in group {
                if let item { results.append(item) }
            }
            return results.sorted { $0.latencyMs < $1.latencyMs }
        }
    }

    private nonisolated static func probeSingleIP(_ ip: String, targetHost: String, timeoutSec: Double) async -> CloudflareProbeItem? {
        guard let port = NWEndpoint.Port(rawValue: 443) else { return nil }
        let tlsOptions = NWProtocolTLS.Options()
        sec_protocol_options_set_tls_server_name(tlsOptions.securityProtocolOptions, targetHost)
        let params = NWParameters(tls: tlsOptions)
        let conn = NWConnection(host: NWEndpoint.Host(ip), port: port, using: params)
        let start = CFAbsoluteTimeGetCurrent()

        return await withCheckedContinuation { continuation in
            let finished = OSAllocatedUnfairLock(initialState: false)

            @Sendable func finish(_ value: CloudflareProbeItem?) {
                let shouldResume = finished.withLock { done -> Bool in
                    if done { return false }
                    done = true
                    return true
                }
                guard shouldResume else { return }
                conn.stateUpdateHandler = nil
                conn.cancel()
                continuation.resume(returning: value)
            }

            conn.stateUpdateHandler = { state in
                switch state {
                case .ready:
                    let ms = max(1, Int(round((CFAbsoluteTimeGetCurrent() - start) * 1000.0)))
                    finish(CloudflareProbeItem(ip: ip, latencyMs: ms))
                case .failed, .cancelled:
                    finish(nil)
                default:
                    break
                }
            }

            conn.start(queue: probeQueue)
            probeQueue.asyncAfter(deadline: .now() + timeoutSec) {
                finish(nil)
            }
        }
    }

    private static func makeSession(directConnect: Bool) -> URLSession {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.waitsForConnectivity = false
        cfg.httpMaximumConnectionsPerHost = 8
        cfg.requestCachePolicy = .reloadIgnoringLocalCacheData
        cfg.urlCache = nil
        cfg.httpAdditionalHeaders = [
            "User-Agent": "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15",
            "Accept": "application/json"
        ]
        if directConnect {
            // 空代理字典可让 CFNetwork/URLSession 绕过系统代理直连本机网络
            cfg.connectionProxyDictionary = [:]
        }
        return URLSession(configuration: cfg)
    }
}
