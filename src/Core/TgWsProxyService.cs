using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretFK.Cli.Core;

public sealed class TgProxyConfig
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 1443;
    public string Secret { get; init; } = "fbe0ef2d648014f07fb6f0e41aa2ec03";
    public string DcIps { get; init; } = "2:149.154.167.220, 4:149.154.167.220";
    public int PoolSize { get; init; } = 4;
    public int BufferKb { get; init; } = 256;
    public bool CfProxyFallback { get; init; } = true;
    public string CfDomains { get; init; } = string.Empty;
    public string WorkerDomains { get; init; } = string.Empty;
    public string FakeTlsDomain { get; init; } = string.Empty;
    public bool ForceTestDc { get; init; }
    public bool ProxyProtocol { get; init; }
    public bool NoSecure { get; init; }
    public bool NoDirect { get; init; }
}

public readonly record struct TgProxyStatsSnapshot(
    bool IsRunning,
    string Host,
    int Port,
    long ConnectionsActive,
    long ConnectionsTotal,
    long BytesUp,
    long BytesDown);

/// <summary>
/// Full native C# MTProto WebSocket + FakeTLS + Cloudflare fallback proxy engine,
/// faithfully ported from zapret 1.4.2 tg-proxy.js with live connection/traffic telemetry.
/// </summary>
public sealed class TgWsProxyService : IDisposable
{
    private const string FrontingSni = "sprinthost.ru";
    private const string CfDomainsRawUrl = "https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt";
    private const string CfDomainsApiUrl = "https://api.github.com/repos/Flowseal/tg-ws-proxy/contents/.github/cfproxy-domains.txt";

    private static readonly Dictionary<int, string> DefaultDcIps = new()
    {
        [1] = "149.154.175.50",
        [2] = "149.154.167.51",
        [3] = "149.154.175.100",
        [4] = "149.154.167.91",
        [5] = "149.154.171.5"
    };

    private static readonly Dictionary<int, string> TestDcIps = new()
    {
        [1] = "149.154.175.10",
        [2] = "149.154.167.40",
        [3] = "149.154.175.117"
    };

    private static readonly Dictionary<int, string> FallbackDcIps = new()
    {
        [1] = "149.154.175.50",
        [2] = "149.154.167.51",
        [3] = "149.154.175.100",
        [4] = "149.154.167.91",
        [5] = "149.154.171.5",
        [203] = "91.105.192.100"
    };

    private static readonly Dictionary<int, string[]> DcHostnames = new()
    {
        [1] = ["pluto.web.telegram.org", "kws1.web.telegram.org", "kws1-1.web.telegram.org"],
        [2] = ["kws2.web.telegram.org", "venus.web.telegram.org", "kws2-1.web.telegram.org"],
        [3] = ["aurora.web.telegram.org", "kws3.web.telegram.org", "kws3-1.web.telegram.org"],
        [4] = ["vesta.web.telegram.org", "vesta-1.web.telegram.org", "kws4.web.telegram.org", "kws4-1.web.telegram.org"],
        [5] = ["flora.web.telegram.org", "flora-1.web.telegram.org", "kws5.web.telegram.org", "kws5-1.web.telegram.org"]
    };

    private static readonly byte[][] FallbackAltSecrets =
    [
        Convert.FromHexString("fbe0ef2d648014f07fb6f0e41aa2ec03"),
        Convert.FromHexString("a08fb648bff468ed865fafb582941d7e"),
        Convert.FromHexString("1603010200010001fc030386e24c3add"),
        Convert.FromHexString("ed5db7e29985f16a49425453b777a9c7"),
        Convert.FromHexString("01cfbe85461595f62ca89f523e67c96a"),
        Convert.FromHexString("45228e898cd2b193c8eebb599e5002b6"),
        Convert.FromHexString("9773aa1aa54f4f7b80e44bef04986cea")
    ];

    private static readonly string[] EncodedDefaultCfDomains =
    [
        "virkgj.com", "vmmzovy.com", "mkuosckvso.com", "zaewayzmplad.com",
        "twdmbzcm.com", "awzwsldi.com", "clngqrflngqin.com", "tjacxbqtj.com",
        "bxaxtxmrw.com", "dmohrsgmohcrwb.com", "vwbmtmoi.com", "khgrre.com",
        "ulihssf.com", "tmhqsdqmfpmk.com", "xwuwoqbm.com", "orgcnunpj.com",
        "zhkuldz.com", "zypoljnslxa.com", "efabnxaowuzs.com", "zaftuzsftqdq.com"
    ];

    private static readonly byte[] ProtoTagAbridged = [0xEF, 0xEF, 0xEF, 0xEF];
    private static readonly byte[] ProtoTagIntermediate = [0xEE, 0xEE, 0xEE, 0xEE];
    private static readonly byte[] ProtoTagSecure = [0xDD, 0xDD, 0xDD, 0xDD];
    private static readonly byte[] Zero64 = new byte[64];
    private static readonly HashSet<uint> ReservedStarts = [0x48454144, 0x504F5354, 0x47455420, 0xEEEEEEEE, 0xDDDDDDDD, 0x16030102];

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<Socket, byte> _activeClients = new();
    private readonly ConcurrentDictionary<string, long> _wsBlacklist = new();
    private readonly ConcurrentDictionary<string, DateTime> _ipFailUntil = new();
    private readonly ConcurrentDictionary<string, DateTime> _cfDomainFailUntil = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<(RawWsClient Ws, DateTime Created)>> _wsPool = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _runCts;
    private volatile bool _isRunning;
    private string _listenHost = "127.0.0.1";
    private int _listenPort = 1443;
    private TgProxyConfig _cfg = new();
    private Dictionary<int, string> _customDcIps = new();
    private string[] _workerDomains = [];
    private List<string> _cfDomains = DecodeDefaultCfDomains();
    private string? _preferredCfDomain;
    private volatile bool _tryFrontingFirst;

    private long _connActive;
    private long _connTotal;
    private long _bytesUp;
    private long _bytesDown;

    public bool IsRunning => _isRunning && _listener != null;
    public string? LastStartFailureReason { get; private set; }
    public bool LastStartOwnedByExternalZapret { get; private set; }

    public TgProxyStatsSnapshot GetStats() => new(
        IsRunning,
        _listenHost,
        _listenPort,
        Math.Max(0, Interlocked.Read(ref _connActive)),
        Interlocked.Read(ref _connTotal),
        Interlocked.Read(ref _bytesUp),
        Interlocked.Read(ref _bytesDown));

    public static string NormalizeRaw32Secret(string? secret)
    {
        string s = (secret ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Length == 34 && (s.StartsWith("dd", StringComparison.Ordinal) || s.StartsWith("ee", StringComparison.Ordinal)))
        {
            s = s[2..];
        }
        return Regex.IsMatch(s, "^[0-9a-f]{32}$") ? s : "fbe0ef2d648014f07fb6f0e41aa2ec03";
    }

    public static string BuildTgLink(string host, int port, string secret, string? fakeTlsDomain)
    {
        string rawSecret = NormalizeRaw32Secret(secret);
        string effectiveHost = GetLinkHost(host);
        string tlsDomain = (fakeTlsDomain ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(tlsDomain))
        {
            string domainHex = Convert.ToHexString(Encoding.ASCII.GetBytes(tlsDomain)).ToLowerInvariant();
            return $"tg://proxy?server={effectiveHost}&port={port}&secret=ee{rawSecret}{domainHex}";
        }
        return $"tg://proxy?server={effectiveHost}&port={port}&secret=dd{rawSecret}";
    }

    public async Task<bool> StartAsync(TgProxyConfig config, Action<string, LogLevel> log)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string host = string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim();
            int port = Math.Clamp(config.Port, 1, 65535);

            if (IsRunning && string.Equals(_listenHost, host, StringComparison.OrdinalIgnoreCase) && _listenPort == port)
            {
                return true;
            }

