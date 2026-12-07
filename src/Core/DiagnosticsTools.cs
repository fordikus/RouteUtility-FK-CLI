using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretFK.Cli.Core;

public enum LogLevel { Info, Success, Warning, Error }

public readonly record struct DpiSuiteTarget(string Id, string Provider, string Country, string Host);

public readonly record struct ProtocolProbeResult(bool Ok, int? StatusCode, bool SslError, bool DpiStalled, int LatencyMs);

public readonly record struct StrategyEvaluationResult(
    int DiscordOk,
    int DiscordTotal,
    int YouTubeOk,
    int YouTubeTotal,
    bool Tls13Ok,
    bool HasSslHijack,
    bool Dpi16To20KbOk,
    int AvgMs,
    int Score);

public readonly record struct StrategyBenchmarkRow(
    string Strategy,
    int DiscordOk,
    int DiscordTotal,
    int YouTubeOk,
    int YouTubeTotal,
    bool Tls13Ok,
    bool HasSslHijack,
    bool Dpi16To20KbOk,
    int AvgMs,
    int Score);

/// <summary>
/// Live network diagnostics & strategy evaluation engine ported 1:1 from TestFK DiagnosticsService:
/// TCP + HTTP/TLS 1.2/TLS 1.3 probes, SSL hijack detection, Discord/YouTube matrix,
/// hyperion-cs TCP 16-20 KB DPI freeze detection, DNS purity, packet loss, and UDP DNS fallback.
/// </summary>
public static class DiagnosticsTools
{
    private const string ChromeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    private const string DpiSuiteUrl = "https://hyperion-cs.github.io/dpi-checkers/ru/tcp-16-20/suite.v2.json";
    private const int DpiPayloadBytes = 65536;

    private static readonly ConcurrentDictionary<string, (IPAddress Addr, long TickMs)> DnsIpv4Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly byte[] DpiRandomPayload = CreateRandomPayload(DpiPayloadBytes);

    private static readonly HttpClient SharedHttpClient = CreateProbeClient(SslProtocols.Tls12 | SslProtocols.Tls13, freshConnections: false, 3200);
    private static readonly HttpClient SharedTls12Client = CreateProbeClient(SslProtocols.Tls12, freshConnections: false, 3200);
    private static readonly HttpClient SharedTls13Client = CreateProbeClient(SslProtocols.Tls13, freshConnections: false, 3200);

    private static IReadOnlyList<DpiSuiteTarget>? _cachedDpiTargets;
    private static long _dpiTargetsFetchedTick;

    private static byte[] CreateRandomPayload(int length)
    {
        byte[] buf = new byte[length];
        Random.Shared.NextBytes(buf);
        return buf;
    }

