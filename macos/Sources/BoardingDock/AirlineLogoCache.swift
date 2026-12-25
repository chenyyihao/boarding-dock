import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

/// 后台缺失航司图标自动下载、48×48 白底标准化 PNG 落盘缓存与 7 天负缓存管理
actor AirlineLogoCache {
    private static let missingTTLMs: Int64 = 7 * 24 * 3600 * 1000

    private let paths: AppPaths
    private let session: URLSession
    private var inFlight = Set<String>()
    private var missingCache: [String: Int64] = [:]

    init(paths: AppPaths) {
        self.paths = paths
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 8
        cfg.timeoutIntervalForResource = 12
        cfg.httpAdditionalHeaders = ["User-Agent": "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) BoardingDock/1.0"]
        self.session = URLSession(configuration: cfg)

        if let data = try? Data(contentsOf: paths.missingLogosFile),
           let decoded = try? JSONDecoder().decode([String: Int64].self, from: data) {
            let nowMs = Int64(Date().timeIntervalSince1970 * 1000)
            for (k, v) in decoded where nowMs - v < Self.missingTTLMs {
                missingCache[k.uppercased()] = v
            }
        }
    }

    /// 若图标已存在或下载成功返回标准化两字码，否则返回 nil
    func ensureCached(rawCode: String) async -> String? {
        let code = rawCode.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
        guard code.count == 2,
              code.unicodeScalars.allSatisfy({ CharacterSet.alphanumerics.contains($0) }) else {
            return nil
        }

        let target = paths.airlinesDir.appendingPathComponent("\(code).png")
        let bundled = paths.bundleResourcesDir.appendingPathComponent("data/airlines/\(code).png")
        let fm = FileManager.default
        if fm.fileExists(atPath: target.path) || fm.fileExists(atPath: bundled.path) {
            return code
        }

        let nowMs = Int64(Date().timeIntervalSince1970 * 1000)
        if let missed = missingCache[code], nowMs - missed < Self.missingTTLMs {
            return nil
        }

        guard !inFlight.contains(code) else { return nil }
        inFlight.insert(code)
        defer { inFlight.remove(code) }

        let urls = [
            "https://pics.avs.io/al_square/64/64/\(code).png",
            "https://images.kiwi.com/airlines/64/\(code).png"
        ]

        var anyResponded = false
        for rawURL in urls {
            guard let url = URL(string: rawURL) else { continue }
            do {
                let (data, resp) = try await session.data(from: url)
                anyResponded = true
                guard let http = resp as? HTTPURLResponse,
                      (200..<300).contains(http.statusCode),
                      data.count >= 180, data.count <= 512_000 else {
                    continue
                }
                if let normalizedPNG = Self.normalizeTo48SquarePNG(data) {
                    let tmp = target.appendingPathExtension("tmp")
                    try normalizedPNG.write(to: tmp, options: .atomic)
                    if fm.fileExists(atPath: target.path) {
                        _ = try fm.replaceItemAt(target, withItemAt: tmp)
                    } else {
                        try fm.moveItem(at: tmp, to: target)
                    }
                    missingCache.removeValue(forKey: code)
                    saveMissingCache()
                    return code
                }
            } catch {
                // 单图源失败时静默切下一源
            }
        }

        if anyResponded {
            missingCache[code] = nowMs
            saveMissingCache()
        }
        return nil
    }

    private func saveMissingCache() {
        let nowMs = Int64(Date().timeIntervalSince1970 * 1000)
        missingCache = missingCache.filter { nowMs - $0.value < Self.missingTTLMs }
        guard let data = try? JSONEncoder().encode(missingCache) else { return }
        let tmp = paths.missingLogosFile.appendingPathExtension("tmp")
        try? data.write(to: tmp, options: .atomic)
        if FileManager.default.fileExists(atPath: paths.missingLogosFile.path) {
            _ = try? FileManager.default.replaceItemAt(paths.missingLogosFile, withItemAt: tmp)
        } else {
            try? FileManager.default.moveItem(at: tmp, to: paths.missingLogosFile)
        }
    }

    /// 使用纯 CoreGraphics + ImageIO 标准化为 48×48 白底不透明 PNG，并剔除纯白/全透明无效占位图（100% 线程安全）
    private static func normalizeTo48SquarePNG(_ rawData: Data) -> Data? {
        guard let source = CGImageSourceCreateWithData(rawData as CFData, nil),
              let cgImage = CGImageSourceCreateImageAtIndex(source, 0, nil) else {
            return nil
        }
        guard cgImage.width >= 16, cgImage.height >= 16, cgImage.width <= 1024, cgImage.height <= 1024 else {
            return nil
        }

        let size = 48
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        var pixels = [UInt8](repeating: 255, count: size * size * 4)

        let outImage: CGImage? = pixels.withUnsafeMutableBytes { rawBuf in
            guard let base = rawBuf.baseAddress,
                  let ctx = CGContext(
                    data: base,
                    width: size,
                    height: size,
                    bitsPerComponent: 8,
                    bytesPerRow: size * 4,
                    space: colorSpace,
                    bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
                  ) else {
                return nil
            }

            ctx.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
            ctx.fill(CGRect(x: 0, y: 0, width: size, height: size))
            ctx.interpolationQuality = .high

            let pad: CGFloat = 3
            let avail = CGFloat(size) - pad * 2
            let scale = min(avail / CGFloat(cgImage.width), avail / CGFloat(cgImage.height))
            let drawW = max(1, round(CGFloat(cgImage.width) * scale))
            let drawH = max(1, round(CGFloat(cgImage.height) * scale))
            let drawX = floor((CGFloat(size) - drawW) / 2)
            let drawY = floor((CGFloat(size) - drawH) / 2)
            ctx.draw(cgImage, in: CGRect(x: drawX, y: drawY, width: drawW, height: drawH))
            return ctx.makeImage()
        }
        guard let finalImage = outImage else { return nil }

        // 过滤纯白/全透明占位图：至少包含 36 个有效非白像素
        var nonWhite = 0
        for y in 3..<(size - 3) {
            for x in 3..<(size - 3) {
                let offset = (y * size + x) * 4
                if pixels[offset] < 242 || pixels[offset + 1] < 242 || pixels[offset + 2] < 242 {
                    nonWhite += 1
                }
            }
        }
        guard nonWhite >= 36 else { return nil }

        let outData = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(outData, UTType.png.identifier as CFString, 1, nil) else {
            return nil
        }
        CGImageDestinationAddImage(dest, finalImage, nil)
        guard CGImageDestinationFinalize(dest) else { return nil }
        return outData as Data
    }
}
