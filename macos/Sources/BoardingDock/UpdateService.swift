import AppKit
import CryptoKit
import Foundation

struct UpdateInfo: Sendable {
    let currentVersion: String
    let latestVersion: String
    let hasUpdate: Bool
    let releaseName: String
    let releaseNotes: String
    let publishedAt: String
    let releaseUrl: String
    let downloadUrl: String
    let assetName: String
    let assetSize: Int64
    let expectedSha256: String
    let noReleaseYet: Bool
    let errorMessage: String
}

struct UpdateDownloadProgress: Sendable {
    let stage: String
    let percent: Int
    let downloadedBytes: Int64
    let totalBytes: Int64
    let speedBytesPerSec: Double
    let message: String
}

/// 基于 GitHub Releases 的 macOS 自更新服务：
/// - 自动匹配最新正式 Release 中的 .dmg 安装镜像（并自动提取正文或 SHA256SUMS.txt 中的校验码）
/// - 系统代理优先，代理异常或返回 400/407/502/503/504 时自动回退本机直连
/// - 流式下载并实时回报进度与速率，使用 CryptoKit 校验 SHA-256，校验通过后自动挂载打开 .dmg
enum UpdateService {
    static let defaultRepo = "chenyyihao/boarding-dock"
    private static let userAgent = "BoardingDock-macOS-Updater/1.0"

    private static let proxySession: URLSession = makeSession(useSystemProxy: true)
    private static let directSession: URLSession = makeSession(useSystemProxy: false)

    static func currentVersion() -> String {
        if let v = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String, !v.isEmpty {
            return normalizeVersion(v)
        }
        return "1.0.0"
    }