    private static HttpClient CreateProbeClient(SslProtocols sslProtocols, bool freshConnections, int timeoutMs)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = freshConnections ? TimeSpan.Zero : TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = freshConnections ? 6 : 12,
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(3200),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = sslProtocols
            },
            ConnectCallback = async (ctx, ct) =>
            {
                IPAddress? ip = await ResolveCachedIpv4Async(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    if (ip != null)
                    {
                        await sock.ConnectAsync(ip, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await sock.ConnectAsync(ctx.DnsEndPoint, ct).ConfigureAwait(false);
                    }
                    return new NetworkStream(sock, ownsSocket: true);
                }
                catch
                {
                    sock.Dispose();
                    throw;
                }
            }
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(timeoutMs)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ChromeUserAgent);
        return client;
    }

    private static readonly string[] BenchmarkHosts =
    [
        "discord.com",
        "gateway.discord.gg",
        "cdn.discordapp.com",
        "updates.discord.com",
        "www.youtube.com",
        "youtu.be",
        "i.ytimg.com",
        "redirector.googlevideo.com"
    ];

    public static async Task WarmupDnsAsync(CancellationToken ct = default)
    {
        Task[] tasks = BenchmarkHosts
            .Select(host => (Task)ResolveCachedIpv4Async(host, ct))
            .ToArray();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public static async Task<StrategyEvaluationResult> EvaluateStrategyAsync(
        bool includeDpi16To20KbSuite,
        CancellationToken ct = default)
    {
        // Fresh non-pooled clients per strategy prevent reusing keep-alive TLS sockets from prior strategies
        using HttpClient tls12 = CreateProbeClient(SslProtocols.Tls12, freshConnections: true, 3800);
        using HttpClient tls13 = CreateProbeClient(SslProtocols.Tls13, freshConnections: true, 3800);
        using HttpClient std = CreateProbeClient(SslProtocols.Tls12 | SslProtocols.Tls13, freshConnections: true, 4200);

        Task<ProtocolProbeResult> dcWeb12 = ProbeHeadWithClientAsync(tls12, new Uri("https://discord.com"), 3600, ct);
        Task<ProtocolProbeResult> dcWeb13 = ProbeHeadWithClientAsync(tls13, new Uri("https://discord.com"), 3600, ct);
        Task<ProtocolProbeResult> dcGw = ProbeHeadWithClientAsync(std, new Uri("https://gateway.discord.gg"), 3600, ct);
        Task<ProtocolProbeResult> dcCdn = ProbeHeadWithClientAsync(std, new Uri("https://cdn.discordapp.com"), 3600, ct);
        Task<ProtocolProbeResult> dcUpd = ProbeHeadWithClientAsync(std, new Uri("https://updates.discord.com"), 3600, ct);

        Task<ProtocolProbeResult> ytWeb12 = ProbeHeadWithClientAsync(tls12, new Uri("https://www.youtube.com/generate_204"), 3600, ct);
        Task<ProtocolProbeResult> ytWeb13 = ProbeHeadWithClientAsync(tls13, new Uri("https://www.youtube.com/generate_204"), 3600, ct);
        Task<ProtocolProbeResult> ytShort = ProbeHeadWithClientAsync(std, new Uri("https://youtu.be"), 3600, ct);
        Task<ProtocolProbeResult> ytImg = ProbeGetPartialAsync(std, new Uri("https://i.ytimg.com/vi/dQw4w9WgXcQ/maxresdefault.jpg"), 24576, 4000, ct);
        Task<ProtocolProbeResult> ytVid = ProbeHeadWithClientAsync(std, new Uri("https://redirector.googlevideo.com/report_mapping"), 3600, ct);

        Task<bool> dpiSuiteTask = includeDpi16To20KbSuite
            ? ProbeDpi16To20KbSuiteAsync(std, tls12, tls13, ct)
            : Task.FromResult(true);

        await Task.WhenAll(dcWeb12, dcWeb13, dcGw, dcCdn, dcUpd, ytWeb12, ytWeb13, ytShort, ytImg, ytVid, dpiSuiteTask)
            .ConfigureAwait(false);

        bool dcWebOk = dcWeb12.Result.Ok || dcWeb13.Result.Ok;
        int dcOk = (dcWebOk ? 1 : 0) + (dcGw.Result.Ok ? 1 : 0) + (dcCdn.Result.Ok ? 1 : 0) + (dcUpd.Result.Ok ? 1 : 0);

        bool ytWebOk = ytWeb12.Result.Ok || ytWeb13.Result.Ok;
        int ytOk = (ytWebOk ? 1 : 0) + (ytShort.Result.Ok ? 1 : 0) + (ytImg.Result.Ok ? 1 : 0) + (ytVid.Result.Ok ? 1 : 0);

        bool tls13Ok = dcWeb13.Result.Ok && ytWeb13.Result.Ok;
        bool hasSslHijack = dcWeb12.Result.SslError || dcWeb13.Result.SslError || dcGw.Result.SslError ||
                            dcCdn.Result.SslError || dcUpd.Result.SslError || ytWeb12.Result.SslError ||
                            ytWeb13.Result.SslError || ytVid.Result.SslError || ytImg.Result.SslError;

        bool dpiClean = dpiSuiteTask.Result && !ytImg.Result.DpiStalled;

        int[] latencies = new[]
        {
            dcWeb13.Result.Ok ? dcWeb13.Result.LatencyMs : (dcWeb12.Result.Ok ? dcWeb12.Result.LatencyMs : 0),
            dcGw.Result.Ok ? dcGw.Result.LatencyMs : 0,
            dcCdn.Result.Ok ? dcCdn.Result.LatencyMs : 0,
            ytWeb13.Result.Ok ? ytWeb13.Result.LatencyMs : (ytWeb12.Result.Ok ? ytWeb12.Result.LatencyMs : 0),
            ytVid.Result.Ok ? ytVid.Result.LatencyMs : 0
        }.Where(ms => ms > 0).ToArray();

        int avgMs = latencies.Length > 0 ? (int)Math.Round(latencies.Average()) : 0;

        int score = ((dcOk + ytOk) * 4000)
                    + (tls13Ok ? 1500 : 0)
                    + (dpiClean ? 2500 : 0)
                    - (hasSslHijack ? 8000 : 0)
                    - (avgMs > 0 ? avgMs : 5000);

        return new StrategyEvaluationResult(
            dcOk, 4,
            ytOk, 4,
            tls13Ok,
            hasSslHijack,
            dpiClean,
            avgMs,
            score);
    }

    private static async Task<IReadOnlyList<DpiSuiteTarget>> GetDpiSuiteTargetsAsync(CancellationToken ct = default)
    {
        long now = Environment.TickCount64;
        if (_cachedDpiTargets != null && now - _dpiTargetsFetchedTick < 300_000)
        {
            return _cachedDpiTargets;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(3500);
            byte[] json = await SharedHttpClient.GetByteArrayAsync(DpiSuiteUrl, cts.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var list = new List<DpiSuiteTarget>();
                foreach (JsonElement el in doc.RootElement.EnumerateArray())
                {
                    string id = el.TryGetProperty("id", out JsonElement pId) ? (pId.GetString() ?? string.Empty) : string.Empty;
                    string provider = el.TryGetProperty("provider", out JsonElement pProv) ? (pProv.GetString() ?? string.Empty) : string.Empty;
                    string country = el.TryGetProperty("country", out JsonElement pCountry) ? (pCountry.GetString() ?? string.Empty) : string.Empty;
                    string host = el.TryGetProperty("host", out JsonElement pHost) ? (pHost.GetString() ?? string.Empty) : string.Empty;
                    if (!string.IsNullOrWhiteSpace(host))
                    {
                        list.Add(new DpiSuiteTarget(id, provider, country, host.Trim()));
                    }
                }

                if (list.Count > 0)
                {
                    _cachedDpiTargets = list;
                    _dpiTargetsFetchedTick = now;
                    return list;
                }
            }
        }
        catch
        {
        }

        return _cachedDpiTargets ?? Array.Empty<DpiSuiteTarget>();
    }

    private static async Task<bool> ProbeDpi16To20KbSuiteAsync(
        HttpClient stdClient,
        HttpClient tls12Client,
        HttpClient tls13Client,
        CancellationToken ct)
    {
        IReadOnlyList<DpiSuiteTarget> targets = await GetDpiSuiteTargetsAsync(ct).ConfigureAwait(false);
        if (targets.Count == 0) return true;

        DpiSuiteTarget[] sample = targets
            .Where(t => !t.Provider.Equals("Self check", StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToArray();
        if (sample.Length == 0) sample = targets.Take(3).ToArray();

        Task<bool>[] checks = sample.Select(async target =>
        {
            if (!Uri.TryCreate($"https://{target.Host}", UriKind.Absolute, out Uri? uri)) return true;

            Task<ProtocolProbeResult> pStd = ProbeDpiPostWithClientAsync(stdClient, uri, 2600, ct);
            Task<ProtocolProbeResult> p12 = ProbeDpiPostWithClientAsync(tls12Client, uri, 2600, ct);
            Task<ProtocolProbeResult> p13 = ProbeDpiPostWithClientAsync(tls13Client, uri, 2600, ct);
            await Task.WhenAll(pStd, p12, p13).ConfigureAwait(false);

            bool anyStalled = pStd.Result.DpiStalled || p12.Result.DpiStalled || p13.Result.DpiStalled;
            bool anyOk = pStd.Result.Ok || p12.Result.Ok || p13.Result.Ok;
            return !anyStalled && anyOk;
        }).ToArray();

        bool[] outcomes = await Task.WhenAll(checks).ConfigureAwait(false);
        return outcomes.Count(ok => ok) >= Math.Max(1, sample.Length - 1);
    }

    private static async Task<ProtocolProbeResult> ProbeHeadWithClientAsync(
        HttpClient client,
        Uri uri,
        int timeoutMs,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeoutMs);

            using var req = new HttpRequestMessage(HttpMethod.Head, uri);
            using HttpResponseMessage resp = await client
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .WaitAsync(linkedCts.Token)
                .ConfigureAwait(false);
            sw.Stop();
            int code = (int)resp.StatusCode;
            return new ProtocolProbeResult(code is >= 200 and < 500, code, false, false, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ProtocolProbeResult(false, null, IsSslHijackException(ex), false, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
    }

    private static async Task<ProtocolProbeResult> ProbeGetPartialAsync(
        HttpClient client,
        Uri uri,
        int targetReadBytes,
        int timeoutMs,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int totalRead = 0;
        bool headersReceived = false;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeoutMs);

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Range = new RangeHeaderValue(0, Math.Max(4096, targetReadBytes - 1));
            using HttpResponseMessage resp = await client
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .WaitAsync(linkedCts.Token)
                .ConfigureAwait(false);

            int code = (int)resp.StatusCode;
            if (code >= 500)
            {
                return new ProtocolProbeResult(false, code, false, false, (int)Math.Max(1, sw.ElapsedMilliseconds));
            }

            headersReceived = true;
            using Stream body = await resp.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
            byte[] buffer = new byte[4096];
            while (totalRead < targetReadBytes)
            {
                int n = await body.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                totalRead += n;
            }

            sw.Stop();
            return new ProtocolProbeResult(totalRead > 0, code, false, false, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (headersReceived && totalRead > 0 && totalRead < targetReadBytes)
        {
            sw.Stop();
            return new ProtocolProbeResult(false, null, false, DpiStalled: true, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ProtocolProbeResult(false, null, IsSslHijackException(ex), false, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
    }

    private static async Task<ProtocolProbeResult> ProbeDpiPostWithClientAsync(
        HttpClient client,
        Uri uri,
        int timeoutMs,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeoutMs);

            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            req.Headers.Range = new RangeHeaderValue(0, DpiPayloadBytes - 1);
            req.Content = new ByteArrayContent(DpiRandomPayload);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            using HttpResponseMessage resp = await client
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .WaitAsync(linkedCts.Token)
                .ConfigureAwait(false);
            sw.Stop();
            int code = (int)resp.StatusCode;
            return new ProtocolProbeResult(code is >= 200 and < 500, code, false, false, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && sw.ElapsedMilliseconds >= timeoutMs - 250)
        {
            sw.Stop();
            return new ProtocolProbeResult(false, null, false, DpiStalled: true, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ProtocolProbeResult(false, null, IsSslHijackException(ex), false, (int)Math.Max(1, sw.ElapsedMilliseconds));
        }
    }

    private static bool IsSslHijackException(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException) return true;
            string msg = cur.Message;
            if (msg.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("trust relationship", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static int MinPositive(params int[] values)
    {
        int best = int.MaxValue;
        foreach (int v in values)
        {
            if (v > 0 && v < best) best = v;
        }
        return best == int.MaxValue ? 1 : best;
    }

    private static async Task<IPAddress?> ResolveCachedIpv4Async(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal)) return literal;

        long now = Environment.TickCount64;
        if (DnsIpv4Cache.TryGetValue(host, out var cached) && now - cached.TickMs < 300_000) return cached.Addr;

        try
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(650);
            IPAddress[] addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, CancellationToken.None)
                .WaitAsync(dnsCts.Token)
                .ConfigureAwait(false);
            if (addrs.Length > 0)
            {
                DnsIpv4Cache[host] = (addrs[0], now);
                return addrs[0];
            }
        }
        catch
        {
        }

        IPAddress? fallbackIp = await QueryUdpDnsAAsync(host, ct).ConfigureAwait(false);
        if (fallbackIp != null)
        {
            DnsIpv4Cache[host] = (fallbackIp, now);
            return fallbackIp;
        }

        return cached.Addr;
    }

    private static async Task<IPAddress?> QueryUdpDnsAAsync(string host, CancellationToken ct)
    {
        foreach (string resolver in new[] { "1.1.1.1", "8.8.8.8" })
        {
            try
            {
                byte[] query = BuildDnsAQuery(host);
                using var udp = new UdpClient(AddressFamily.InterNetwork);
                using var rCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                rCts.CancelAfter(550);

                await udp.SendAsync(query, new IPEndPoint(IPAddress.Parse(resolver), 53), rCts.Token).ConfigureAwait(false);
                UdpReceiveResult recv = await udp.ReceiveAsync(rCts.Token).ConfigureAwait(false);
                IPAddress? parsed = ParseFirstDnsARecord(recv.Buffer);
                if (parsed != null) return parsed;
            }
            catch
            {
            }
        }
        return null;
    }

    private static byte[] BuildDnsAQuery(string host)
    {
        var buf = new List<byte>(64)
        {
            0x24, 0x1A, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        };
        foreach (string label in host.TrimEnd('.').Split('.'))
        {
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(label);
            buf.Add((byte)bytes.Length);
            buf.AddRange(bytes);
        }
        buf.Add(0x00);
        buf.Add(0x00); buf.Add(0x01);
        buf.Add(0x00); buf.Add(0x01);
        return buf.ToArray();
    }

    private static IPAddress? ParseFirstDnsARecord(byte[] packet)
    {
        if (packet.Length < 12) return null;
        int anCount = (packet[6] << 8) | packet[7];
        if (anCount == 0) return null;

        int pos = 12;
        while (pos < packet.Length && packet[pos] != 0)
        {
            if ((packet[pos] & 0xC0) == 0xC0) { pos += 2; break; }
            pos += packet[pos] + 1;
        }
        if (pos < packet.Length && packet[pos] == 0) pos++;
        pos += 4;

        for (int i = 0; i < anCount && pos + 12 <= packet.Length; i++)
        {
            if ((packet[pos] & 0xC0) == 0xC0) pos += 2;
            else
            {
                while (pos < packet.Length && packet[pos] != 0) pos += packet[pos] + 1;
                pos++;
            }

            if (pos + 10 > packet.Length) break;
            int type = (packet[pos] << 8) | packet[pos + 1];
            int rdLen = (packet[pos + 8] << 8) | packet[pos + 9];
            pos += 10;

            if (type == 1 && rdLen == 4 && pos + 4 <= packet.Length)
            {
                return new IPAddress([packet[pos], packet[pos + 1], packet[pos + 2], packet[pos + 3]]);
            }
            pos += rdLen;
        }
        return null;
    }

    private static async Task<int?> MeasureTcpConnectAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeoutMs);

            IPAddress? addr = await ResolveCachedIpv4Async(host, linkedCts.Token).ConfigureAwait(false);
            if (addr == null) return null;

            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            var sw = Stopwatch.StartNew();
            await sock.ConnectAsync(addr, port, linkedCts.Token).AsTask().WaitAsync(linkedCts.Token).ConfigureAwait(false);
            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch
        {
            return null;
        }
    }
}
