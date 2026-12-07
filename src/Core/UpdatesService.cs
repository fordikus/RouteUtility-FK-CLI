using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretFK.Cli.Core;

public readonly record struct UpdateCheckOutcome(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string StatusText,
    string? ReleaseUrl,
    string? AssetDownloadUrl = null,
    bool AssetIsZip = false);

/// <summary>
/// GitHub release checker & auto-updater for Flowseal strategies/lists,
/// winws/WinDivert core (bol-van/zapret), and Zapret FK CLI self-updates (fordikus130/Zapret-FK).
/// </summary>
public static class UpdatesService
{
    public const string CurrentAppVersion = "v1.5.0";
    public const string DefaultFlowsealVersion = "v2.0.0";
    public const string DefaultCoreVersion = "v72.13";
    public const string DefaultCore2Version = "v1.0.8";
    public const string DefaultTgProxyVersion = "v1.12.0";
    public const string AppRepo = "fordikus/RouteUtility-FK-CLI";
    private const string FlowsealRepo = "Flowseal/zapret-discord-youtube";
    private const string CoreRepo = "bol-van/zapret";
    private const string Core2Repo = "bol-van/zapret2";
    private const string TgProxyRepo = "Flowseal/tg-ws-proxy";

    private static readonly string[] FlowsealBatFiles =
    [
        "general.bat",
        "general (ALT).bat", "general (ALT2).bat", "general (ALT3).bat", "general (ALT4).bat",
        "general (ALT5).bat", "general (ALT6).bat", "general (ALT7).bat", "general (ALT8).bat",
        "general (ALT9).bat", "general (ALT10).bat", "general (ALT11).bat", "general (ALT12).bat",
        "general (ALT13).bat", "general (EXP).bat",
        "general (FAKE TLS AUTO).bat", "general (FAKE TLS AUTO ALT).bat",
        "general (FAKE TLS AUTO ALT2).bat", "general (FAKE TLS AUTO ALT3).bat",
        "general (SIMPLE FAKE).bat", "general (SIMPLE FAKE ALT).bat", "general (SIMPLE FAKE ALT2).bat"
    ];

    private static readonly HttpClient GitHubClient = CreateClient(useProxy: true);
    private static readonly HttpClient DirectGitHubClient = CreateClient(useProxy: false);