    static func normalizeVersion(_ raw: String?) -> String {
        guard var s = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !s.isEmpty else {
            return "0.0.0"
        }
        while s.hasPrefix("v") || s.hasPrefix("V") {
            s.removeFirst()
            s = s.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        return s.isEmpty ? "0.0.0" : s
    }

    static func compareVersions(_ rawA: String?, _ rawB: String?) -> Int {
        let a = parseSemVer(rawA)
        let b = parseSemVer(rawB)
        let maxLen = max(a.nums.count, b.nums.count)
        for i in 0..<maxLen {
            let va = i < a.nums.count ? a.nums[i] : 0
            let vb = i < b.nums.count ? b.nums[i] : 0
            if va != vb { return va < vb ? -1 : 1 }
        }
        if a.pre.isEmpty && b.pre.isEmpty { return 0 }
        if a.pre.isEmpty { return 1 }
        if b.pre.isEmpty { return -1 }
        let cmp = a.pre.caseInsensitiveCompare(b.pre)
        return cmp == .orderedSame ? 0 : (cmp == .orderedAscending ? -1 : 1)
    }

    static func isNewer(_ candidate: String?, than current: String?) -> Bool {
        compareVersions(candidate, current) > 0
    }

    private static func parseSemVer(_ raw: String?) -> (nums: [Int], pre: String) {
        var s = normalizeVersion(raw)
        if let plus = s.firstIndex(of: "+") { s = String(s[..<plus]) }
        var pre = ""
        if let dash = s.firstIndex(of: "-") {
            pre = String(s[s.index(after: dash)...]).trimmingCharacters(in: .whitespaces)
            s = String(s[..<dash])
        }
        let parts = s.split(separator: ".")
        var nums = Array(repeating: 0, count: max(3, parts.count))
        for (i, part) in parts.enumerated() {
            let digits = part.prefix { $0.isNumber }
            nums[i] = Int(digits) ?? 0
        }
        return (nums, pre)
    }

    static func checkForUpdate(repoOverride: String? = nil) async -> UpdateInfo {
        let current = currentVersion()
        let repo = (repoOverride?.trimmingCharacters(in: CharacterSet(charactersIn: " /"))).flatMap { $0.isEmpty ? nil : $0 } ?? defaultRepo
        let fallbackUrl = "https://github.com/\(repo)/releases/latest"
        guard let url = URL(string: "https://api.github.com/repos/\(repo)/releases/latest") else {
            return makeErrorInfo(current: current, releaseUrl: fallbackUrl, message: "更新仓库地址无效")
        }

        do {
            let (data, status) = try await fetchDataWithFallback(url: url, timeout: 10)
            if status == 404 {
                return UpdateInfo(
                    currentVersion: current, latestVersion: current, hasUpdate: false,
                    releaseName: "v\(current)", releaseNotes: "", publishedAt: "",
                    releaseUrl: fallbackUrl, downloadUrl: "", assetName: "", assetSize: 0,
                    expectedSha256: "", noReleaseYet: true, errorMessage: ""
                )
            }
            if status == 403 || status == 429 {
                return makeErrorInfo(current: current, releaseUrl: fallbackUrl, message: "GitHub 接口请求过于频繁，请稍后重试或前往发布页查看。")
            }
            guard (200..<300).contains(status) else {
                return makeErrorInfo(current: current, releaseUrl: fallbackUrl, message: "更新服务器返回异常状态码 \(status)")
            }
            return await parseReleaseJSON(data: data, currentVersion: current, fallbackUrl: fallbackUrl)
        } catch let err as URLError where err.code == .timedOut {
            return makeErrorInfo(current: current, releaseUrl: fallbackUrl, message: "连接 GitHub 超时，请检查网络状态后重试，或直接打开 GitHub 发布页查看。")
        } catch {
            return makeErrorInfo(current: current, releaseUrl: fallbackUrl, message: "检查更新失败：\(error.localizedDescription)")
        }
    }

    private static func parseReleaseJSON(data: Data, currentVersion: String, fallbackUrl: String) async -> UpdateInfo {
        guard let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            return makeErrorInfo(current: currentVersion, releaseUrl: fallbackUrl, message: "更新信息解析失败")
        }

        let isDraft = (obj["draft"] as? Bool) ?? false
        let isPre = (obj["prerelease"] as? Bool) ?? false
        let latest = normalizeVersion(obj["tag_name"] as? String)
        let rawName = (obj["name"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let releaseName = rawName.isEmpty ? "v\(latest)" : rawName
        let notes = (obj["body"] as? String) ?? ""
        let pubAt = (obj["published_at"] as? String) ?? ""
        let htmlUrl = (obj["html_url"] as? String) ?? fallbackUrl

        var bestUrl = ""
        var bestName = ""
        var bestSize: Int64 = 0
        var bestScore = -1
        var shaAssetUrl = ""
        var shaAssetSize: Int64 = 0

        if let assets = obj["assets"] as? [[String: Any]] {
            for asset in assets {
                guard let name = asset["name"] as? String,
                      let dl = asset["browser_download_url"] as? String,
                      !name.isEmpty, !dl.isEmpty else { continue }
                let size = (asset["size"] as? NSNumber)?.int64Value ?? 0
                let lower = name.lowercased()

                if lower.hasSuffix(".dmg") {
                    var score = 1
                    if lower.contains("universal") || lower.contains("macos") || lower.contains("mac") {
                        score = 3
                    } else if lower.contains("boarding") {
                        score = 2
                    }
                    if score > bestScore {
                        bestScore = score
                        bestUrl = dl
                        bestName = name
                        bestSize = size
                    }
                } else if lower.contains("sha256") && (lower.hasSuffix(".txt") || lower.hasSuffix(".sha256")) {
                    if lower.contains("mac") || shaAssetUrl.isEmpty {
                        shaAssetUrl = dl
                        shaAssetSize = size
                    }
                }
            }
        }

        var expectedSha = extractSha256(from: notes, targetFileName: bestName)
        if expectedSha.isEmpty, !shaAssetUrl.isEmpty, shaAssetSize > 0, shaAssetSize <= 32_768,
           let shaURL = URL(string: shaAssetUrl),
           let (shaData, status) = try? await fetchDataWithFallback(url: shaURL, timeout: 6),
           (200..<300).contains(status),
           let shaText = String(data: shaData, encoding: .utf8) {
            expectedSha = extractSha256(from: shaText, targetFileName: bestName)
        }

        let hasUpdate = !isDraft && !isPre && isNewer(latest, than: currentVersion)
        return UpdateInfo(
            currentVersion: currentVersion,
            latestVersion: latest,
            hasUpdate: hasUpdate,
            releaseName: releaseName,
            releaseNotes: notes,
            publishedAt: pubAt,
            releaseUrl: htmlUrl,
            downloadUrl: bestUrl,
            assetName: bestName,
            assetSize: bestSize,
            expectedSha256: expectedSha,
            noReleaseYet: false,
            errorMessage: ""
        )
    }

    static func downloadInstaller(
        info: UpdateInfo,
        updatesDir: URL,
        onProgress: @escaping @Sendable (UpdateDownloadProgress) -> Void
    ) async throws -> URL {
        guard let url = URL(string: info.downloadUrl),
              url.scheme?.lowercased() == "https" else {
            throw NSError(domain: "BoardingDock.Update", code: 1, userInfo: [
                NSLocalizedDescriptionKey: "该版本暂未上传 macOS .dmg 安装包，请点击「查看发布页」手动下载。"
            ])
        }

        try FileManager.default.createDirectory(at: updatesDir, withIntermediateDirectories: true)
        let rawName = info.assetName.isEmpty ? "BoardingDock_macOS_v\(info.latestVersion).dmg" : info.assetName
        let safeName = sanitizeFileName(rawName, defaultExt: ".dmg")
        let finalURL = updatesDir.appendingPathComponent(safeName)
        let tempURL = finalURL.appendingPathExtension("downloading")

        onProgress(UpdateDownloadProgress(
            stage: "connecting", percent: 0, downloadedBytes: 0, totalBytes: info.assetSize,
            speedBytesPerSec: 0, message: "正在连接下载服务器…"
        ))

        let (bytesStream, httpResp) = try await openByteStreamWithFallback(url: url)
        guard (200..<300).contains(httpResp.statusCode) else {
            throw NSError(domain: "BoardingDock.Update", code: httpResp.statusCode, userInfo: [
                NSLocalizedDescriptionKey: "安装包下载失败（HTTP \(httpResp.statusCode)）"
            ])
        }

        let totalBytes = httpResp.expectedContentLength > 0 ? httpResp.expectedContentLength : info.assetSize
        FileManager.default.createFile(atPath: tempURL.path, contents: nil)
        let handle = try FileHandle(forWritingTo: tempURL)

        var buffer = Data()
        buffer.reserveCapacity(65_536)
        var downloaded: Int64 = 0
        var hasher = SHA256()
        let startTime = CFAbsoluteTimeGetCurrent()
        var lastReport = startTime

        do {
            for try await byte in bytesStream {
                try Task.checkCancellation()
                buffer.append(byte)
                if buffer.count >= 65_536 {
                    try handle.write(contentsOf: buffer)
                    hasher.update(data: buffer)
                    downloaded += Int64(buffer.count)
                    buffer.removeAll(keepingCapacity: true)

                    let now = CFAbsoluteTimeGetCurrent()
                    if now - lastReport >= 0.12 {
                        lastReport = now
                        let elapsed = max(0.08, now - startTime)
                        let pct = totalBytes > 0 ? min(99, max(0, Int(round(Double(downloaded) * 100.0 / Double(totalBytes))))) : 0
                        onProgress(UpdateDownloadProgress(
                            stage: "downloading",
                            percent: pct,
                            downloadedBytes: downloaded,
                            totalBytes: totalBytes,
                            speedBytesPerSec: Double(downloaded) / elapsed,
                            message: "正在下载 macOS 安装镜像 v\(info.latestVersion)…"
                        ))
                    }
                }
            }
            if !buffer.isEmpty {
                try handle.write(contentsOf: buffer)
                hasher.update(data: buffer)
                downloaded += Int64(buffer.count)
                buffer.removeAll()
            }
            try handle.close()
        } catch {
            try? handle.close()
            try? FileManager.default.removeItem(at: tempURL)
            throw error
        }

        onProgress(UpdateDownloadProgress(
            stage: "verifying", percent: 99, downloadedBytes: downloaded, totalBytes: totalBytes,
            speedBytesPerSec: 0, message: "正在校验安装包完整性…"
        ))

        if downloaded < 131_072 {
            try? FileManager.default.removeItem(at: tempURL)
            throw NSError(domain: "BoardingDock.Update", code: 2, userInfo: [
                NSLocalizedDescriptionKey: "下载的安装包不完整或体积异常，请重试或前往发布页手动下载。"
            ])
        }

        if info.assetSize > 0 && downloaded != info.assetSize {
            try? FileManager.default.removeItem(at: tempURL)
            throw NSError(domain: "BoardingDock.Update", code: 3, userInfo: [
                NSLocalizedDescriptionKey: "安装包大小不匹配（预期 \(info.assetSize) 字节，实际 \(downloaded) 字节）。"
            ])
        }

        if !info.expectedSha256.isEmpty {
            let actual = hasher.finalize().map { String(format: "%02x", $0) }.joined()
            if actual.lowercased() != info.expectedSha256.lowercased() {
                try? FileManager.default.removeItem(at: tempURL)
                throw NSError(domain: "BoardingDock.Update", code: 4, userInfo: [
                    NSLocalizedDescriptionKey: "安装包 SHA-256 校验未通过，文件已自动删除以确保安全。"
                ])
            }
        }

        if FileManager.default.fileExists(atPath: finalURL.path) {
            try? FileManager.default.removeItem(at: finalURL)
        }
        try FileManager.default.moveItem(at: tempURL, to: finalURL)

        onProgress(UpdateDownloadProgress(
            stage: "ready", percent: 100, downloadedBytes: downloaded, totalBytes: downloaded,
            speedBytesPerSec: 0, message: "校验通过，正在打开 DMG 安装镜像…"
        ))
        return finalURL
    }

    static func cleanupOldDownloads(in updatesDir: URL) {
        let fm = FileManager.default
        guard let items = try? fm.contentsOfDirectory(at: updatesDir, includingPropertiesForKeys: [.contentModificationDateKey]) else {
            return
        }
        let cutoff = Date().addingTimeInterval(-300)
        for item in items {
            if let vals = try? item.resourceValues(forKeys: [.contentModificationDateKey]),
               let mod = vals.contentModificationDate,
               mod < cutoff {
                try? fm.removeItem(at: item)
            }
        }
    }

    private static func fetchDataWithFallback(url: URL, timeout: TimeInterval) async throws -> (Data, Int) {
        var firstError: Error?
        var proxyFailResult: (Data, Int)?

        for useProxy in [true, false] {
            let session = useProxy ? proxySession : directSession
            var req = URLRequest(url: url)
            req.httpMethod = "GET"
            req.timeoutInterval = useProxy ? min(6, timeout) : timeout
            do {
                let (data, resp) = try await session.data(for: req)
                let status = (resp as? HTTPURLResponse)?.statusCode ?? 0
                if useProxy && isLikelyProxyFailure(status) {
                    proxyFailResult = (data, status)
                    continue
                }
                return (data, status)
            } catch {
                if useProxy {
                    firstError = error
                    continue
                }
                throw error
            }
        }
        if let proxyFailResult { return proxyFailResult }
        throw firstError ?? URLError(.cannotConnectToHost)
    }

    private static func openByteStreamWithFallback(url: URL) async throws -> (URLSession.AsyncBytes, HTTPURLResponse) {
        var firstError: Error?
        for useProxy in [true, false] {
            let session = useProxy ? proxySession : directSession
            var req = URLRequest(url: url)
            req.httpMethod = "GET"
            req.timeoutInterval = useProxy ? 8 : 20
            do {
                let (bytes, resp) = try await session.bytes(for: req)
                guard let http = resp as? HTTPURLResponse else {
                    throw URLError(.badServerResponse)
                }
                if useProxy && isLikelyProxyFailure(http.statusCode) {
                    continue
                }
                return (bytes, http)
            } catch {
                if useProxy {
                    firstError = error
                    continue
                }
                throw error
            }
        }
        throw firstError ?? URLError(.cannotConnectToHost)
    }

    private static func isLikelyProxyFailure(_ status: Int) -> Bool {
        status == 400 || status == 407 || status == 502 || status == 503 || status == 504
    }

    private static func extractSha256(from text: String, targetFileName: String) -> String {
        guard !text.isEmpty else { return "" }
        let lines = text.components(separatedBy: .newlines).filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }

        if !targetFileName.isEmpty {
            for line in lines where line.localizedCaseInsensitiveContains(targetFileName) {
                if let hex = firstHex64(in: line) { return hex }
            }
        }

        if let regex = try? NSRegularExpression(pattern: #"sha[-_\s]?256\s*[:：=]\s*`?([0-9a-fA-F]{64})`?"#, options: [.caseInsensitive]) {
            let ns = text as NSString
            if let m = regex.firstMatch(in: text, range: NSRange(location: 0, length: ns.length)), m.numberOfRanges >= 2 {
                return ns.substring(with: m.range(at: 1)).lowercased()
            }
        }

        if lines.count <= 3, let hex = firstHex64(in: text) {
            return hex
        }
        return ""
    }

    private static func firstHex64(in text: String) -> String? {
        guard let regex = try? NSRegularExpression(pattern: #"\b([0-9a-fA-F]{64})\b"#) else { return nil }
        let ns = text as NSString
        guard let m = regex.firstMatch(in: text, range: NSRange(location: 0, length: ns.length)), m.numberOfRanges >= 2 else {
            return nil
        }
        return ns.substring(with: m.range(at: 1)).lowercased()
    }

    private static func sanitizeFileName(_ raw: String, defaultExt: String) -> String {
        let allowed = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "._- "))
        let filtered = String(raw.unicodeScalars.filter { allowed.contains($0) }).trimmingCharacters(in: .whitespaces)
        var name = filtered.isEmpty ? "BoardingDock_Update\(defaultExt)" : filtered
        if !name.lowercased().hasSuffix(defaultExt) { name += defaultExt }
        return name
    }

    private static func makeErrorInfo(current: String, releaseUrl: String, message: String) -> UpdateInfo {
        UpdateInfo(
            currentVersion: current, latestVersion: current, hasUpdate: false,
            releaseName: "", releaseNotes: "", publishedAt: "",
            releaseUrl: releaseUrl, downloadUrl: "", assetName: "", assetSize: 0,
            expectedSha256: "", noReleaseYet: false, errorMessage: message
        )
    }

    private static func makeSession(useSystemProxy: Bool) -> URLSession {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.waitsForConnectivity = false
        cfg.requestCachePolicy = .reloadIgnoringLocalCacheData
        cfg.urlCache = nil
        cfg.httpAdditionalHeaders = [
            "User-Agent": userAgent,
            "Accept": "application/vnd.github+json, application/json"
        ]
        if !useSystemProxy {
            cfg.connectionProxyDictionary = [:]
        }
        return URLSession(configuration: cfg)
    }
}
