import Foundation
import WebKit

/// 自定义 WKURLSchemeHandler（fids://app/...）：
/// - 将 web/ 静态资源直接映射到 .app Bundle 内，零本地 HTTP 端口占用
/// - 将 data/airlines/*.png 优先映射到可写 Application Support 缓存，回退至内置 116 家离线图标
/// - 将 data/cache/*.json 与用户自定义 config.js 映射到 Application Support 目录
@MainActor
final class FidsSchemeHandler: NSObject, WKURLSchemeHandler {
    static let scheme = "fids"
    static let host = "app"
    static let entryURL = URL(string: "fids://app/web/index.html")!

    private let paths: AppPaths
    private var stoppedTasks = Set<ObjectIdentifier>()

    init(paths: AppPaths) {
        self.paths = paths
        super.init()
    }

    func webView(_ webView: WKWebView, start urlSchemeTask: any WKURLSchemeTask) {
        let taskID = ObjectIdentifier(urlSchemeTask as AnyObject)
        stoppedTasks.remove(taskID)

        guard let requestURL = urlSchemeTask.request.url else {
            finishWithStatus(400, task: urlSchemeTask, url: Self.entryURL, taskID: taskID)
            return
        }

        let rawPath = requestURL.path.removingPercentEncoding ?? requestURL.path
        let normalized = normalizeRelativePath(rawPath)
        guard let relPath = normalized else {
            finishWithStatus(403, task: urlSchemeTask, url: requestURL, taskID: taskID)
            return
        }

        guard let fileURL = resolveLocalFile(relPath: relPath),
              let data = try? Data(contentsOf: fileURL) else {
            finishWithStatus(404, task: urlSchemeTask, url: requestURL, taskID: taskID)
            return
        }

        guard !stoppedTasks.contains(taskID) else {
            stoppedTasks.remove(taskID)
            return
        }

        let mime = mimeType(for: fileURL.pathExtension.lowercased())
        let headers: [String: String] = [
            "Content-Type": mime,
            "Content-Length": "\(data.count)",
            "Cache-Control": relPath.hasPrefix("data/cache/") ? "no-store" : "no-cache",
            "Access-Control-Allow-Origin": "*"
        ]

        if let response = HTTPURLResponse(url: requestURL, statusCode: 200, httpVersion: "HTTP/1.1", headerFields: headers) {
            urlSchemeTask.didReceive(response)
            urlSchemeTask.didReceive(data)
            urlSchemeTask.didFinish()
        }
    }

    func webView(_ webView: WKWebView, stop urlSchemeTask: any WKURLSchemeTask) {
        let taskID = ObjectIdentifier(urlSchemeTask as AnyObject)
        stoppedTasks.insert(taskID)
    }

    private func finishWithStatus(_ status: Int, task: any WKURLSchemeTask, url: URL, taskID: ObjectIdentifier) {
        guard !stoppedTasks.contains(taskID) else {
            stoppedTasks.remove(taskID)
            return
        }
        let body = Data()
        let headers = ["Content-Type": "text/plain; charset=utf-8", "Content-Length": "0"]
        if let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1", headerFields: headers) {
            task.didReceive(response)
            task.didReceive(body)
            task.didFinish()
        }
    }

    private func normalizeRelativePath(_ raw: String) -> String? {
        let trimmed = raw.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        if trimmed.isEmpty { return "web/index.html" }
        let parts = trimmed.split(separator: "/").map(String.init)
        var stack: [String] = []
        for part in parts {
            if part == "." || part.isEmpty { continue }
            if part == ".." {
                if stack.isEmpty { return nil }
                stack.removeLast()
            } else {
                stack.append(part)
            }
        }
        return stack.joined(separator: "/")
    }

    private func resolveLocalFile(relPath: String) -> URL? {
        let fm = FileManager.default

        // 1. config.js：优先读取用户自定义配置，回退至内置脱敏模板
        if relPath == "config.js" {
            if fm.fileExists(atPath: paths.userConfigFile.path) {
                return paths.userConfigFile
            }
            let bundled = paths.bundleResourcesDir.appendingPathComponent("config.js")
            return fm.fileExists(atPath: bundled.path) ? bundled : nil
        }

        // 2. data/airlines/{code}.png：优先可写缓存，回退至内置离线包
        if relPath.hasPrefix("data/airlines/") {
            let fileName = String(relPath.dropFirst("data/airlines/".count))
            guard !fileName.contains("/") else { return nil }
            let cached = paths.airlinesDir.appendingPathComponent(fileName)
            if fm.fileExists(atPath: cached.path) { return cached }
            let bundled = paths.bundleResourcesDir.appendingPathComponent("data/airlines/\(fileName)")
            return fm.fileExists(atPath: bundled.path) ? bundled : nil
        }

        // 3. data/cache/{file}.json：仅从可写缓存目录读取
        if relPath.hasPrefix("data/cache/") {
            let fileName = String(relPath.dropFirst("data/cache/".count))
            guard !fileName.contains("/") else { return nil }
            let cached = paths.cacheDir.appendingPathComponent(fileName)
            return fm.fileExists(atPath: cached.path) ? cached : nil
        }

        // 4. web/* 静态资源
        if relPath.hasPrefix("web/") {
            let candidate = paths.bundleResourcesDir.appendingPathComponent(relPath)
            return fm.fileExists(atPath: candidate.path) ? candidate : nil
        }

        return nil
    }

    private func mimeType(for ext: String) -> String {
        switch ext {
        case "html", "htm": return "text/html; charset=utf-8"
        case "css": return "text/css; charset=utf-8"
        case "js", "mjs": return "application/javascript; charset=utf-8"
        case "json": return "application/json; charset=utf-8"
        case "png": return "image/png"
        case "jpg", "jpeg": return "image/jpeg"
        case "webp": return "image/webp"
        case "svg": return "image/svg+xml"
        case "ico": return "image/x-icon"
        case "woff2": return "font/woff2"
        default: return "application/octet-stream"
        }
    }
}
