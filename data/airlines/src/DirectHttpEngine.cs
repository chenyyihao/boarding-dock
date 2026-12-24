using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace AirportFIDS;

internal sealed record CloudflareProbeItem(string Ip, int LatencyMs);

/// <summary>
/// 国内免代理直连与自愈网络引擎（基于 .NET 10 原生 SocketsHttpHandler）：
/// - 支持强制绕过系统代理（UseProxy = false）、HTTP/2 连接池复用与 IPv4 优先建连（杜绝国内 IPv6 黑洞空等）
/// - 支持软件内 Cloudflare 优选 IP（ConnectCallback），仅对 airlabs.co / www.hongkongairport.com 生效，不修改系统 hosts
/// - 内置运行时自动自愈：当默认 DNS IP 在国内晚高峰丢包/TLS 挂起时，自动并发探测官方 Cloudflare Anycast 节点（0 额度）并秒级切换至可用最快节点
/// - 任意优选 IP 失效时，自动无缝回退系统 DNS IPv4 并支持按域名独立缓存可用节点，永不死锁
/// </summary>
internal static class DirectHttpEngine
{
    private static readonly string[] OfficialCloudflareCandidates =
    [
        "104.21.16.1",
        "104.21.32.1",
        "104.21.48.1",
        "104.21.64.1",
        "104.21.80.1",
        "104.16.51.111",
        "104.16.132.229",
        "104.16.248.249",
        "104.17.148.22",
        "104.17.209.9",
        "104.18.2.161",
        "104.18.3.161",
        "104.18.26.120",
        "104.26.10.1",
        "104.26.12.1",
        "162.159.135.42",
        "162.159.136.42",
        "172.64.147.1",
        "172.64.155.1",
        "172.67.128.1",
        "172.67.168.1",
        "172.67.210.1",
        "188.114.96.3",
        "188.114.97.3"
    ];

    private sealed record AutoHealEntry(IPAddress[] Ips, long ExpiresTickMs);

