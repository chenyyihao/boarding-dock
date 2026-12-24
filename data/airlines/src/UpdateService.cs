using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AirportFIDS;

internal sealed record UpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    bool HasUpdate,
    string ReleaseName,
    string ReleaseNotes,
    string PublishedAt,
    string ReleaseUrl,
    string DownloadUrl,
    string AssetName,
    long AssetSize,
    string ExpectedSha256,
    bool NoReleaseYet = false,
    string ErrorMessage = "");

internal sealed record UpdateDownloadProgress(
    string Stage,
    int Percent,
    long DownloadedBytes,
    long TotalBytes,
    double SpeedBytesPerSec,
    string Message);

/// <summary>
/// 基于 GitHub Releases（及可选自定义 JSON 源）的轻量桌面自更新引擎：
/// - 自动对比当前程序集版本号与 GitHub Latest Release（标准语义化版本比较）
/// - 支持代理优先 + 直连 IPv4 自动回退，兼容国内网络与代理环境
/// - 自动识别安装包 .exe 资产与可选 SHA-256 校验码（支持 Release 正文或 SHA256SUMS.txt）
/// - 流式下载并实时回报进度与速率，校验 PE 文件头与完整性后拉起新版安装程序无损升级并自动重启
/// </summary>
internal static class UpdateService
{
    public const string DefaultRepo = "chenyyihao/boarding-dock";
    private const string UserAgent = "BoardingDock-Updater/1.0";

    private static readonly Regex Sha256LineRegex = new(
        @"sha[-_\s]?256\s*[:：=]\s*`?([0-9a-fA-F]{64})`?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PureSha256Regex = new(
        @"\b([0-9a-fA-F]{64})\b",
        RegexOptions.Compiled);