    private static HttpClient CreateClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ZapretFK-CLI/1.5.0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github.v3+json");
        return client;
    }

    public static async Task<UpdateCheckOutcome> CheckFlowsealAsync(string? installedVersion, CancellationToken ct = default)
    {
        string current = NormalizeVersionTag(installedVersion, DefaultFlowsealVersion);
        ReleaseMeta res = await FetchLatestReleaseAsync(FlowsealRepo, preferCliZip: false, ct).ConfigureAwait(false);
        if (!res.Ok || string.IsNullOrEmpty(res.Tag))
        {
            string errMsg = res.HttpStatus > 0
                ? $"Не удалось проверить {FlowsealRepo} (HTTP {res.HttpStatus})"
                : $"Не удалось проверить {FlowsealRepo} (проверьте сеть)";
            return new UpdateCheckOutcome(false, false, current, current, errMsg, res.ReleaseUrl);
        }

        bool newer = IsRemoteNewer(res.Tag, current);
        string text = newer
            ? $"Доступно обновление {res.Tag} (текущая {current})"
            : $"Установлена последняя версия ({res.Tag})";
        return new UpdateCheckOutcome(true, newer, current, res.Tag, text, res.ReleaseUrl);
    }

    public static async Task<UpdateCheckOutcome> CheckCoreAsync(
        string? installedCoreVersion,
        bool useV2Engine = false,
        CancellationToken ct = default)
    {
        string repo = useV2Engine ? Core2Repo : CoreRepo;
        string defVer = useV2Engine ? DefaultCore2Version : DefaultCoreVersion;
        string current = NormalizeVersionTag(installedCoreVersion, defVer);
        ReleaseMeta res = await FetchLatestReleaseAsync(repo, preferCliZip: false, ct).ConfigureAwait(false);
        if (!res.Ok || string.IsNullOrEmpty(res.Tag))
        {
            string errMsg = res.HttpStatus > 0
                ? $"Не удалось проверить {repo} (HTTP {res.HttpStatus})"
                : $"Не удалось проверить {repo}";
            return new UpdateCheckOutcome(false, false, current, current, errMsg, res.ReleaseUrl);
        }

        bool newer = IsRemoteNewer(res.Tag, current);
        string text = newer
            ? $"Доступно обновление ядра {res.Tag} (текущая {current})"
            : $"Установлена последняя версия ({res.Tag})";
        return new UpdateCheckOutcome(true, newer, current, res.Tag, text, res.ReleaseUrl, res.AssetUrl, res.AssetIsZip);
    }

    public static async Task<UpdateCheckOutcome> CheckTgProxyAsync(string? installedVersion, CancellationToken ct = default)
    {
        string current = NormalizeVersionTag(installedVersion, DefaultTgProxyVersion);
        ReleaseMeta res = await FetchLatestReleaseAsync(TgProxyRepo, preferCliZip: false, ct).ConfigureAwait(false);
        if (!res.Ok || string.IsNullOrEmpty(res.Tag))
        {
            string errMsg = res.HttpStatus > 0
                ? $"Не удалось проверить {TgProxyRepo} (HTTP {res.HttpStatus})"
                : $"Не удалось проверить {TgProxyRepo}";
            return new UpdateCheckOutcome(false, false, current, current, errMsg, res.ReleaseUrl);
        }

        bool newer = IsRemoteNewer(res.Tag, current);
        string text = newer
            ? $"Доступно обновление протокола {res.Tag} (текущая {current})"
            : $"Установлена последняя версия ({res.Tag})";
        return new UpdateCheckOutcome(true, newer, current, res.Tag, text, res.ReleaseUrl);
    }

    public static async Task<UpdateCheckOutcome> CheckAppUpdateAsync(CancellationToken ct = default)
    {
        ReleaseMeta res = await FetchLatestReleaseAsync(AppRepo, preferCliZip: true, ct).ConfigureAwait(false);
        if (!res.Ok || string.IsNullOrEmpty(res.Tag))
        {
            string msg = res.HttpStatus == 404
                ? $"Релизы в {AppRepo} не опубликованы (HTTP 404)"
                : (res.HttpStatus > 0
                    ? $"Ошибка проверки {AppRepo} (HTTP {res.HttpStatus})"
                    : $"Не удалось связаться с {AppRepo}");
            return new UpdateCheckOutcome(false, false, CurrentAppVersion, CurrentAppVersion, msg, res.ReleaseUrl);
        }

        bool newer = IsRemoteNewer(res.Tag, CurrentAppVersion);
        string text = newer
            ? $"Доступна новая версия Zapret FK {res.Tag}"
            : $"Установлена последняя версия ({res.Tag})";
        return new UpdateCheckOutcome(true, newer, CurrentAppVersion, res.Tag, text, res.ReleaseUrl, res.AssetUrl, res.AssetIsZip);
    }

    public static async Task<(bool Success, string? NewVersion, string Message)> UpdateFlowsealAsync(
        ZapretEngine engine,
        Action<string, LogLevel>? log = null,
        CancellationToken ct = default)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"zfk_flowseal_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        try
        {
            CliPaths.EnsureRuntimeEnvironment(log);

            ReleaseMeta latest = await FetchLatestReleaseAsync(FlowsealRepo, preferCliZip: false, ct).ConfigureAwait(false);
            string latestTag = NormalizeVersionTag(latest.Tag, DefaultFlowsealVersion);

            string? zipUrl = !string.IsNullOrWhiteSpace(latest.AssetUrl) && latest.AssetIsZip
                ? latest.AssetUrl
                : $"https://github.com/{FlowsealRepo}/archive/refs/heads/main.zip";

            byte[] zipBytes = await DownloadBytesFollowingRedirectsAsync(zipUrl, ct).ConfigureAwait(false);
            if (zipBytes.Length < 4096 && !zipUrl.Contains("/archive/", StringComparison.OrdinalIgnoreCase))
            {
                zipBytes = await DownloadBytesFollowingRedirectsAsync(
                    $"https://github.com/{FlowsealRepo}/archive/refs/heads/main.zip", ct).ConfigureAwait(false);
            }

            var strategies = new Dictionary<string, string>(StringComparer.Ordinal);
            string? sourceRoot = null;

            if (zipBytes.Length >= 4096)
            {
                Directory.CreateDirectory(tempDir);
                string zipPath = Path.Combine(tempDir, "flowseal.zip");
                await File.WriteAllBytesAsync(zipPath, zipBytes, ct).ConfigureAwait(false);

                string extractDir = Path.Combine(tempDir, "ext");
                ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
                sourceRoot = UnwrapSingleRootDir(extractDir);

                foreach (string batPath in Directory.GetFiles(sourceRoot, "general*.bat", SearchOption.TopDirectoryOnly))
                {
                    string body = await File.ReadAllTextAsync(batPath, ct).ConfigureAwait(false);
                    string? parsedArgs = ExtractWinwsArgsFromBat(body);
                    if (!string.IsNullOrWhiteSpace(parsedArgs))
                    {
                        string presetName = Path.GetFileNameWithoutExtension(batPath);
                        strategies[presetName] = parsedArgs;
                    }
                }
            }

            if (strategies.Count == 0)
            {
                // Fallback to direct raw downloads if archive failed
                List<string> batList = await DiscoverFlowsealBatFilesAsync(ct).ConfigureAwait(false);
                foreach (string batName in batList)
                {
                    string url = $"https://raw.githubusercontent.com/{FlowsealRepo}/main/{Uri.EscapeDataString(batName)}";
                    try
                    {
                        using HttpResponseMessage res = await GitHubClient.GetAsync(url, ct).ConfigureAwait(false);
                        if (!res.IsSuccessStatusCode) continue;

                        string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        string? parsedArgs = ExtractWinwsArgsFromBat(body);
                        if (!string.IsNullOrWhiteSpace(parsedArgs))
                        {
                            strategies[Path.GetFileNameWithoutExtension(batName)] = parsedArgs;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (strategies.Count == 0)
            {
                const string errMsg = "Не удалось загрузить пакет стратегий Flowseal с GitHub.";
                log?.Invoke(errMsg, LogLevel.Warning);
                return (false, null, errMsg);
            }

            using (var ms = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach ((string key, string val) in strategies)
                    {
                        writer.WriteString(key, val);
                    }
                    writer.WriteEndObject();
                }

                Directory.CreateDirectory(CliPaths.DataDir);
                File.WriteAllBytes(CliPaths.StrategiesJsonPath, ms.ToArray());
                engine.InvalidateStrategiesCache();
            }

            int listsAdded = 0;
            bool binariesReplaced = false;

            if (!string.IsNullOrEmpty(sourceRoot))
            {
                // 1. Sync lua/ scripts (for Flowseal 2.x / winws2.exe)
                string srcLua = Path.Combine(sourceRoot, "lua");
                if (Directory.Exists(srcLua))
                {
                    Directory.CreateDirectory(CliPaths.LuaDir);
                    foreach (string luaFile in Directory.GetFiles(srcLua, "*.lua", SearchOption.TopDirectoryOnly))
                    {
                        string dstLua = Path.Combine(CliPaths.LuaDir, Path.GetFileName(luaFile));
                        File.Copy(luaFile, dstLua, overwrite: true);
                    }
                }

                // 2. Sync bin/ assets (winws2.exe, winws.exe, WinDivert, fake .bin blobs)
                string srcBin = Path.Combine(sourceRoot, "bin");
                if (Directory.Exists(srcBin))
                {
                    Directory.CreateDirectory(CliPaths.BinDir);
                    var pending = new List<(string Src, string Dst, bool LocksDriver)>();
                    foreach (string f in Directory.GetFiles(srcBin, "*", SearchOption.TopDirectoryOnly))
                    {
                        string name = Path.GetFileName(f);
                        string dst = Path.Combine(CliPaths.BinDir, name);
                        byte[] srcBytes = await File.ReadAllBytesAsync(f, ct).ConfigureAwait(false);
                        if (File.Exists(dst))
                        {
                            try
                            {
                                byte[] dstBytes = await File.ReadAllBytesAsync(dst, ct).ConfigureAwait(false);
                                if (dstBytes.AsSpan().SequenceEqual(srcBytes)) continue;
                            }
                            catch { }
                        }
                        bool locks = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                     name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                                     name.EndsWith(".sys", StringComparison.OrdinalIgnoreCase);
                        pending.Add((f, dst, locks));
                    }

                    if (pending.Count > 0)
                    {
                        bool needsStop = pending.Any(p => p.LocksDriver);
                        ZapretStatus before = await engine.GetStatusAsync().ConfigureAwait(false);
                        if (needsStop && (before.ServiceRunning || before.WinwsRunning || before.WinDivertLoaded))
                        {
                            await engine.StopAsync(removeService: false).ConfigureAwait(false);
                            await WaitForWinDivertStoppedAsync(ct).ConfigureAwait(false);
                        }

                        foreach ((string srcF, string dstF, _) in pending)
                        {
                            try
                            {
                                File.Copy(srcF, dstF, overwrite: true);
                                binariesReplaced = true;
                            }
                            catch
                            {
                            }
                        }
                    }
                }

                // 3. Sync domain/exclude lists additively without overwriting user edits
                string srcLists = Path.Combine(sourceRoot, "lists");
                if (Directory.Exists(srcLists))
                {
                    foreach (string listName in new[] { "list-general.txt", "list-google.txt", "list-exclude.txt", "ipset-exclude.txt" })
                    {
                        string srcListFile = Path.Combine(srcLists, listName);
                        if (File.Exists(srcListFile))
                        {
                            string content = await File.ReadAllTextAsync(srcListFile, ct).ConfigureAwait(false);
                            listsAdded += CliPaths.MergeMissingLinesIntoFile(Path.Combine(CliPaths.ListsDir, listName), content);
                        }
                    }

                    string? srcIpsetBackup = File.Exists(Path.Combine(srcLists, "ipset-all.txt.backup"))
                        ? Path.Combine(srcLists, "ipset-all.txt.backup")
                        : (File.Exists(Path.Combine(sourceRoot, ".service", "ipset-service.txt"))
                            ? Path.Combine(sourceRoot, ".service", "ipset-service.txt")
                            : null);
                    if (srcIpsetBackup != null)
                    {
                        byte[] ipsetBytes = await File.ReadAllBytesAsync(srcIpsetBackup, ct).ConfigureAwait(false);
                        if (ipsetBytes.Length > 1024)
                        {
                            string backupPath = Path.Combine(CliPaths.ListsDir, "ipset-all.txt.backup");
                            string activeIpset = Path.Combine(CliPaths.ListsDir, "ipset-all.txt");
                            File.WriteAllBytes(backupPath, ipsetBytes);
                            if (File.Exists(activeIpset))
                            {
                                string cur = File.ReadAllText(activeIpset, Encoding.UTF8).Trim();
                                if (!string.IsNullOrEmpty(cur) && !string.Equals(cur, "203.0.113.113/32", StringComparison.Ordinal))
                                {
                                    File.WriteAllBytes(activeIpset, ipsetBytes);
                                }
                            }
                        }
                    }
                }
            }

            string engineTag = engine.IsCurrentEngineV2() ? "winws2/Lua" : "winws";
            string listsNote = listsAdded > 0 ? $", +{listsAdded} записей в списки" : string.Empty;
            string binNote = binariesReplaced ? ", компоненты обновлены" : string.Empty;
            string msg = $"Основной Zapret обновлён до {latestTag} ({engineTag}{listsNote}{binNote})";
            log?.Invoke(msg, LogLevel.Success);
            return (true, latestTag, msg);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Ошибка обновления Flowseal: {ex.Message}", LogLevel.Error);
            return (false, null, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static async Task<(bool Success, string? NewVersion, string Message)> UpdateCoreAsync(
        ZapretEngine engine,
        CliConfig cfg,
        Action<string, LogLevel>? log = null,
        CancellationToken ct = default)
    {
        if (!ProcessHelper.IsAdministrator())
        {
            return (false, null, "Для обновления ядра WinDivert/winws нужны права Администратора.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"zfk_core_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        try
        {
            bool useV2 = engine.IsCurrentEngineV2();
            string repo = useV2 ? Core2Repo : CoreRepo;
            string exeName = useV2 ? "winws2.exe" : "winws.exe";
            string fallbackVer = useV2 ? cfg.InstalledCore2Version : cfg.InstalledCoreVersion;

            ReleaseMeta rel = await FetchLatestReleaseAsync(repo, preferCliZip: false, ct).ConfigureAwait(false);
            string targetVersion = NormalizeVersionTag(rel.Tag, fallbackVer);

            string[] coreFiles = [exeName, "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll"];
            var downloaded = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            // 1. Prefer official release .zip archive (extract windows-x86_64 binaries)
            if (!string.IsNullOrWhiteSpace(rel.AssetUrl) && rel.AssetIsZip)
            {
                byte[] zipBytes = await DownloadBytesFollowingRedirectsAsync(rel.AssetUrl, ct).ConfigureAwait(false);
                if (zipBytes.Length > 1024)
                {
                    Directory.CreateDirectory(tempDir);
                    string zipPath = Path.Combine(tempDir, "core.zip");
                    await File.WriteAllBytesAsync(zipPath, zipBytes, ct).ConfigureAwait(false);

                    string extractDir = Path.Combine(tempDir, "ext");
                    ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

                    string[] foundWinws = Directory.GetFiles(extractDir, exeName, SearchOption.AllDirectories)
                        .Where(p => p.Contains("x86_64", StringComparison.OrdinalIgnoreCase) ||
                                    p.Contains("win64", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (foundWinws.Length == 0)
                    {
                        foundWinws = Directory.GetFiles(extractDir, exeName, SearchOption.AllDirectories)
                            .Where(p => !p.Contains("x86" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                                        !p.Contains("win32", StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                    }

                    if (foundWinws.Length > 0)
                    {
                        string binSourceDir = Path.GetDirectoryName(foundWinws[0])!;
                        foreach (string fname in coreFiles)
                        {
                            string candidate = Path.Combine(binSourceDir, fname);
                            if (File.Exists(candidate))
                            {
                                downloaded[fname] = await File.ReadAllBytesAsync(candidate, ct).ConfigureAwait(false);
                            }
                        }
                    }
                }
            }

            // 2. Fallback to bol-van/zapret-win-bundle zapret-winws raw binaries (v1)
            if (!useV2 && !downloaded.ContainsKey(exeName))
            {
                foreach (string fname in coreFiles)
                {
                    string rawUrl = $"https://raw.githubusercontent.com/bol-van/zapret-win-bundle/master/zapret-winws/{fname}";
                    byte[] bytes = await DownloadBytesFollowingRedirectsAsync(rawUrl, ct).ConfigureAwait(false);
                    if (bytes.Length > 0)
                    {
                        downloaded[fname] = bytes;
                    }
                }
            }

            if (!downloaded.ContainsKey(exeName) || downloaded[exeName].Length < 10_000)
            {
                return (false, null, $"Не удалось скачать файлы ядра {exeName} с GitHub.");
            }

            ZapretStatus before = await engine.GetStatusAsync().ConfigureAwait(false);
            bool wasRunning = before.ServiceRunning || before.WinwsRunning;
            if (wasRunning || before.WinDivertLoaded)
            {
                await engine.StopAsync(removeService: false).ConfigureAwait(false);
                await WaitForWinDivertStoppedAsync(ct).ConfigureAwait(false);
            }

            Directory.CreateDirectory(CliPaths.BinDir);
            foreach ((string fname, byte[] data) in downloaded)
            {
                string dst = Path.Combine(CliPaths.BinDir, fname);
                if (File.Exists(dst))
                {
                    try
                    {
                        byte[] existing = await File.ReadAllBytesAsync(dst, ct).ConfigureAwait(false);
                        if (existing.AsSpan().SequenceEqual(data))
                        {
                            continue;
                        }
                    }
                    catch
                    {
                    }
                }
                await File.WriteAllBytesAsync(dst, data, ct).ConfigureAwait(false);
            }

            if (useV2)
            {
                cfg.InstalledCore2Version = targetVersion;
            }
            else
            {
                cfg.InstalledCoreVersion = targetVersion;
            }
            cfg.Save();

            if (wasRunning)
            {
                await engine.StartAsync(cfg, asService: true).ConfigureAwait(false);
            }

            string msg = useV2
                ? $"Ядро Zapret 2 (winws2 / WinDivert) обновлено до {targetVersion}"
                : $"Ядро Zapret (winws / WinDivert) обновлено до {targetVersion}";
            log?.Invoke(msg, LogLevel.Success);
            return (true, targetVersion, msg);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Ошибка обновления ядра: {ex.Message}", LogLevel.Error);
            return (false, null, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static async Task<(bool Success, string Message)> DownloadAndScheduleAppUpdateAsync(
        UpdateCheckOutcome outcome,
        ZapretEngine engine,
        Action<string, LogLevel>? log = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outcome.AssetDownloadUrl))
        {
            return (false, "В релизе GitHub не найден файл обновления (.zip / .exe).");
        }

        string workDir = Path.Combine(Path.GetTempPath(), $"zfk_app_update_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        try
        {
            byte[] payload = await DownloadBytesFollowingRedirectsAsync(outcome.AssetDownloadUrl, ct).ConfigureAwait(false);
            if (payload.Length < 4096)
            {
                return (false, "Скачанный файл обновления повреждён или пуст.");
            }

            Directory.CreateDirectory(workDir);
            string stageDir = Path.Combine(workDir, "stage");
            Directory.CreateDirectory(stageDir);

            if (outcome.AssetIsZip)
            {
                string zipPath = Path.Combine(workDir, "release.zip");
                await File.WriteAllBytesAsync(zipPath, payload, ct).ConfigureAwait(false);
                ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);

                // If archive contains a single wrapper directory (e.g. ZapretFK-CLI/), descend into it
                string[] topDirs = Directory.GetDirectories(stageDir);
                string[] topFiles = Directory.GetFiles(stageDir);
                if (topFiles.Length == 0 && topDirs.Length == 1)
                {
                    stageDir = topDirs[0];
                }
            }
            else
            {
                // Direct standalone .exe release asset
                string exeTarget = Path.Combine(stageDir, "app", "ZapretFK.Cli.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(exeTarget)!);
                await File.WriteAllBytesAsync(exeTarget, payload, ct).ConfigureAwait(false);
            }

            ZapretStatus before = await engine.GetStatusAsync().ConfigureAwait(false);
            bool wasRunning = before.ServiceRunning || before.WinwsRunning;
            bool stopsDriver = Directory.Exists(Path.Combine(stageDir, "bin")) || before.WinwsRunning;
            if (stopsDriver)
            {
                await engine.StopAsync(removeService: false).ConfigureAwait(false);
            }

            var tgMgr = new TgProxyManager();
            TgProxyServiceStatus tgBefore = await tgMgr.GetStatusAsync(CliConfig.Load(), ct).ConfigureAwait(false);
            if (tgBefore.ServiceRunning)
            {
                await tgMgr.StopAsync(disableAutostart: false, ct).ConfigureAwait(false);
            }

            string targetRoot = CliPaths.RootDir.TrimEnd('\\');
            int currentPid = Process.GetCurrentProcess().Id;
            string scriptPath = Path.Combine(Path.GetTempPath(), $"zfk_selfupdate_{currentPid}.cmd");
            string launcherPath = File.Exists(Path.Combine(targetRoot, "ZapretFK.bat"))
                ? Path.Combine(targetRoot, "ZapretFK.bat")
                : Path.Combine(targetRoot, "app", "ZapretFK.Cli.exe");
            string cliExePath = Path.Combine(targetRoot, "app", "ZapretFK.Cli.exe");

            var cmdSb = new StringBuilder();
            cmdSb.AppendLine("@echo off");
            cmdSb.AppendLine("chcp 65001 >nul");
            cmdSb.AppendLine("set /a tries=0");
            cmdSb.AppendLine(":wait_exit");
            cmdSb.AppendLine($"tasklist /NH /FI \"PID eq {currentPid}\" 2>nul | find \"{currentPid}\" >nul");
            cmdSb.AppendLine("if %errorlevel%==0 (");
            cmdSb.AppendLine("  set /a tries+=1");
            cmdSb.AppendLine("  if %tries% LSS 15 (timeout /t 1 /nobreak >nul & goto wait_exit)");
            cmdSb.AppendLine(")");
            cmdSb.AppendLine("sc stop WinDivert >nul 2>&1");
            cmdSb.AppendLine($"sc stop {TgProxyManager.ServiceName} >nul 2>&1");
            cmdSb.AppendLine($"robocopy \"{stageDir}\" \"{targetRoot}\" /E /R:5 /W:1 /XF zfk-cli-config.json list-general-user.txt list-exclude-user.txt ipset-exclude-user.txt >nul");
            if (wasRunning)
            {
                cmdSb.AppendLine($"if exist \"{cliExePath}\" \"{cliExePath}\" --start >nul 2>&1");
            }
            if (tgBefore.ServiceRunning)
            {
                cmdSb.AppendLine($"if exist \"{cliExePath}\" \"{cliExePath}\" --tg-start >nul 2>&1");
            }
            cmdSb.AppendLine($"start \"Zapret FK CLI\" \"{launcherPath}\"");
            cmdSb.AppendLine($"rmdir /s /q \"{workDir}\" >nul 2>&1");
            cmdSb.AppendLine("del \"%~f0\" >nul 2>&1");

            await File.WriteAllTextAsync(scriptPath, cmdSb.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{scriptPath}\"",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            log?.Invoke($"Запущено обновление приложения до {outcome.LatestVersion}", LogLevel.Success);
            return (true, $"Обновление {outcome.LatestVersion} загружено — перезапуск приложения...");
        }
        catch (Exception ex)
        {
            log?.Invoke($"Ошибка самообновления: {ex.Message}", LogLevel.Error);
            return (false, $"Ошибка самообновления: {ex.Message}");
        }
    }

    private readonly record struct ReleaseMeta(
        bool Ok,
        int HttpStatus,
        string? Tag,
        string ReleaseUrl,
        string? AssetUrl,
        bool AssetIsZip);

    private static async Task<ReleaseMeta> FetchLatestReleaseAsync(string repo, bool preferCliZip, CancellationToken ct)
    {
        ReleaseMeta first = await FetchLatestReleaseWithClientAsync(GitHubClient, repo, preferCliZip, ct).ConfigureAwait(false);
        if (first.Ok || first.HttpStatus == 404)
        {
            return first;
        }

        ReleaseMeta direct = await FetchLatestReleaseWithClientAsync(DirectGitHubClient, repo, preferCliZip, ct).ConfigureAwait(false);
        return direct.Ok || direct.HttpStatus > 0 ? direct : first;
    }

    private static async Task<ReleaseMeta> FetchLatestReleaseWithClientAsync(
        HttpClient client,
        string repo,
        bool preferCliZip,
        CancellationToken ct)
    {
        string releasesUrl = $"https://github.com/{repo}/releases";
        int lastStatus = 0;

        try
        {
            using HttpResponseMessage apiRes = await client
                .GetAsync($"https://api.github.com/repos/{repo}/releases/latest", ct)
                .ConfigureAwait(false);
            lastStatus = (int)apiRes.StatusCode;
            if (apiRes.IsSuccessStatusCode)
            {
                byte[] bytes = await apiRes.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(bytes);
                JsonElement root = doc.RootElement;
                string? tag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? tagEl.GetString() : null;
                string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl) && !string.IsNullOrWhiteSpace(urlEl.GetString())
                    ? urlEl.GetString()!
                    : releasesUrl;

                (string? assetUrl, bool isZip) = PickReleaseAsset(root, repo, preferCliZip);
                return new ReleaseMeta(true, lastStatus, tag, htmlUrl, assetUrl, isZip);
            }
        }
        catch
        {
        }

        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, $"https://github.com/{repo}/releases/latest");
            using HttpResponseMessage headRes = await client.SendAsync(headReq, ct).ConfigureAwait(false);
            if ((int)headRes.StatusCode is >= 300 and < 400 && headRes.Headers.Location != null)
            {
                string loc = headRes.Headers.Location.ToString();
                Match m = Regex.Match(loc, @"/releases/tag/([^/?#]+)");
                if (m.Success)
                {
                    string tag = m.Groups[1].Value;
                    (string? assetUrl, bool isZip) = await FetchAssetFromExpandedHtmlAsync(client, repo, tag, preferCliZip, ct).ConfigureAwait(false);
                    return new ReleaseMeta(true, 200, tag, $"{releasesUrl}/tag/{Uri.EscapeDataString(tag)}", assetUrl, isZip);
                }

                // GitHub redirects /releases/latest -> /releases when repository has zero published releases.
                if (loc.TrimEnd('/').EndsWith("/releases", StringComparison.OrdinalIgnoreCase))
                {
                    lastStatus = 404;
                    return new ReleaseMeta(false, 404, null, releasesUrl, null, false);
                }
            }
            else if (lastStatus == 0 || (int)headRes.StatusCode == 404)
            {
                lastStatus = (int)headRes.StatusCode;
            }
        }
        catch
        {
        }

        try
        {
            using HttpResponseMessage tagsRes = await client
                .GetAsync($"https://api.github.com/repos/{repo}/tags?per_page=1", ct)
                .ConfigureAwait(false);
            if (tagsRes.IsSuccessStatusCode)
            {
                byte[] bytes = await tagsRes.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    JsonElement first = doc.RootElement[0];
                    if (first.TryGetProperty("name", out JsonElement nameEl))
                    {
                        return new ReleaseMeta(true, (int)tagsRes.StatusCode, nameEl.GetString(), $"https://github.com/{repo}/tags", null, false);
                    }
                }
            }
            else if (lastStatus == 0)
            {
                lastStatus = (int)tagsRes.StatusCode;
            }
        }
        catch
        {
        }

        return new ReleaseMeta(false, lastStatus, null, releasesUrl, null, false);
    }

    private static (string? Url, bool IsZip) PickReleaseAsset(JsonElement releaseRoot, string repo, bool preferCliZip)
    {
        if (!releaseRoot.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return (null, false);
        }

        var items = new List<(string Name, string Url)>();
        foreach (JsonElement a in assets.EnumerateArray())
        {
            string? name = a.TryGetProperty("name", out JsonElement np) ? np.GetString() : null;
            string? dl = a.TryGetProperty("browser_download_url", out JsonElement dp) ? dp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dl))
            {
                items.Add((name, dl));
            }
        }

        return SelectBestAsset(items, repo, preferCliZip);
    }

    private static async Task<(string? Url, bool IsZip)> FetchAssetFromExpandedHtmlAsync(
        HttpClient client,
        string repo,
        string tag,
        bool preferCliZip,
        CancellationToken ct)
    {
        try
        {
            string url = $"https://github.com/{repo}/releases/expanded_assets/{Uri.EscapeDataString(tag)}";
            using HttpResponseMessage res = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return (null, false);

            string html = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var candidates = new List<(string Name, string Url)>();
            foreach (Match m in Regex.Matches(html, @"href=""([^""]*/releases/download/[^""]+)""", RegexOptions.IgnoreCase))
            {
                string relHref = m.Groups[1].Value;
                string fullUrl = relHref.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? relHref
                    : "https://github.com" + relHref;
                string fileName = Path.GetFileName(relHref.Split('?')[0]);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    candidates.Add((fileName, fullUrl));
                }
            }

            return SelectBestAsset(candidates, repo, preferCliZip);
        }
        catch
        {
        }
        return (null, false);
    }

    private static (string? Url, bool IsZip) SelectBestAsset(
        IReadOnlyList<(string Name, string Url)> items,
        string repo,
        bool preferCliZip)
    {
        if (preferCliZip)
        {
            var cliZip = items.FirstOrDefault(x =>
                x.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                (x.Name.Contains("cli", StringComparison.OrdinalIgnoreCase) ||
                 x.Name.Contains("routeutility", StringComparison.OrdinalIgnoreCase) ||
                 x.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrEmpty(cliZip.Url)) return (cliZip.Url, true);
        }

        if (string.Equals(repo, CoreRepo, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(repo, Core2Repo, StringComparison.OrdinalIgnoreCase))
        {
            var coreZip = items.FirstOrDefault(x =>
                x.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                !x.Name.Contains("openwrt", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(coreZip.Url)) return (coreZip.Url, true);
        }

        var anyZip = items.FirstOrDefault(x => x.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(anyZip.Url)) return (anyZip.Url, true);

        var anyExe = items.FirstOrDefault(x => x.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(anyExe.Url)) return (anyExe.Url, false);

        return (null, false);
    }

    public static bool IsRemoteNewer(string remote, string local)
    {
        int[] r = ParseVersionParts(remote);
        int[] l = ParseVersionParts(local);
        int len = Math.Max(3, Math.Max(r.Length, l.Length));
        for (int i = 0; i < len; i++)
        {
            int rv = i < r.Length ? r[i] : 0;
            int lv = i < l.Length ? l[i] : 0;
            if (rv > lv) return true;
            if (rv < lv) return false;
        }
        return false;
    }

    private static string NormalizeVersionTag(string? raw, string fallback)
    {
        string val = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
        return val.StartsWith('v') || val.StartsWith('V') ? "v" + val[1..] : "v" + val;
    }

    private static async Task<List<string>> DiscoverFlowsealBatFilesAsync(CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage resp = await GitHubClient
                .GetAsync($"https://api.github.com/repos/{FlowsealRepo}/contents", ct)
                .ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                byte[] json = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var found = new List<string>();
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        string? name = item.TryGetProperty("name", out var np) ? np.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name) &&
                            name.StartsWith("general", StringComparison.OrdinalIgnoreCase) &&
                            name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(name);
                        }
                    }
                    if (found.Count >= 5)
                    {
                        return found;
                    }
                }
            }
        }
        catch
        {
        }

        return [.. FlowsealBatFiles];
    }

    private static async Task WaitForWinDivertStoppedAsync(CancellationToken ct)
    {
        for (int i = 0; i < 15; i++)
        {
            CmdResult r1 = await ProcessHelper.RunHiddenAsync("sc.exe", "query WinDivert", 1500, ct).ConfigureAwait(false);
            CmdResult r2 = await ProcessHelper.RunHiddenAsync("sc.exe", "query WinDivert14", 1500, ct).ConfigureAwait(false);
            bool alive = r1.StdOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase) ||
                         r1.StdOut.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase) ||
                         r2.StdOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase) ||
                         r2.StdOut.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase);
            if (!alive)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                return;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    private static int[] ParseVersionParts(string version)
    {
        string raw = (version ?? string.Empty).Trim().TrimStart('v', 'V');
        Match m = Regex.Match(raw, @"^(\d+(?:\.\d+)*)([a-zA-Z])?");
        if (!m.Success)
        {
            return [0];
        }

        var parts = m.Groups[1].Value
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out int n) ? n : 0)
            .ToList();

        if (m.Groups[2].Success && m.Groups[2].Value.Length == 1)
        {
            char c = char.ToLowerInvariant(m.Groups[2].Value[0]);
            if (c is >= 'a' and <= 'z')
            {
                parts.Add(c - 'a' + 1);
            }
        }

        return parts.ToArray();
    }

    private static string UnwrapSingleRootDir(string extractDir)
    {
        string[] subDirs = Directory.GetDirectories(extractDir);
        string[] topFiles = Directory.GetFiles(extractDir);
        return topFiles.Length == 0 && subDirs.Length == 1 ? subDirs[0] : extractDir;
    }

    private static string? ExtractWinwsArgsFromBat(string batContent)
    {
        if (string.IsNullOrWhiteSpace(batContent)) return null;

        string joined = Regex.Replace(batContent, @"\^\s*\r?\n(?:\s*\r?\n)*\s*", " ");
        foreach (string rawLine in joined.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("::", StringComparison.Ordinal) ||
                line.StartsWith("@echo", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Match m = Regex.Match(line, @"winws2?\.exe""?\s+(.+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                return m.Groups[1].Value.Trim();
            }
        }

        return null;
    }

    private static async Task<byte[]> DownloadBytesFollowingRedirectsAsync(string url, CancellationToken ct)
    {
        foreach (HttpClient client in new[] { GitHubClient, DirectGitHubClient })
        {
            try
            {
                string currentUrl = url;
                for (int hop = 0; hop < 6; hop++)
                {
                    using HttpResponseMessage res = await client.GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if ((int)res.StatusCode is >= 300 and < 400 && res.Headers.Location != null)
                    {
                        currentUrl = res.Headers.Location.IsAbsoluteUri
                            ? res.Headers.Location.ToString()
                            : new Uri(new Uri(currentUrl), res.Headers.Location).ToString();
                        continue;
                    }

                    if (!res.IsSuccessStatusCode) break;
                    return await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
        return [];
    }
}