            await StopCoreAsync(silent: true, log).ConfigureAwait(false);

            // Clean up any orphaned legacy external TgWsProxy.exe holding port
            foreach (Process p in Process.GetProcessesByName("TgWsProxy"))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
            }

            _cfg = config;
            _customDcIps = ParseDcIpMap(config.DcIps);
            _workerDomains = ParseDomainList(config.WorkerDomains);
            string[] userCf = ParseDomainList(config.CfDomains);
            _cfDomains = userCf.Length > 0 ? userCf.ToList() : DecodeDefaultCfDomains();
            _preferredCfDomain = _cfDomains.FirstOrDefault();

            _wsBlacklist.Clear();
            _ipFailUntil.Clear();
            _cfDomainFailUntil.Clear();
            ClearWsPool();
            _tryFrontingFirst = false;

            Interlocked.Exchange(ref _connActive, 0);
            Interlocked.Exchange(ref _connTotal, 0);
            Interlocked.Exchange(ref _bytesUp, 0);
            Interlocked.Exchange(ref _bytesDown, 0);

            IPAddress bindAddr = IPAddress.TryParse(host, out IPAddress? parsedIp) ? parsedIp : IPAddress.Loopback;
            LastStartFailureReason = null;
            LastStartOwnedByExternalZapret = false;

            TcpListener listener = StartTcpListenerWithConflictCheck(bindAddr, port, log, out bool handledByExternalZapret, out string? conflictMsg);
            if (handledByExternalZapret)
            {
                LastStartOwnedByExternalZapret = true;
                _isRunning = false;
                return false;
            }
            if (!string.IsNullOrEmpty(conflictMsg))
            {
                LastStartFailureReason = conflictMsg;
                _isRunning = false;
                return false;
            }

            _listener = listener;
            _listenHost = host;
            _listenPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _isRunning = true;
            _runCts = new CancellationTokenSource();

            byte[] primarySecret = Convert.FromHexString(NormalizeRaw32Secret(config.Secret));
            CancellationToken ct = _runCts.Token;

            _ = Task.Run(() => AcceptLoopAsync(listener, primarySecret, ct), ct);

            if (config.CfProxyFallback && userCf.Length == 0)
            {
                _ = Task.Run(() => RefreshCfProxyDomainsAsync(ct), ct);
            }
            if (config.PoolSize > 0)
            {
                _ = Task.Run(() => WarmupWsPoolAsync(ct), ct);
            }

            log($"Telegram-прокси запущен на {_listenHost}:{_listenPort}", LogLevel.Success);
            return true;
        }
        catch (Exception ex)
        {
            LastStartFailureReason = ex.Message;
            log($"Ошибка запуска Telegram-прокси: {ex.Message}", LogLevel.Error);
            _isRunning = false;
            return false;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static TcpListener StartTcpListenerWithConflictCheck(
        IPAddress bindAddr,
        int port,
        Action<string, LogLevel> log,
        out bool handledByExternalZapret,
        out string? conflictMsg)
    {
        handledByExternalZapret = false;
        conflictMsg = null;

        var listener = new TcpListener(bindAddr, port);
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            try { listener.Stop(); } catch { }

            (int pid, string? procName) = FindListeningTcpPortOwner(port);
            if (pid > 0 && procName != null)
            {
                if (procName.Contains("TgWsProxy", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using Process stale = Process.GetProcessById(pid);
                        stale.Kill(entireProcessTree: true);
                        stale.WaitForExit(1500);
                        var retry = new TcpListener(bindAddr, port);
                        retry.Start();
                        return retry;
                    }
                    catch
                    {
                    }
                }

                if (procName.Contains("Zapret", StringComparison.OrdinalIgnoreCase))
                {
                    handledByExternalZapret = true;
                    log($"Telegram-прокси на {bindAddr}:{port} уже работает в другой копии {procName} (PID {pid})", LogLevel.Info);
                    return listener;
                }

                conflictMsg = $"Порт {port} занят процессом {procName} (PID {pid}) — укажите свободный порт в настройках прокси";
                log(conflictMsg, LogLevel.Warning);
                return listener;
            }

            conflictMsg = $"Порт {port} уже занят другим приложением — выберите другой порт в настройках прокси";
            log(conflictMsg, LogLevel.Warning);
            return listener;
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    internal static (int Pid, string? ProcessName) FindListeningTcpPortOwner(int port)
    {
        const int afInet = 2;
        const int tcpTableOwnerPidListener = 3;
        int size = 0;

        GetExtendedTcpTable(IntPtr.Zero, ref size, true, afInet, tcpTableOwnerPidListener, 0);
        if (size <= 0)
        {
            return (0, null);
        }

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            uint ret = GetExtendedTcpTable(buffer, ref size, true, afInet, tcpTableOwnerPidListener, 0);
            if (ret != 0)
            {
                return (0, null);
            }

            int numEntries = Marshal.ReadInt32(buffer);
            IntPtr rowPtr = IntPtr.Add(buffer, 4);
            // MIB_TCPROW_OWNER_PID is 24 bytes: state(4), localAddr(4), localPort(4), remoteAddr(4), remotePort(4), owningPid(4)
            for (int i = 0; i < numEntries; i++)
            {
                int localPortRaw = Marshal.ReadInt32(rowPtr, 8);
                int localPort = ((localPortRaw & 0xFF) << 8) | ((localPortRaw >> 8) & 0xFF);
                if (localPort == port)
                {
                    int pid = Marshal.ReadInt32(rowPtr, 20);
                    string? name = null;
                    try
                    {
                        using Process p = Process.GetProcessById(pid);
                        name = p.ProcessName;
                    }
                    catch
                    {
                    }
                    return (pid, name);
                }
                rowPtr = IntPtr.Add(rowPtr, 24);
            }
        }
        catch
        {
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return (0, null);
    }

    public async Task StopAsync(bool silent = false, Action<string, LogLevel>? log = null)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync(silent, log).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void Dispose()
    {
        _runCts?.Cancel();
        try { _listener?.Stop(); } catch { }
        ClearWsPool();
        foreach (Socket s in _activeClients.Keys.ToArray())
        {
            try { s.Close(); } catch { }
        }
        _runCts?.Dispose();
    }

    private Task StopCoreAsync(bool silent, Action<string, LogLevel>? log)
    {
        _isRunning = false;
        try { _runCts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;

        ClearWsPool();
        foreach (Socket s in _activeClients.Keys.ToArray())
        {
            try { s.Close(); } catch { }
        }
        _activeClients.Clear();

        Interlocked.Exchange(ref _connActive, 0);
        if (!silent)
        {
            log?.Invoke("MTProto прокси остановлен", LogLevel.Warning);
        }
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener listener, byte[] primarySecret, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _isRunning)
        {
            try
            {
                Socket client = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                int bufBytes = Math.Clamp(_cfg.BufferKb, 4, 4096) * 1024;
                client.SendBufferSize = bufBytes;
                client.ReceiveBufferSize = bufBytes;
                _activeClients.TryAdd(client, 0);

                _ = Task.Run(() => HandleClientAsync(client, primarySecret, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task HandleClientAsync(Socket client, byte[] primarySecret, CancellationToken ct)
    {
        Interlocked.Increment(ref _connTotal);
        Interlocked.Increment(ref _connActive);

        IMtprotoStream? io = null;
        try
        {
            using var rawStream = new NetworkStream(client, ownsSocket: false);
            var buffered = new BufferedTcpStream(rawStream);

            // Optional HAProxy v1 line
            if (_cfg.ProxyProtocol)
            {
                byte[] peek = await buffered.PeekAsync(6, 10000, ct).ConfigureAwait(false);
                if (peek.Length == 6 && Encoding.ASCII.GetString(peek) == "PROXY ")
                {
                    _ = await buffered.ReadLineAsciiAsync(10000, 512, ct).ConfigureAwait(false);
                }
            }

            List<byte[]> candidateSecrets = [primarySecret, .. FallbackAltSecrets];
            byte[] firstByte = await buffered.ReadExactlyAsync(1, 10000, ct).ConfigureAwait(false);
            if (firstByte.Length != 1)
            {
                return;
            }

            byte[] handshake;
            byte[] matchedSecret = primarySecret;

            if (firstByte[0] == 22) // FakeTLS ClientHello
            {
                byte[] restHdr = await buffered.ReadExactlyAsync(4, 10000, ct).ConfigureAwait(false);
                int recLen = (restHdr[2] << 8) | restHdr[3];
                if (recLen <= 0 || recLen > 32768) return;
                byte[] body = await buffered.ReadExactlyAsync(recLen, 10000, ct).ConfigureAwait(false);

                byte[] hello = new byte[5 + recLen];
                hello[0] = 22;
                Buffer.BlockCopy(restHdr, 0, hello, 1, 4);
                Buffer.BlockCopy(body, 0, hello, 5, recLen);

                (byte[] ClientRandom, byte[] SessionId, byte[] MatchedSecret)? verified = VerifyClientHello(hello, candidateSecrets);
                if (verified == null)
                {
                    if (!string.IsNullOrWhiteSpace(_cfg.FakeTlsDomain))
                    {
                        await ProxyToMaskingDomainAsync(buffered, rawStream, hello, _cfg.FakeTlsDomain, ct).ConfigureAwait(false);
                    }
                    return;
                }

                matchedSecret = verified.Value.MatchedSecret;
                byte[] serverHello = BuildServerHello(matchedSecret, verified.Value.ClientRandom, verified.Value.SessionId);
                await rawStream.WriteAsync(serverHello, ct).ConfigureAwait(false);
                await rawStream.FlushAsync(ct).ConfigureAwait(false);

                var fakeTlsIo = new FakeTlsStream(buffered, rawStream);
                io = fakeTlsIo;
                handshake = await fakeTlsIo.ReadExactlyDecryptedAsync(64, 10000, ct).ConfigureAwait(false);
            }
            else
            {
                byte[] rest = await buffered.ReadExactlyAsync(63, 10000, ct).ConfigureAwait(false);
                handshake = new byte[64];
                handshake[0] = firstByte[0];
                Buffer.BlockCopy(rest, 0, handshake, 1, 63);
                io = buffered;
            }

            HandshakeResult? parsed = TryHandshake(handshake, matchedSecret, candidateSecrets);
            if (parsed == null)
            {
                return;
            }

            int dc = parsed.Value.DcId;
            bool isTestDc = _cfg.ForceTestDc || dc >= 10000;
            if (dc >= 10000) dc -= 10000;
            int protoType = parsed.Value.ProtoType;
            int dcIdx = parsed.Value.IsMedia ? -dc : dc;

            byte[] relayInit = GenerateRelayInit(parsed.Value.ProtoTag, dcIdx);
            using var ctx = BuildCryptoCtx(parsed.Value.PrekeyIv, parsed.Value.MatchedSecret, relayInit);
            var splitter = new MsgSplitter(relayInit, protoType);

            string? targetIp = _customDcIps.TryGetValue(dc, out string? customIp)
                ? customIp
                : (_cfg.NoDirect ? null : DefaultDcIps.GetValueOrDefault(dc));

            string dcKey = $"{dc}{(isTestDc ? "t" : "")}{(parsed.Value.IsMedia ? "m" : "")}";
            string wsPath = isTestDc ? "/apiws_test" : "/apiws";

            RawWsClient? ws = null;
            if (targetIp != null && !_wsBlacklist.ContainsKey(dcKey))
            {
                ws = TryTakeFromPool(dc, parsed.Value.IsMedia);
                bool ipCooling = !isTestDc && _ipFailUntil.TryGetValue(targetIp, out DateTime until) && DateTime.UtcNow < until;

                if (ws == null && (!ipCooling || !_cfg.CfProxyFallback))
                {
                    if (!isTestDc)
                    {
                        string[] domains = GetWsDomains(dc);
                        bool allRedirect = true;
                        bool anyTimeout = false;

                        foreach (string dom in domains)
                        {
                            try
                            {
                                ws = await ConnectDirectWsWithFrontingAsync(targetIp, dom, wsPath, ct).ConfigureAwait(false);
                                allRedirect = false;
                                break;
                            }
                            catch (WsHandshakeException hEx) when (hEx.IsRedirect)
                            {
                            }
                            catch (TimeoutException)
                            {
                                anyTimeout = true;
                            }
                            catch
                            {
                                allRedirect = false;
                            }
                        }

                        if (ws == null)
                        {
                            if (anyTimeout)
                            {
                                _ipFailUntil[targetIp] = DateTime.UtcNow.AddSeconds(30);
                            }
                            if (allRedirect)
                            {
                                _wsBlacklist[dcKey] = 1;
                            }
                        }
                        else
                        {
                            _ipFailUntil.TryRemove(targetIp, out _);
                        }
                    }
                }
            }

            if (ws != null)
            {
                if (_cfg.PoolSize > 0 && targetIp != null && !isTestDc)
                {
                    _ = Task.Run(() => RefillPoolSlotAsync(dc, parsed.Value.IsMedia, targetIp, ct), ct);
                }

                await ws.SendBinaryAsync(relayInit, ct).ConfigureAwait(false);
                await BridgeWebSocketAsync(io, ws, ctx, splitter, ct).ConfigureAwait(false);
                return;
            }

            // Fallback chain: Worker -> CF Proxy -> Direct TCP
            string? fallbackDst = isTestDc ? TestDcIps.GetValueOrDefault(dc) : FallbackDcIps.GetValueOrDefault(dc);

            if (_workerDomains.Length > 0 && fallbackDst != null)
            {
                if (await TryCfWorkerFallbackAsync(io, relayInit, ctx, dc, fallbackDst, ct).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (_cfg.CfProxyFallback && !isTestDc)
            {
                if (await TryCfProxyFallbackAsync(io, relayInit, ctx, splitter, dc, ct).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (fallbackDst != null)
            {
                await TryTcpFallbackAsync(io, relayInit, ctx, fallbackDst, ct).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            Interlocked.Decrement(ref _connActive);
            _activeClients.TryRemove(client, out _);
            try { client.Close(); } catch { }
            client.Dispose();
        }
    }

    private async Task BridgeWebSocketAsync(IMtprotoStream io, RawWsClient ws, CryptoContext ctx, MsgSplitter splitter, CancellationToken ct)
    {
        using var bridgeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task upTask = Task.Run(async () =>
        {
            byte[] buf = new byte[65536];
            try
            {
                while (!bridgeCts.IsCancellationRequested)
                {
                    int read = await io.ReadAsync(buf, bridgeCts.Token).ConfigureAwait(false);
                    if (read <= 0) break;

                    Interlocked.Add(ref _bytesUp, read);
                    byte[] enc = new byte[read];
                    ctx.CltDec.Process(buf.AsSpan(0, read), enc);
                    ctx.TgEnc.Process(enc, enc);

                    List<byte[]> parts = splitter.Split(enc);
                    if (parts.Count == 1)
                    {
                        await ws.SendBinaryAsync(parts[0], bridgeCts.Token).ConfigureAwait(false);
                    }
                    else if (parts.Count > 1)
                    {
                        await ws.SendBatchAsync(parts, bridgeCts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                bridgeCts.Cancel();
            }
        }, bridgeCts.Token);

        Task downTask = Task.Run(async () =>
        {
            try
            {
                while (!bridgeCts.IsCancellationRequested)
                {
                    byte[]? data = await ws.RecvBinaryAsync(bridgeCts.Token).ConfigureAwait(false);
                    if (data == null) break;

                    Interlocked.Add(ref _bytesDown, data.Length);
                    byte[] plain = new byte[data.Length];
                    ctx.TgDec.Process(data, plain);
                    ctx.CltEnc.Process(plain, plain);

                    await io.WriteAsync(plain, bridgeCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                bridgeCts.Cancel();
            }
        }, bridgeCts.Token);

        await Task.WhenAll(upTask, downTask).ConfigureAwait(false);
        await ws.CloseAsync().ConfigureAwait(false);
    }

    private async Task<bool> TryCfWorkerFallbackAsync(IMtprotoStream io, byte[] relayInit, CryptoContext ctx, int dc, string fallbackDst, CancellationToken ct)
    {
        string wsPath = $"/apiws?dst={Uri.EscapeDataString(fallbackDst)}&dc={dc}";
        bool secure = !_cfg.NoSecure;

        foreach (string worker in _workerDomains)
        {
            try
            {
                RawWsClient ws = await RawWsClient.ConnectAsync(worker, worker, wsPath, sniHost: null, 2500, secure, ct).ConfigureAwait(false);
                await ws.SendBinaryAsync(relayInit, ct).ConfigureAwait(false);
                await BridgeWebSocketAsync(io, ws, ctx, new MsgSplitter(relayInit, 0), ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
            }
        }
        return false;
    }

    private async Task<bool> TryCfProxyFallbackAsync(IMtprotoStream io, byte[] relayInit, CryptoContext ctx, MsgSplitter splitter, int dc, CancellationToken ct)
    {
        bool secure = !_cfg.NoSecure;
        foreach (string baseDom in GetOrderedCfDomains())
        {
            string domain = $"kws{dc}.{baseDom}";
            if (_cfDomainFailUntil.TryGetValue(domain, out DateTime cooldown) && DateTime.UtcNow < cooldown)
            {
                continue;
            }

            try
            {
                RawWsClient ws = await RawWsClient.ConnectAsync(domain, domain, "/apiws", sniHost: null, 2500, secure, ct).ConfigureAwait(false);
                _preferredCfDomain = baseDom;
                await ws.SendBinaryAsync(relayInit, ct).ConfigureAwait(false);
                await BridgeWebSocketAsync(io, ws, ctx, splitter, ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                if (secure)
                {
                    try
                    {
                        RawWsClient ws80 = await RawWsClient.ConnectAsync(domain, domain, "/apiws", sniHost: null, 2500, false, ct).ConfigureAwait(false);
                        _preferredCfDomain = baseDom;
                        await ws80.SendBinaryAsync(relayInit, ct).ConfigureAwait(false);
                        await BridgeWebSocketAsync(io, ws80, ctx, splitter, ct).ConfigureAwait(false);
                        return true;
                    }
                    catch
                    {
                    }
                }
                _cfDomainFailUntil[domain] = DateTime.UtcNow.AddSeconds(60);
            }
        }
        return false;
    }

    private async Task<bool> TryTcpFallbackAsync(IMtprotoStream io, byte[] relayInit, CryptoContext ctx, string dstIp, CancellationToken ct)
    {
        try
        {
            using var remote = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(10000);
            await remote.ConnectAsync(dstIp, 443, timeoutCts.Token).ConfigureAwait(false);

            using NetworkStream remStream = remote.GetStream();
            await remStream.WriteAsync(relayInit, ct).ConfigureAwait(false);

            using var bridgeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task upTask = Task.Run(async () =>
            {
                byte[] buf = new byte[65536];
                try
                {
                    while (!bridgeCts.IsCancellationRequested)
                    {
                        int n = await io.ReadAsync(buf, bridgeCts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        Interlocked.Add(ref _bytesUp, n);
                        byte[] outBuf = new byte[n];
                        ctx.CltDec.Process(buf.AsSpan(0, n), outBuf);
                        ctx.TgEnc.Process(outBuf, outBuf);
                        await remStream.WriteAsync(outBuf, bridgeCts.Token).ConfigureAwait(false);
                    }
                }
                catch { }
                finally { bridgeCts.Cancel(); }
            }, bridgeCts.Token);

            Task downTask = Task.Run(async () =>
            {
                byte[] buf = new byte[65536];
                try
                {
                    while (!bridgeCts.IsCancellationRequested)
                    {
                        int n = await remStream.ReadAsync(buf, bridgeCts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        Interlocked.Add(ref _bytesDown, n);
                        byte[] outBuf = new byte[n];
                        ctx.TgDec.Process(buf.AsSpan(0, n), outBuf);
                        ctx.CltEnc.Process(outBuf, outBuf);
                        await io.WriteAsync(outBuf, bridgeCts.Token).ConfigureAwait(false);
                    }
                }
                catch { }
                finally { bridgeCts.Cancel(); }
            }, bridgeCts.Token);

            await Task.WhenAny(upTask, downTask).ConfigureAwait(false);
            bridgeCts.Cancel();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<RawWsClient?> ConnectDirectWsWithFrontingAsync(string targetIp, string domain, string wsPath, CancellationToken ct)
    {
        if (_tryFrontingFirst)
        {
            try
            {
                return await RawWsClient.ConnectAsync(targetIp, domain, wsPath, FrontingSni, 3000, true, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        try
        {
            RawWsClient direct = await RawWsClient.ConnectAsync(targetIp, domain, wsPath, null, 3000, true, ct).ConfigureAwait(false);
            _tryFrontingFirst = false;
            return direct;
        }
        catch (WsHandshakeException hEx) when (hEx.IsRedirect)
        {
            throw;
        }
        catch
        {
            try
            {
                RawWsClient fronted = await RawWsClient.ConnectAsync(targetIp, domain, wsPath, FrontingSni, 3000, true, ct).ConfigureAwait(false);
                _tryFrontingFirst = true;
                return fronted;
            }
            catch
            {
                throw;
            }
        }
    }

    private async Task WarmupWsPoolAsync(CancellationToken ct)
    {
        var targets = _cfg.NoDirect ? _customDcIps : MergeDcMaps(DefaultDcIps, _customDcIps);
        foreach ((int dc, string ip) in targets)
        {
            if (ct.IsCancellationRequested) break;
            _ = RefillPoolSlotAsync(dc, false, ip, ct);
        }
        await Task.CompletedTask;
    }

    private async Task RefillPoolSlotAsync(int dc, bool isMedia, string targetIp, CancellationToken ct)
    {
        string key = $"{dc}:{(isMedia ? "m" : "")}";
        var q = _wsPool.GetOrAdd(key, _ => new ConcurrentQueue<(RawWsClient, DateTime)>());
        int limit = Math.Clamp(_cfg.PoolSize, 0, 16);
        if (q.Count >= limit) return;

        string[] domains = GetWsDomains(dc);
        foreach (string dom in domains)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                RawWsClient? ws = await ConnectDirectWsWithFrontingAsync(targetIp, dom, "/apiws", ct).ConfigureAwait(false);
                if (ws != null)
                {
                    q.Enqueue((ws, DateTime.UtcNow));
                    return;
                }
            }
            catch
            {
            }
        }
    }

    private RawWsClient? TryTakeFromPool(int dc, bool isMedia)
    {
        string key = $"{dc}:{(isMedia ? "m" : "")}";
        if (!_wsPool.TryGetValue(key, out var q)) return null;

        while (q.TryDequeue(out var entry))
        {
            if ((DateTime.UtcNow - entry.Created).TotalSeconds < 110 && !entry.Ws.IsClosed)
            {
                return entry.Ws;
            }
            entry.Ws.Dispose();
        }
        return null;
    }

    private void ClearWsPool()
    {
        foreach (var q in _wsPool.Values)
        {
            while (q.TryDequeue(out var item))
            {
                item.Ws.Dispose();
            }
        }
        _wsPool.Clear();
    }

    private async Task RefreshCfProxyDomainsAsync(CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ZapretFK-TgProxy");
            string text = string.Empty;
            try
            {
                text = await client.GetStringAsync(CfDomainsRawUrl, ct).ConfigureAwait(false);
            }
            catch
            {
                byte[] jsonBytes = await client.GetByteArrayAsync(CfDomainsApiUrl, ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(jsonBytes);
                if (doc.RootElement.TryGetProperty("content", out var contentEl))
                {
                    string b64 = (contentEl.GetString() ?? string.Empty).Replace("\n", "").Replace("\r", "");
                    text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                }
            }

            List<string> decoded = text.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Select(DecodeCfDomain)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (decoded.Count >= 3)
            {
                _cfDomains = decoded;
                _preferredCfDomain = decoded[0];
            }
        }
        catch
        {
        }
    }

    private List<string> GetOrderedCfDomains()
    {
        List<string> all = [.. _cfDomains];
        string? pref = _preferredCfDomain;
        if (!string.IsNullOrEmpty(pref) && all.Remove(pref))
        {
            all.Insert(0, pref);
        }
        return all;
    }

    private static string[] GetWsDomains(int dc)
    {
        int mapped = dc == 203 ? 2 : dc;
        return DcHostnames.TryGetValue(mapped, out string[]? list)
            ? list
            : [$"kws{mapped}.web.telegram.org", $"kws{mapped}-1.web.telegram.org"];
    }

    private static List<string> DecodeDefaultCfDomains() =>
        EncodedDefaultCfDomains.Select(DecodeCfDomain).ToList();

    private static string DecodeCfDomain(string enc)
    {
        if (!enc.EndsWith(".com", StringComparison.OrdinalIgnoreCase)) return enc;
        string prefix = enc[..^4];
        int shift = prefix.Count(char.IsAsciiLetter);
        var sb = new StringBuilder(prefix.Length + 6);
        foreach (char c in prefix)
        {
            if (char.IsAsciiLetter(c))
            {
                int b = char.IsUpper(c) ? 'A' : 'a';
                sb.Append((char)((((c - b - shift) % 26 + 26) % 26) + b));
            }
            else
            {
                sb.Append(c);
            }
        }
        sb.Append(".co.uk");
        return sb.ToString();
    }

    private static string GetLinkHost(string host)
    {
        if (!string.Equals(host, "0.0.0.0", StringComparison.Ordinal)) return host;
        try
        {
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Connect(IPAddress.Parse("8.8.8.8"), 80);
            if (udp.LocalEndPoint is IPEndPoint ep && !IPAddress.Any.Equals(ep.Address))
            {
                return ep.Address.ToString();
            }
        }
        catch
        {
        }
        return "127.0.0.1";
    }

    private static Dictionary<int, string> ParseDcIpMap(string raw)
    {
        var map = new Dictionary<int, string>();
        foreach (string item in ParseDomainList(raw))
        {
            int sep = item.IndexOf(':');
            if (sep > 0 &&
                int.TryParse(item[..sep], out int dc) &&
                IPAddress.TryParse(item[(sep + 1)..], out _))
            {
                map[dc] = item[(sep + 1)..];
            }
        }
        return map;
    }

    private static Dictionary<int, string> MergeDcMaps(Dictionary<int, string> baseMap, Dictionary<int, string> overrides)
    {
        var merged = new Dictionary<int, string>(baseMap);
        foreach ((int k, string v) in overrides) merged[k] = v;
        return merged;
    }

    private static string[] ParseDomainList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // =====================================================================
    // Cryptographic Handshake & FakeTLS Helpers
    // =====================================================================
    private readonly record struct HandshakeResult(int DcId, bool IsMedia, int ProtoType, byte[] ProtoTag, byte[] PrekeyIv, byte[] MatchedSecret);

    private static HandshakeResult? TryHandshake(byte[] handshake, byte[] primarySecret, List<byte[]> candidates)
    {
        if (handshake.Length != 64) return null;

        Span<byte> prekeyIv = handshake.AsSpan(8, 48);
        byte[] keyInput = new byte[48];
        byte[] decrypted = new byte[64];

        foreach (byte[] secret in candidates.Prepend(primarySecret))
        {
            if (secret.Length != 16) continue;
            Buffer.BlockCopy(handshake, 8, keyInput, 0, 32);
            Buffer.BlockCopy(secret, 0, keyInput, 32, 16);
            byte[] decKey = SHA256.HashData(keyInput);
            byte[] decIv = handshake.AsSpan(40, 16).ToArray();

            using var aes = new Aes256Ctr(decKey, decIv);
            aes.Process(handshake, decrypted);

            ReadOnlySpan<byte> tag = decrypted.AsSpan(56, 4);
            int protoType = tag.SequenceEqual(ProtoTagAbridged) ? 1 :
                            tag.SequenceEqual(ProtoTagIntermediate) ? 2 :
                            tag.SequenceEqual(ProtoTagSecure) ? 3 : 0;
            if (protoType == 0) continue;

            short dcIdx = BinaryPrimitives.ReadInt16LittleEndian(decrypted.AsSpan(60, 2));
            return new HandshakeResult(
                Math.Abs(dcIdx),
                dcIdx < 0,
                protoType,
                tag.ToArray(),
                prekeyIv.ToArray(),
                secret);
        }

        return null;
    }

    private static byte[] GenerateRelayInit(byte[] protoTag, int dcIdx)
    {
        byte[] rnd = new byte[64];
        while (true)
        {
            RandomNumberGenerator.Fill(rnd);
            if (rnd[0] == 0xEF) continue;
            uint head = BinaryPrimitives.ReadUInt32BigEndian(rnd.AsSpan(0, 4));
            if (ReservedStarts.Contains(head)) continue;
            if (rnd[4] == 0 && rnd[5] == 0 && rnd[6] == 0 && rnd[7] == 0) continue;
            break;
        }

        byte[] encrypted = new byte[64];
        using (var enc = new Aes256Ctr(rnd[8..40], rnd[40..56]))
        {
            enc.Process(rnd, encrypted);
        }

        byte[] tailPlain = new byte[8];
        Buffer.BlockCopy(protoTag, 0, tailPlain, 0, 4);
        BinaryPrimitives.WriteInt16LittleEndian(tailPlain.AsSpan(4, 2), (short)dcIdx);
        RandomNumberGenerator.Fill(tailPlain.AsSpan(6, 2));

        for (int i = 0; i < 8; i++)
        {
            byte ks = (byte)(encrypted[56 + i] ^ rnd[56 + i]);
            rnd[56 + i] = (byte)(tailPlain[i] ^ ks);
        }
        return rnd;
    }

    private static CryptoContext BuildCryptoCtx(byte[] clientPrekeyIv, byte[] secret, byte[] relayInit)
    {
        byte[] keyInput = new byte[48];

        Buffer.BlockCopy(clientPrekeyIv, 0, keyInput, 0, 32);
        Buffer.BlockCopy(secret, 0, keyInput, 32, 16);
        byte[] cltDecKey = SHA256.HashData(keyInput);
        byte[] cltDecIv = clientPrekeyIv[32..48];

        byte[] revPrekeyIv = (byte[])clientPrekeyIv.Clone();
        Array.Reverse(revPrekeyIv);
        Buffer.BlockCopy(revPrekeyIv, 0, keyInput, 0, 32);
        Buffer.BlockCopy(secret, 0, keyInput, 32, 16);
        byte[] cltEncKey = SHA256.HashData(keyInput);
        byte[] cltEncIv = revPrekeyIv[32..48];

        var cltDec = new Aes256Ctr(cltDecKey, cltDecIv);
        var cltEnc = new Aes256Ctr(cltEncKey, cltEncIv);
        Span<byte> sink = stackalloc byte[64];
        cltDec.Process(Zero64, sink);

        byte[] relayEncKey = relayInit[8..40];
        byte[] relayEncIv = relayInit[40..56];
        byte[] revRelay = relayInit[8..56];
        Array.Reverse(revRelay);

        var tgEnc = new Aes256Ctr(relayEncKey, relayEncIv);
        var tgDec = new Aes256Ctr(revRelay[0..32], revRelay[32..48]);
        tgEnc.Process(Zero64, sink);

        return new CryptoContext(cltDec, cltEnc, tgEnc, tgDec);
    }

    private static (byte[] ClientRandom, byte[] SessionId, byte[] MatchedSecret)? VerifyClientHello(byte[] data, List<byte[]> secrets)
    {
        if (data.Length < 43 || data[0] != 22 || data[5] != 1) return null;

        byte[] clientRandom = data[11..43];
        byte[] zeroed = (byte[])data.Clone();
        Array.Clear(zeroed, 11, 32);

        foreach (byte[] s in secrets)
        {
            if (s.Length != 16) continue;
            byte[] hmac = HMACSHA256.HashData(s, zeroed);
            if (CryptographicOperations.FixedTimeEquals(hmac.AsSpan(0, 28), clientRandom.AsSpan(0, 28)))
            {
                byte[] sessionId = (data.Length >= 76 && data[43] == 32) ? data[44..76] : new byte[32];
                return (clientRandom, sessionId, s);
            }
        }
        return null;
    }

    private static byte[] BuildServerHello(byte[] secret, byte[] clientRandom, byte[] sessionId)
    {
        byte[] sh = Convert.FromHexString(
            "160303007a020000760303" +
            new string('0', 64) +
            "20" +
            new string('0', 64) +
            "130100002e00330024001d0020" +
            new string('0', 64) +
            "002b00020304");

        Buffer.BlockCopy(sessionId, 0, sh, 44, 32);
        RandomNumberGenerator.Fill(sh.AsSpan(89, 32));

        int blobLen = 1900 + RandomNumberGenerator.GetInt32(201);
        byte[] ccs = [20, 3, 3, 0, 1, 1];
        byte[] response = new byte[sh.Length + ccs.Length + 5 + blobLen];
        Buffer.BlockCopy(sh, 0, response, 0, sh.Length);
        Buffer.BlockCopy(ccs, 0, response, sh.Length, ccs.Length);
        int appPos = sh.Length + ccs.Length;
        response[appPos] = 23;
        response[appPos + 1] = 3;
        response[appPos + 2] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(appPos + 3, 2), (ushort)blobLen);
        RandomNumberGenerator.Fill(response.AsSpan(appPos + 5, blobLen));

        byte[] macInput = new byte[clientRandom.Length + response.Length];
        Buffer.BlockCopy(clientRandom, 0, macInput, 0, clientRandom.Length);
        Buffer.BlockCopy(response, 0, macInput, clientRandom.Length, response.Length);
        byte[] serverRandom = HMACSHA256.HashData(secret, macInput);
        Buffer.BlockCopy(serverRandom, 0, response, 11, 32);
        return response;
    }

    private static async Task ProxyToMaskingDomainAsync(BufferedTcpStream buffered, NetworkStream rawOut, byte[] initialData, string domain, CancellationToken ct)
    {
        try
        {
            using var upstream = new TcpClient { NoDelay = true };
            await upstream.ConnectAsync(domain, 443, ct).ConfigureAwait(false);
            using NetworkStream upStream = upstream.GetStream();
            if (initialData.Length > 0)
            {
                await upStream.WriteAsync(initialData, ct).ConfigureAwait(false);
            }

            using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task t1 = buffered.CopyRemainingToAsync(upStream, linkCts.Token);
            Task t2 = upStream.CopyToAsync(rawOut, linkCts.Token);
            await Task.WhenAny(t1, t2).ConfigureAwait(false);
            linkCts.Cancel();
        }
        catch
        {
        }
    }

    // =====================================================================
    // Nested Crypto / Framing Types
    // =====================================================================
    private sealed class Aes256Ctr : IDisposable
    {
        private readonly Aes _aes;
        private readonly ICryptoTransform _enc;
        private readonly byte[] _counter = new byte[16];
        private readonly byte[] _keystream = new byte[16];
        private int _ksOffset = 16;

        public Aes256Ctr(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
        {
            _aes = Aes.Create();
            _aes.Mode = CipherMode.ECB;
            _aes.Padding = PaddingMode.None;
            _aes.KeySize = 256;
            _aes.Key = key.ToArray();
            _enc = _aes.CreateEncryptor();
            iv.Slice(0, 16).CopyTo(_counter);
        }

        public void Process(ReadOnlySpan<byte> input, Span<byte> output)
        {
            for (int i = 0; i < input.Length; i++)
            {
                if (_ksOffset >= 16)
                {
                    _enc.TransformBlock(_counter, 0, 16, _keystream, 0);
                    _ksOffset = 0;
                    for (int c = 15; c >= 0; c--)
                    {
                        if (++_counter[c] != 0) break;
                    }
                }
                output[i] = (byte)(input[i] ^ _keystream[_ksOffset++]);
            }
        }

        public void Dispose()
        {
            _enc.Dispose();
            _aes.Dispose();
        }
    }

    private sealed class CryptoContext(Aes256Ctr cltDec, Aes256Ctr cltEnc, Aes256Ctr tgEnc, Aes256Ctr tgDec) : IDisposable
    {
        public Aes256Ctr CltDec { get; } = cltDec;
        public Aes256Ctr CltEnc { get; } = cltEnc;
        public Aes256Ctr TgEnc { get; } = tgEnc;
        public Aes256Ctr TgDec { get; } = tgDec;

        public void Dispose()
        {
            CltDec.Dispose();
            CltEnc.Dispose();
            TgEnc.Dispose();
            TgDec.Dispose();
        }
    }

    private sealed class MsgSplitter
    {
        private readonly Aes256Ctr _dec;
        private readonly int _proto;
        private byte[] _cipherBuf = [];
        private byte[] _plainBuf = [];
        private bool _disabled;

        public MsgSplitter(byte[] relayInit, int protoType)
        {
            _dec = new Aes256Ctr(relayInit[8..40], relayInit[40..56]);
            Span<byte> sink = stackalloc byte[64];
            _dec.Process(Zero64, sink);
            _proto = protoType;
        }

        public List<byte[]> Split(byte[] chunk)
        {
            if (chunk.Length == 0) return [];
            if (_disabled || _proto == 0) return [chunk];

            int oldLen = _cipherBuf.Length;
            Array.Resize(ref _cipherBuf, oldLen + chunk.Length);
            Array.Resize(ref _plainBuf, oldLen + chunk.Length);
            Buffer.BlockCopy(chunk, 0, _cipherBuf, oldLen, chunk.Length);
            _dec.Process(chunk, _plainBuf.AsSpan(oldLen, chunk.Length));

            var parts = new List<byte[]>();
            int offset = 0;
            while (offset < _cipherBuf.Length)
            {
                int avail = _cipherBuf.Length - offset;
                int? pktLen = NextPacketLen(offset, avail);
                if (pktLen == null) break;
                if (pktLen <= 0)
                {
                    parts.Add(_cipherBuf[offset..]);
                    offset = _cipherBuf.Length;
                    _disabled = true;
                    break;
                }
                parts.Add(_cipherBuf.AsSpan(offset, pktLen.Value).ToArray());
                offset += pktLen.Value;
            }

            if (offset > 0)
            {
                _cipherBuf = _cipherBuf[offset..];
                _plainBuf = _plainBuf[offset..];
            }
            return parts;
        }

        private int? NextPacketLen(int offset, int avail)
        {
            if (avail <= 0) return null;
            if (_proto == 1)
            {
                byte first = _plainBuf[offset];
                int payloadLen, hdrLen;
                if (first == 127 || first == 255)
                {
                    if (avail < 4) return null;
                    payloadLen = (_plainBuf[offset + 1] | (_plainBuf[offset + 2] << 8) | (_plainBuf[offset + 3] << 16)) * 4;
                    hdrLen = 4;
                }
                else
                {
                    payloadLen = (first & 127) * 4;
                    hdrLen = 1;
                }
                if (payloadLen <= 0) return 0;
                int total = hdrLen + payloadLen;
                return avail < total ? null : total;
            }

            if (avail < 4) return null;
            int interLen = (int)(BinaryPrimitives.ReadUInt32LittleEndian(_plainBuf.AsSpan(offset, 4)) & 0x7FFFFFFF);
            if (interLen <= 0) return 0;
            int totalInter = 4 + interLen;
            return avail < totalInter ? null : totalInter;
        }
    }

    private interface IMtprotoStream
    {
        ValueTask<int> ReadAsync(Memory<byte> dest, CancellationToken ct);
        ValueTask WriteAsync(ReadOnlyMemory<byte> src, CancellationToken ct);
    }

    private sealed class BufferedTcpStream(NetworkStream inner) : IMtprotoStream
    {
        private readonly byte[] _unread = new byte[8192];
        private int _pos;
        private int _len;

        public async Task<byte[]> PeekAsync(int n, int timeoutMs, CancellationToken ct)
        {
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(timeoutMs);
            while ((_len - _pos) < n)
            {
                if (_pos > 0)
                {
                    Buffer.BlockCopy(_unread, _pos, _unread, 0, _len - _pos);
                    _len -= _pos;
                    _pos = 0;
                }
                int got = await inner.ReadAsync(_unread.AsMemory(_len, _unread.Length - _len), tCts.Token).ConfigureAwait(false);
                if (got <= 0) break;
                _len += got;
            }
            int count = Math.Min(n, _len - _pos);
            return _unread.AsSpan(_pos, count).ToArray();
        }

        public async Task<byte[]> ReadExactlyAsync(int n, int timeoutMs, CancellationToken ct)
        {
            byte[] outBuf = new byte[n];
            int filled = 0;
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(timeoutMs);

            if (_len > _pos)
            {
                int copy = Math.Min(n, _len - _pos);
                Buffer.BlockCopy(_unread, _pos, outBuf, 0, copy);
                _pos += copy;
                filled += copy;
            }

            while (filled < n)
            {
                int got = await inner.ReadAsync(outBuf.AsMemory(filled, n - filled), tCts.Token).ConfigureAwait(false);
                if (got <= 0) throw new EndOfStreamException();
                filled += got;
            }
            return outBuf;
        }

        public async Task<string> ReadLineAsciiAsync(int timeoutMs, int maxLen, CancellationToken ct)
        {
            var bytes = new List<byte>(128);
            byte[] one = new byte[1];
            while (bytes.Count < maxLen)
            {
                byte[] got = await ReadExactlyAsync(1, timeoutMs, ct).ConfigureAwait(false);
                one[0] = got[0];
                if (one[0] == '\n') break;
                bytes.Add(one[0]);
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        public async ValueTask<int> ReadAsync(Memory<byte> dest, CancellationToken ct)
        {
            if (_len > _pos)
            {
                int copy = Math.Min(dest.Length, _len - _pos);
                _unread.AsSpan(_pos, copy).CopyTo(dest.Span);
                _pos += copy;
                return copy;
            }
            return await inner.ReadAsync(dest, ct).ConfigureAwait(false);
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> src, CancellationToken ct)
        {
            await inner.WriteAsync(src, ct).ConfigureAwait(false);
        }

        public async Task CopyRemainingToAsync(Stream dst, CancellationToken ct)
        {
            if (_len > _pos)
            {
                await dst.WriteAsync(_unread.AsMemory(_pos, _len - _pos), ct).ConfigureAwait(false);
                _pos = _len;
            }
            await inner.CopyToAsync(dst, ct).ConfigureAwait(false);
        }
    }

    private sealed class FakeTlsStream(BufferedTcpStream tcpIn, NetworkStream tcpOut) : IMtprotoStream
    {
        private byte[] _pending = [];
        private int _pendingOffset;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public async Task<byte[]> ReadExactlyDecryptedAsync(int n, int timeoutMs, CancellationToken ct)
        {
            byte[] outBuf = new byte[n];
            int filled = 0;
            while (filled < n)
            {
                int got = await ReadAsync(outBuf.AsMemory(filled, n - filled), ct).ConfigureAwait(false);
                if (got <= 0) throw new EndOfStreamException();
                filled += got;
            }
            return outBuf;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> dest, CancellationToken ct)
        {
            if (_pendingOffset < _pending.Length)
            {
                int take = Math.Min(dest.Length, _pending.Length - _pendingOffset);
                _pending.AsSpan(_pendingOffset, take).CopyTo(dest.Span);
                _pendingOffset += take;
                return take;
            }

            while (true)
            {
                byte[] hdr = await tcpIn.ReadExactlyAsync(5, 120000, ct).ConfigureAwait(false);
                byte rtype = hdr[0];
                int recLen = (hdr[3] << 8) | hdr[4];
                if (rtype == 20)
                {
                    if (recLen > 0) _ = await tcpIn.ReadExactlyAsync(recLen, 120000, ct).ConfigureAwait(false);
                    continue;
                }
                if (rtype != 23) return 0;
                if (recLen == 0) continue;

                _pending = await tcpIn.ReadExactlyAsync(recLen, 120000, ct).ConfigureAwait(false);
                _pendingOffset = 0;
                int take = Math.Min(dest.Length, _pending.Length);
                _pending.AsSpan(0, take).CopyTo(dest.Span);
                _pendingOffset = take;
                return take;
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> src, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                int offset = 0;
                while (offset < src.Length)
                {
                    int chunkLen = Math.Min(16384, src.Length - offset);
                    byte[] frame = new byte[5 + chunkLen];
                    frame[0] = 23;
                    frame[1] = 3;
                    frame[2] = 3;
                    BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(3, 2), (ushort)chunkLen);
                    src.Span.Slice(offset, chunkLen).CopyTo(frame.AsSpan(5, chunkLen));
                    await tcpOut.WriteAsync(frame, ct).ConfigureAwait(false);
                    offset += chunkLen;
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }
    }

    private sealed class WsHandshakeException(int code) : Exception($"HTTP {code}")
    {
        public int StatusCode { get; } = code;
        public bool IsRedirect => StatusCode is 301 or 302 or 303 or 307 or 308;
    }

    private sealed class RawWsClient : IDisposable
    {
        private const int MaxMessageSize = 16 * 1024 * 1024;
        private readonly TcpClient _tcp;
        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private byte[] _extra;
        private int _extraPos;
        private volatile bool _closed;

        public bool IsClosed => _closed;

        private RawWsClient(TcpClient tcp, Stream stream, byte[] extra)
        {
            _tcp = tcp;
            _stream = stream;
            _extra = extra;
        }

        public static async Task<RawWsClient> ConnectAsync(
            string hostOrIp,
            string httpHostHeader,
            string wsPath,
            string? sniHost,
            int timeoutMs,
            bool secure,
            CancellationToken ct)
        {
            var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tCts.CancelAfter(timeoutMs);

                try
                {
                    await tcp.ConnectAsync(hostOrIp, secure ? 443 : 80, tCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("WS TCP connect timed out");
                }

                Stream stream = tcp.GetStream();
                if (secure)
                {
                    bool fronting = !string.IsNullOrEmpty(sniHost);
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    var sslOpts = new SslClientAuthenticationOptions
                    {
                        TargetHost = fronting ? sniHost! : httpHostHeader,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    };
                    if (fronting)
                    {
                        sslOpts.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
                    }

                    try
                    {
                        await ssl.AuthenticateAsClientAsync(sslOpts, tCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        ssl.Dispose();
                        throw new TimeoutException("WS TLS handshake timed out");
                    }
                    stream = ssl;
                }

                byte[] keyBytes = new byte[16];
                RandomNumberGenerator.Fill(keyBytes);
                string wsKey = Convert.ToBase64String(keyBytes);
                string reqText =
                    $"GET {wsPath} HTTP/1.1\r\n" +
                    $"Host: {httpHostHeader}\r\n" +
                    $"Upgrade: websocket\r\n" +
                    $"Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Key: {wsKey}\r\n" +
                    $"Sec-WebSocket-Version: 13\r\n" +
                    $"Sec-WebSocket-Protocol: binary\r\n\r\n";

                await stream.WriteAsync(Encoding.ASCII.GetBytes(reqText), tCts.Token).ConfigureAwait(false);

                (string head, byte[] extra) = await ReadHttpHeadAsync(stream, tCts.Token).ConfigureAwait(false);
                string[] lines = head.Split(["\r\n"], StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    stream.Dispose();
                    throw new WsHandshakeException(0);
                }

                string[] parts = lines[0].Split(' ');
                int code = parts.Length >= 2 && int.TryParse(parts[1], out int parsedCode) ? parsedCode : 0;
                if (code != 101)
                {
                    stream.Dispose();
                    throw new WsHandshakeException(code);
                }

                return new RawWsClient(tcp, stream, extra);
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        }

        public async Task SendBinaryAsync(byte[] payload, CancellationToken ct)
        {
            if (_closed) throw new IOException("WS closed");
            byte[] frame = BuildMaskedFrame(0x02, payload);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task SendBatchAsync(List<byte[]> parts, CancellationToken ct)
        {
            if (_closed) throw new IOException("WS closed");
            int total = 0;
            var frames = new byte[parts.Count][];
            for (int i = 0; i < parts.Count; i++)
            {
                frames[i] = BuildMaskedFrame(0x02, parts[i]);
                total += frames[i].Length;
            }
            byte[] batch = new byte[total];
            int offset = 0;
            foreach (byte[] f in frames)
            {
                Buffer.BlockCopy(f, 0, batch, offset, f.Length);
                offset += f.Length;
            }
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(batch, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<byte[]?> RecvBinaryAsync(CancellationToken ct)
        {
            List<byte[]>? fragments = null;
            int fragLen = 0;

            while (!_closed)
            {
                byte[] hdr = await ReadExactlyAsync(2, ct).ConfigureAwait(false);
                bool fin = (hdr[0] & 0x80) != 0;
                int opcode = hdr[0] & 0x0F;
                bool masked = (hdr[1] & 0x80) != 0;
                int length = hdr[1] & 0x7F;

                if (length == 126)
                {
                    byte[] ext = await ReadExactlyAsync(2, ct).ConfigureAwait(false);
                    length = BinaryPrimitives.ReadUInt16BigEndian(ext);
                }
                else if (length == 127)
                {
                    byte[] ext = await ReadExactlyAsync(8, ct).ConfigureAwait(false);
                    ulong big = BinaryPrimitives.ReadUInt64BigEndian(ext);
                    if (big > MaxMessageSize) throw new InvalidDataException();
                    length = (int)big;
                }

                if (length > MaxMessageSize) throw new InvalidDataException();

                byte[]? maskKey = masked ? await ReadExactlyAsync(4, ct).ConfigureAwait(false) : null;
                byte[] payload = length > 0 ? await ReadExactlyAsync(length, ct).ConfigureAwait(false) : [];
                if (maskKey != null)
                {
                    for (int i = 0; i < payload.Length; i++) payload[i] ^= maskKey[i & 3];
                }

                if (opcode == 0x08) // CLOSE
                {
                    _closed = true;
                    try
                    {
                        await _writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            await _stream.WriteAsync(BuildMaskedFrame(0x08, payload.Length >= 2 ? payload[..2] : [])).ConfigureAwait(false);
                        }
                        finally { _writeLock.Release(); }
                    }
                    catch { }
                    return null;
                }

                if (opcode == 0x09) // PING
                {
                    try
                    {
                        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            await _stream.WriteAsync(BuildMaskedFrame(0x0A, payload), ct).ConfigureAwait(false);
                        }
                        finally { _writeLock.Release(); }
                    }
                    catch { }
                    continue;
                }

                if (opcode == 0x0A) continue; // PONG

                if (opcode is 0x00 or 0x01 or 0x02)
                {
                    if (fin && fragments == null) return payload;

                    fragments ??= [];
                    fragments.Add(payload);
                    fragLen += payload.Length;
                    if (fragLen > MaxMessageSize) throw new InvalidDataException();
                    if (!fin) continue;

                    byte[] msg = new byte[fragLen];
                    int offset = 0;
                    foreach (byte[] f in fragments)
                    {
                        Buffer.BlockCopy(f, 0, msg, offset, f.Length);
                        offset += f.Length;
                    }
                    return msg;
                }
            }
            return null;
        }

        public async Task CloseAsync()
        {
            if (_closed) return;
            _closed = true;
            try
            {
                await _stream.WriteAsync(BuildMaskedFrame(0x08, [])).ConfigureAwait(false);
            }
            catch { }
            Dispose();
        }

        public void Dispose()
        {
            _closed = true;
            try { _stream.Dispose(); } catch { }
            try { _tcp.Dispose(); } catch { }
        }

        private async Task<byte[]> ReadExactlyAsync(int n, CancellationToken ct)
        {
            byte[] outBuf = new byte[n];
            int filled = 0;

            if (_extraPos < _extra.Length)
            {
                int copy = Math.Min(n, _extra.Length - _extraPos);
                Buffer.BlockCopy(_extra, _extraPos, outBuf, 0, copy);
                _extraPos += copy;
                filled += copy;
                if (_extraPos >= _extra.Length)
                {
                    _extra = [];
                    _extraPos = 0;
                }
            }

            while (filled < n)
            {
                int got = await _stream.ReadAsync(outBuf.AsMemory(filled, n - filled), ct).ConfigureAwait(false);
                if (got <= 0) throw new EndOfStreamException();
                filled += got;
            }
            return outBuf;
        }

        private static async Task<(string Head, byte[] Extra)> ReadHttpHeadAsync(Stream stream, CancellationToken ct)
        {
            byte[] buf = new byte[8192];
            int len = 0;
            while (len < 65536)
            {
                if (len == buf.Length) Array.Resize(ref buf, buf.Length * 2);
                int got = await stream.ReadAsync(buf.AsMemory(len, buf.Length - len), ct).ConfigureAwait(false);
                if (got <= 0) throw new EndOfStreamException();
                len += got;

                if (TryExtractHttpHead(buf, len, out string head, out byte[] extra))
                {
                    return (head, extra);
                }
            }
            throw new InvalidDataException("WS HTTP header too large");
        }

        private static bool TryExtractHttpHead(byte[] buf, int len, out string head, out byte[] extra)
        {
            ReadOnlySpan<byte> span = buf.AsSpan(0, len);
            int idx = span.IndexOf("\r\n\r\n"u8);
            int skip = 4;
            if (idx < 0)
            {
                idx = span.IndexOf("\n\n"u8);
                skip = 2;
            }
            if (idx >= 0)
            {
                head = Encoding.UTF8.GetString(span[..idx]);
                extra = span[(idx + skip)..].ToArray();
                return true;
            }
            head = string.Empty;
            extra = [];
            return false;
        }

        private static byte[] BuildMaskedFrame(byte opcode, byte[] data)
        {
            int len = data.Length;
            int hdrLen = len < 126 ? 2 : (len < 65536 ? 4 : 10);
            byte[] frame = new byte[hdrLen + 4 + len];
            frame[0] = (byte)(0x80 | opcode);

            if (len < 126)
            {
                frame[1] = (byte)(0x80 | len);
            }
            else if (len < 65536)
            {
                frame[1] = 0x80 | 126;
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)len);
            }
            else
            {
                frame[1] = 0x80 | 127;
                BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2, 8), (ulong)len);
            }

            Span<byte> mask = frame.AsSpan(hdrLen, 4);
            RandomNumberGenerator.Fill(mask);
            for (int i = 0; i < len; i++)
            {
                frame[hdrLen + 4 + i] = (byte)(data[i] ^ mask[i & 3]);
            }
            return frame;
        }
    }
}