    private const long AutoHealTtlMs = 15L * 60 * 1000;
    private static readonly ConcurrentDictionary<string, AutoHealEntry> AutoPreferredByHost = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsCloudflareManagedHost(string host)
    {
        return host.Equals("airlabs.co", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("www.hongkongairport.com", StringComparison.OrdinalIgnoreCase);
    }

    public static void ClearAutoPreferredIps(string? host = null)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            AutoPreferredByHost.Clear();
            return;
        }
        AutoPreferredByHost.TryRemove(host.Trim(), out _);
    }

    public static IPAddress[] GetAutoPreferredIps(string host)
    {
        if (AutoPreferredByHost.TryGetValue(host, out var entry))
        {
            if (Environment.TickCount64 <= entry.ExpiresTickMs && entry.Ips.Length > 0)
            {
                return entry.Ips;
            }
            AutoPreferredByHost.TryRemove(host, out _);
        }
        return [];
    }

    public static IPAddress[] ParsePreferredIps(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var tokens = raw.Split(new[] { ',', ';', ' ', '\t', '\r', '\n', '，', '、' }, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<IPAddress>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in tokens)
        {
            var trimmed = tok.Trim();
            if (IPAddress.TryParse(trimmed, out var ip) && seen.Add(ip.ToString()))
            {
                list.Add(ip);
                if (list.Count >= 6) break;
            }
        }
        return list.ToArray();
    }

    public static HttpClient CreateClient(bool directConnect, IPAddress[] preferredIps)
    {
        var manualIps = preferredIps ?? [];
        var handler = new SocketsHttpHandler
        {
            UseProxy = !directConnect,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            EnableMultipleHttp2Connections = true
        };

        // 始终挂载 ConnectCallback：
        // 1. Cloudflare 托管目标按「运行时自愈优选 IP → 用户手动优选 IP → 系统 DNS（IPv4 优先）」顺序快速建连
        // 2. 强制 IPv4 优先，避免国内宽带双栈环境下对海外 IPv6 黑洞白白空等
        handler.ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var port = context.DnsEndPoint.Port;

            if (IsCloudflareManagedHost(host))
            {
                var orderedIps = new List<IPAddress>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var ip in GetAutoPreferredIps(host))
                {
                    if (seen.Add(ip.ToString())) orderedIps.Add(ip);
                }
                foreach (var ip in manualIps)
                {
                    if (seen.Add(ip.ToString())) orderedIps.Add(ip);
                }

                foreach (var ip in orderedIps)
                {
                    var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        using var tryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        tryCts.CancelAfter(TimeSpan.FromMilliseconds(2600));
                        await sock.ConnectAsync(new IPEndPoint(ip, port), tryCts.Token).ConfigureAwait(false);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch
                    {
                        sock.Dispose();
                        if (ct.IsCancellationRequested) throw;
                    }
                }
            }

            return await ConnectViaSystemDnsAsync(host, port, ct).ConfigureAwait(false);
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan // 超时由单次请求的 CancellationTokenSource 精准控制
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private static async Task<NetworkStream> ConnectViaSystemDnsAsync(string host, int port, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        // 优先尝试 IPv4，兼容国内部分仅 IPv4 或 IPv6 国际出口受限环境，避免 IPv6 建连空等
        Array.Sort(addresses, (a, b) =>
            (a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .CompareTo(b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1));

        // 限制单次 DNS 回退最多串行尝试 3 个地址（每址 2.6s），防止死地址堆积耗尽外层超时窗口
        var maxTries = Math.Min(addresses.Length, 3);
        Exception? lastEx = null;
        for (var i = 0; i < maxTries; i++)
        {
            var addr = addresses[i];
            var sock = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                using var tryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tryCts.CancelAfter(TimeSpan.FromMilliseconds(2600));
                await sock.ConnectAsync(new IPEndPoint(addr, port), tryCts.Token).ConfigureAwait(false);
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
    }

    /// <summary>
    /// 并发探测官方 Cloudflare Anycast 边缘节点对指定域名的真实 TCP + TLS 握手耗时（消耗 0 API 额度）。
    /// 当 stopAfterWinners > 0 时，一旦收集到足够多可用快速节点立即提前返回（通常仅 ~450ms）。
    /// </summary>
    public static async Task<List<CloudflareProbeItem>> ProbeCloudflareIpsAsync(
        CancellationToken ct,
        string targetHost = "airlabs.co",
        int stopAfterWinners = 0)
    {
        var candidateSet = new HashSet<string>(OfficialCloudflareCandidates, StringComparer.OrdinalIgnoreCase);
        try
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(TimeSpan.FromMilliseconds(1000));
            var dnsIps = await Dns.GetHostAddressesAsync(targetHost, dnsCts.Token).ConfigureAwait(false);
            foreach (var ip in dnsIps)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork) candidateSet.Add(ip.ToString());
            }
        }
        catch
        {
            // DNS 异常时继续探测内置官方网段
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var winners = new ConcurrentBag<CloudflareProbeItem>();
        var winnerCount = 0;

        var tasks = candidateSet.Select(async ipStr =>
        {
            var item = await ProbeSingleIpAsync(ipStr, targetHost, raceCts.Token).ConfigureAwait(false);
            if (item != null)
            {
                winners.Add(item);
                if (stopAfterWinners > 0 && Interlocked.Increment(ref winnerCount) >= stopAfterWinners)
                {
                    try { raceCts.Cancel(); } catch { }
                }
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 提前凑齐可用节点或外层超时属正常结束
        }

        return winners
            .OrderBy(r => r.LatencyMs)
            .ToList();
    }

    /// <summary>
    /// 运行时自动自愈：为指定 Cloudflare 域名并发竞速找出最快 TLS 可用边缘 IP（0 API 额度），并写入内存缓存。
    /// </summary>
    public static async Task<List<CloudflareProbeItem>> AutoHealHostAsync(string targetHost, CancellationToken ct)
    {
        if (!IsCloudflareManagedHost(targetHost)) return [];
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromMilliseconds(2800));

        var winners = await ProbeCloudflareIpsAsync(probeCts.Token, targetHost, stopAfterWinners: 3).ConfigureAwait(false);
        if (winners.Count == 0) return [];

        var topIps = winners
            .Take(3)
            .Select(w => IPAddress.TryParse(w.Ip, out var ip) ? ip : null)
            .Where(ip => ip != null)
            .Select(ip => ip!)
            .ToArray();

        if (topIps.Length > 0)
        {
            AutoPreferredByHost[targetHost] = new AutoHealEntry(topIps, Environment.TickCount64 + AutoHealTtlMs);
        }
        return winners;
    }

    private static async Task<CloudflareProbeItem?> ProbeSingleIpAsync(string ipStr, string targetHost, CancellationToken ct)
    {
        if (!IPAddress.TryParse(ipStr, out var ip)) return null;
        using var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromMilliseconds(2400));
            var sw = Stopwatch.StartNew();
            await sock.ConnectAsync(new IPEndPoint(ip, 443), probeCts.Token).ConfigureAwait(false);

            using var ns = new NetworkStream(sock, ownsSocket: false);
            using var ssl = new SslStream(ns, leaveInnerStreamOpen: false);
            var sslOpts = new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            };
            await ssl.AuthenticateAsClientAsync(sslOpts, probeCts.Token).ConfigureAwait(false);
            sw.Stop();
            return new CloudflareProbeItem(ipStr, Math.Max(1, (int)Math.Round(sw.Elapsed.TotalMilliseconds)));
        }
        catch
        {
            return null;
        }
    }
}