    public static string GetCurrentVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plusIdx = info.IndexOf('+');
                var clean = plusIdx > 0 ? info[..plusIdx] : info;
                return NormalizeVersion(clean);
            }
            var v = asm.GetName().Version;
            if (v != null)
            {
                var build = Math.Max(0, v.Build);
                return $"{v.Major}.{v.Minor}.{build}";
            }
        }
        catch { }
        return "1.0.0";
    }

    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0.0.0";
        var s = raw.Trim();
        while (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..].Trim();
        }
        return s.Length > 0 ? s : "0.0.0";
    }

    /// <summary>
    /// 标准 SemVer 比较：返回 &gt;0 表示 a 比 b 新，0 表示相等，&lt;0 表示 a 比 b 旧。
    /// 同一主版本号下，正式版高于预发布版（例如 1.1.0 &gt; 1.1.0-beta.1）。
    /// </summary>
    public static int CompareVersions(string? rawA, string? rawB)
    {
        var (numsA, preA) = ParseSemVer(rawA);
        var (numsB, preB) = ParseSemVer(rawB);

        var maxLen = Math.Max(numsA.Length, numsB.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var va = i < numsA.Length ? numsA[i] : 0;
            var vb = i < numsB.Length ? numsB[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }

        if (string.IsNullOrEmpty(preA) && string.IsNullOrEmpty(preB)) return 0;
        if (string.IsNullOrEmpty(preA)) return 1;
        if (string.IsNullOrEmpty(preB)) return -1;
        return string.Compare(preA, preB, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNewer(string? candidate, string? current)
    {
        return CompareVersions(candidate, current) > 0;
    }

    private static (int[] Numbers, string PreRelease) ParseSemVer(string? raw)
    {
        var s = NormalizeVersion(raw);
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];

        var pre = string.Empty;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = s[(dashIdx + 1)..].Trim();
            s = s[..dashIdx];
        }

        var parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var nums = new int[Math.Max(3, parts.Length)];
        for (var i = 0; i < parts.Length; i++)
        {
            var digits = Regex.Match(parts[i], @"^\d+").Value;
            nums[i] = int.TryParse(digits, out var n) ? n : 0;
        }
        return (nums, pre);
    }

    private static readonly Lazy<HttpClient> ProxyHttpClient = new(() => CreateHttpClient(useSystemProxy: true));
    private static readonly Lazy<HttpClient> DirectHttpClient = new(() => CreateHttpClient(useSystemProxy: false));

    private static HttpClient CreateHttpClient(bool useSystemProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useSystemProxy,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };

        if (!useSystemProxy)
        {
            handler.ConnectCallback = async (context, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
                if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

                Array.Sort(addresses, (a, b) =>
                    (a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .CompareTo(b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1));

                var maxTries = Math.Min(addresses.Length, 3);
                Exception? lastEx = null;
                for (var i = 0; i < maxTries; i++)
                {
                    var sock = new Socket(addresses[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        using var tryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        tryCts.CancelAfter(TimeSpan.FromSeconds(4));
                        await sock.ConnectAsync(new IPEndPoint(addresses[i], context.DnsEndPoint.Port), tryCts.Token).ConfigureAwait(false);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        sock.Dispose();
                        lastEx = ex;
                        if (ct.IsCancellationRequested) throw;
                    }
                }
                throw lastEx ?? new SocketException((int)SocketError.NetworkUnreachable);
            };
        }

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private static async Task<HttpResponseMessage> SendWithFallbackAsync(
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption,
        TimeSpan attemptTimeout,
        CancellationToken ct)
    {
        // 本地回环地址直接直连，避免系统代理拦截返回 400/502
        using var probeReq = requestFactory();
        var isLoopback = probeReq.RequestUri?.IsLoopback == true;
        var modes = isLoopback ? new[] { false } : new[] { true, false };

        // 非回环先走系统代理（若用户开了代理访问 GitHub 可直达），
        // 若代理异常/超时或返回代理侧错误码（400/407/502/503/504），自动回退本机 IPv4 直连
        Exception? firstEx = null;
        HttpResponseMessage? firstProxyErrorResp = null;

        foreach (var useProxy in modes)
        {
            var client = useProxy ? ProxyHttpClient.Value : DirectHttpClient.Value;
            try
            {
                using var req = requestFactory();
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(useProxy && modes.Length > 1 ? TimeSpan.FromSeconds(Math.Min(6, attemptTimeout.TotalSeconds)) : attemptTimeout);
                var resp = await client.SendAsync(req, completionOption, attemptCts.Token).ConfigureAwait(false);

                if (useProxy && modes.Length > 1 && IsLikelyProxyFailure(resp.StatusCode))
                {
                    firstProxyErrorResp = resp;
                    continue;
                }

                firstProxyErrorResp?.Dispose();
                return resp;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && useProxy && modes.Length > 1)
            {
                firstEx = ex;
            }
        }

        if (firstProxyErrorResp != null) return firstProxyErrorResp;
        throw firstEx ?? new HttpRequestException("无法连接到更新服务器");
    }

    private static bool IsLikelyProxyFailure(HttpStatusCode code)
    {
        return code is HttpStatusCode.BadRequest
            or HttpStatusCode.ProxyAuthenticationRequired
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
    }

    public static async Task<UpdateInfo> CheckForUpdateAsync(
        string? repoOverride,
        string? customEndpoint,
        CancellationToken ct)
    {
        var current = GetCurrentVersion();
        var repo = string.IsNullOrWhiteSpace(repoOverride) ? DefaultRepo : repoOverride.Trim().Trim('/');
        var fallbackReleaseUrl = $"https://github.com/{repo}/releases/latest";

        var endpoint = !string.IsNullOrWhiteSpace(customEndpoint)
            ? customEndpoint.Trim()
            : $"https://api.github.com/repos/{repo}/releases/latest";

        try
        {
            using var resp = await SendWithFallbackAsync(
                () => new HttpRequestMessage(HttpMethod.Get, endpoint),
                HttpCompletionOption.ResponseContentRead,
                TimeSpan.FromSeconds(10),
                ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateInfo(
                    CurrentVersion: current,
                    LatestVersion: current,
                    HasUpdate: false,
                    ReleaseName: $"v{current}",
                    ReleaseNotes: "",
                    PublishedAt: "",
                    ReleaseUrl: fallbackReleaseUrl,
                    DownloadUrl: "",
                    AssetName: "",
                    AssetSize: 0,
                    ExpectedSha256: "",
                    NoReleaseYet: true);
            }

            if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
            {
                return new UpdateInfo(
                    CurrentVersion: current,
                    LatestVersion: current,
                    HasUpdate: false,
                    ReleaseName: "",
                    ReleaseNotes: "",
                    PublishedAt: "",
                    ReleaseUrl: fallbackReleaseUrl,
                    DownloadUrl: "",
                    AssetName: "",
                    AssetSize: 0,
                    ExpectedSha256: "",
                    ErrorMessage: "GitHub 接口请求过于频繁，请稍后重试或点击前往发布页查看。");
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateInfo(
                    CurrentVersion: current,
                    LatestVersion: current,
                    HasUpdate: false,
                    ReleaseName: "",
                    ReleaseNotes: "",
                    PublishedAt: "",
                    ReleaseUrl: fallbackReleaseUrl,
                    DownloadUrl: "",
                    AssetName: "",
                    AssetSize: 0,
                    ExpectedSha256: "",
                    ErrorMessage: $"更新服务器返回异常状态码 {(int)resp.StatusCode}");
            }

            return await ParseReleasePayloadAsync(body, current, fallbackReleaseUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new UpdateInfo(
                CurrentVersion: current,
                LatestVersion: current,
                HasUpdate: false,
                ReleaseName: "",
                ReleaseNotes: "",
                PublishedAt: "",
                ReleaseUrl: fallbackReleaseUrl,
                DownloadUrl: "",
                AssetName: "",
                AssetSize: 0,
                ExpectedSha256: "",
                ErrorMessage: "连接 GitHub 超时，请检查网络状态后重试，或直接打开 GitHub 发布页查看。");
        }
        catch (Exception ex)
        {
            var detail = ex.InnerException?.Message ?? ex.Message;
            return new UpdateInfo(
                CurrentVersion: current,
                LatestVersion: current,
                HasUpdate: false,
                ReleaseName: "",
                ReleaseNotes: "",
                PublishedAt: "",
                ReleaseUrl: fallbackReleaseUrl,
                DownloadUrl: "",
                AssetName: "",
                AssetSize: 0,
                ExpectedSha256: "",
                ErrorMessage: $"检查更新失败：{detail}");
        }
    }

    internal static async Task<UpdateInfo> ParseReleasePayloadAsync(
        string json,
        string currentVersion,
        string fallbackReleaseUrl,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // 兼容两类格式：
        // A) 标准 GitHub Releases API JSON（tag_name / name / body / assets）
        // B) 精简自定义 update.json（version / title / notes / downloadUrl / sha256 / size）
        if (root.TryGetProperty("version", out var customVerProp) && customVerProp.ValueKind == JsonValueKind.String)
        {
            var latest = NormalizeVersion(customVerProp.GetString());
            var title = GetStr(root, "title") ?? GetStr(root, "name") ?? $"v{latest}";
            var notes = GetStr(root, "notes") ?? GetStr(root, "body") ?? "";
            var publishedAt = GetStr(root, "publishedAt") ?? GetStr(root, "published_at") ?? "";
            var releaseUrl = GetStr(root, "releaseUrl") ?? GetStr(root, "html_url") ?? fallbackReleaseUrl;
            var downloadUrl = GetStr(root, "downloadUrl") ?? "";
            var assetName = GetStr(root, "assetName") ?? ExtractFileNameFromUrl(downloadUrl, $"BoardingDock_Setup_v{latest}.exe");
            var assetSize = root.TryGetProperty("size", out var sp) && sp.TryGetInt64(out var sv) ? sv : 0L;
            var sha256 = (GetStr(root, "sha256") ?? ExtractSha256FromText(notes, assetName)).Trim().ToLowerInvariant();

            return new UpdateInfo(
                CurrentVersion: currentVersion,
                LatestVersion: latest,
                HasUpdate: IsNewer(latest, currentVersion),
                ReleaseName: title,
                ReleaseNotes: notes,
                PublishedAt: publishedAt,
                ReleaseUrl: releaseUrl,
                DownloadUrl: downloadUrl,
                AssetName: assetName,
                AssetSize: assetSize,
                ExpectedSha256: sha256);
        }

        var isDraft = root.TryGetProperty("draft", out var dp) && dp.ValueKind == JsonValueKind.True;
        var isPre = root.TryGetProperty("prerelease", out var pp) && pp.ValueKind == JsonValueKind.True;
        var tagName = GetStr(root, "tag_name") ?? "";
        var latestVersion = NormalizeVersion(tagName);
        var releaseName = GetStr(root, "name");
        if (string.IsNullOrWhiteSpace(releaseName)) releaseName = $"v{latestVersion}";
        var releaseNotes = GetStr(root, "body") ?? "";
        var pubAt = GetStr(root, "published_at") ?? "";
        var htmlUrl = GetStr(root, "html_url") ?? fallbackReleaseUrl;

        string bestExeUrl = "";
        string bestExeName = "";
        long bestExeSize = 0;
        int bestExeScore = -1;
        string checksumAssetUrl = "";
        long checksumAssetSize = 0;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                var name = GetStr(asset, "name") ?? "";
                var url = GetStr(asset, "browser_download_url") ?? "";
                var size = asset.TryGetProperty("size", out var szp) && szp.TryGetInt64(out var szv) ? szv : 0L;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                var lower = name.ToLowerInvariant();
                if (lower.EndsWith(".exe") && !lower.Contains("uninstall"))
                {
                    var score = 1;
                    if (name.Contains("安装程序", StringComparison.OrdinalIgnoreCase) ||
                        lower.Contains("setup") || lower.Contains("installer"))
                    {
                        score = 3;
                    }
                    else if (lower.Contains(latestVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 2;
                    }

                    if (score > bestExeScore)
                    {
                        bestExeScore = score;
                        bestExeUrl = url;
                        bestExeName = name;
                        bestExeSize = size;
                    }
                }
                else if (lower.Contains("sha256") && (lower.EndsWith(".txt") || lower.EndsWith(".sha256")))
                {
                    checksumAssetUrl = url;
                    checksumAssetSize = size;
                }
            }
        }

        var expectedSha = ExtractSha256FromText(releaseNotes, bestExeName);
        if (string.IsNullOrEmpty(expectedSha) &&
            !string.IsNullOrEmpty(checksumAssetUrl) &&
            checksumAssetSize is > 0 and <= 32768)
        {
            expectedSha = await TryFetchSha256AssetAsync(checksumAssetUrl, bestExeName, ct).ConfigureAwait(false);
        }

        var hasUpdate = !isDraft && !isPre && IsNewer(latestVersion, currentVersion);
        return new UpdateInfo(
            CurrentVersion: currentVersion,
            LatestVersion: latestVersion,
            HasUpdate: hasUpdate,
            ReleaseName: releaseName,
            ReleaseNotes: releaseNotes,
            PublishedAt: pubAt,
            ReleaseUrl: htmlUrl,
            DownloadUrl: bestExeUrl,
            AssetName: bestExeName,
            AssetSize: bestExeSize,
            ExpectedSha256: expectedSha);
    }

    private static async Task<string> TryFetchSha256AssetAsync(string url, string targetAssetName, CancellationToken ct)
    {
        try
        {
            using var resp = await SendWithFallbackAsync(
                () => new HttpRequestMessage(HttpMethod.Get, url),
                HttpCompletionOption.ResponseContentRead,
                TimeSpan.FromSeconds(6),
                ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return "";
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ExtractSha256FromText(text, targetAssetName);
        }
        catch
        {
            return "";
        }
    }

    internal static string ExtractSha256FromText(string? text, string? targetFileName)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (!string.IsNullOrWhiteSpace(targetFileName))
        {
            foreach (var line in lines)
            {
                if (line.Contains(targetFileName, StringComparison.OrdinalIgnoreCase))
                {
                    var m = PureSha256Regex.Match(line);
                    if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
                }
            }
        }

        var labeled = Sha256LineRegex.Match(text);
        if (labeled.Success) return labeled.Groups[1].Value.ToLowerInvariant();

        // 若文本本身就是纯 SHA256SUMS 文件（仅 1~2 行），直接提取首个 64 位哈希
        if (lines.Length <= 3)
        {
            var m = PureSha256Regex.Match(text);
            if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
        }
        return "";
    }

    public static async Task<string> DownloadInstallerAsync(
        UpdateInfo info,
        string dataDir,
        Action<UpdateDownloadProgress> onProgress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl) ||
            !Uri.TryCreate(info.DownloadUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("该版本未提供有效的安装包下载地址，请点击「查看发布页」手动下载。");
        }

        var updatesDir = Path.Combine(dataDir, "cache", "updates");
        Directory.CreateDirectory(updatesDir);

        var rawName = string.IsNullOrWhiteSpace(info.AssetName)
            ? $"BoardingDock_Setup_v{info.LatestVersion}.exe"
            : info.AssetName;
        var safeName = SanitizeFileName(rawName);
        if (!safeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) safeName += ".exe";

        var finalPath = Path.Combine(updatesDir, safeName);
        var tempPath = finalPath + ".downloading";

        onProgress(new UpdateDownloadProgress("connecting", 0, 0, info.AssetSize, 0, "正在连接下载服务器…"));

        HttpResponseMessage? resp = null;
        try
        {
            resp = await SendWithFallbackAsync(
                () => new HttpRequestMessage(HttpMethod.Get, uri),
                HttpCompletionOption.ResponseHeadersRead,
                TimeSpan.FromSeconds(18),
                ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"安装包下载失败（HTTP {(int)resp.StatusCode}）");
            }

            var totalBytes = resp.Content.Headers.ContentLength ?? info.AssetSize;
            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long downloaded = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;
                int read;

                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;

                    var elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastReportMs >= 110 || (totalBytes > 0 && downloaded >= totalBytes))
                    {
                        lastReportMs = elapsedMs;
                        var pct = totalBytes > 0
                            ? Math.Clamp((int)Math.Round(downloaded * 100.0 / totalBytes), 0, 99)
                            : 0;
                        var speed = elapsedMs > 80 ? downloaded / (elapsedMs / 1000.0) : 0;
                        onProgress(new UpdateDownloadProgress(
                            "downloading",
                            pct,
                            downloaded,
                            totalBytes,
                            speed,
                            $"正在下载安装包 v{info.LatestVersion}…"));
                    }
                }
            }

            onProgress(new UpdateDownloadProgress("verifying", 99, totalBytes, totalBytes, 0, "正在校验安装包完整性…"));

            var fi = new FileInfo(tempPath);
            if (!fi.Exists || fi.Length < 131_072)
            {
                throw new InvalidDataException("下载的安装包文件不完整或体积异常，请重试或前往发布页手动下载。");
            }

            if (info.AssetSize > 0 && fi.Length != info.AssetSize)
            {
                throw new InvalidDataException($"安装包大小不匹配（预期 {info.AssetSize} 字节，实际 {fi.Length} 字节）。");
            }

            // 校验标准 Windows PE 可执行文件头（MZ）
            var header = new byte[2];
            await using (var checkStream = File.OpenRead(tempPath))
            {
                var n = await checkStream.ReadAsync(header, ct).ConfigureAwait(false);
                if (n < 2 || header[0] != 0x4D || header[1] != 0x5A)
                {
                    throw new InvalidDataException("下载的文件不是有效的 Windows 安装程序，可能已被网络劫持或链接失效。");
                }
            }

            // 若 Release 提供了 SHA-256，执行强制密码学完整性校验
            if (!string.IsNullOrWhiteSpace(info.ExpectedSha256))
            {
                await using var hashStream = File.OpenRead(tempPath);
                var hashBytes = await SHA256.HashDataAsync(hashStream, ct).ConfigureAwait(false);
                var actualSha = Convert.ToHexString(hashBytes).ToLowerInvariant();
                if (!string.Equals(actualSha, info.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("安装包 SHA-256 校验未通过，文件可能已损坏，已自动删除以确保安全。");
                }
            }

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(tempPath, finalPath, overwrite: true);

            onProgress(new UpdateDownloadProgress("ready", 100, fi.Length, fi.Length, 0, "校验通过，正在启动新版安装程序…"));
            return finalPath;
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
        finally
        {
            resp?.Dispose();
        }
    }

    public static void LaunchInstallerForUpdate(string installerExePath, string appRootDir)
    {
        var pid = Environment.ProcessId;
        var cleanRoot = appRootDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var args = $"--update --dir=\"{cleanRoot}\" --launch --pid={pid}";

        Process.Start(new ProcessStartInfo
        {
            FileName = installerExePath,
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(installerExePath) ?? "",
            UseShellExecute = true
        });
    }

    public static void CleanupOldDownloadedInstallers(string dataDir)
    {
        try
        {
            var updatesDir = Path.Combine(dataDir, "cache", "updates");
            if (!Directory.Exists(updatesDir)) return;
            var cutoff = DateTime.UtcNow.AddMinutes(-1);
            foreach (var file in Directory.EnumerateFiles(updatesDir))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.LastWriteTimeUtc < cutoff)
                    {
                        fi.Delete();
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static string? GetStr(JsonElement obj, string propName)
    {
        return obj.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;
    }

    private static string ExtractFileNameFromUrl(string url, string fallback)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var u))
            {
                var name = Path.GetFileName(u.LocalPath);
                if (!string.IsNullOrWhiteSpace(name)) return Uri.UnescapeDataString(name);
            }
        }
        catch { }
        return fallback;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "BoardingDock_Update.exe" : cleaned;
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
