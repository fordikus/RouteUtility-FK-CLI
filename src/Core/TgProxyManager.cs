using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretFK.Cli.Core;

public sealed record TgProxyServiceStatus(
    bool ServiceInstalled,
    bool ServiceRunning,
    bool AutoStartEnabled,
    bool PortListening,
    int OwnerPid,
    string? OwnerName,
    string Host,
    int Port,
    string TgLink);

/// <summary>
/// Manages the background Windows service for the built-in Telegram MTProto proxy.
/// Runs headless in Session 0 with no tray icon and no visible console window.
/// </summary>
public sealed class TgProxyManager
{
    public const string ServiceName = "ZapretFK_TgProxy";
    public const string DisplayName = "Zapret FK Telegram Proxy";

    public async Task<TgProxyServiceStatus> GetStatusAsync(CliConfig cfg, CancellationToken ct = default)
    {
        (bool installed, bool running) = await QueryServiceStateAsync(ct).ConfigureAwait(false);
        bool autoStart = installed
            ? await QueryServiceAutoStartAsync(ct).ConfigureAwait(false)
            : cfg.TgAutoStart;

        (int pid, string? owner) = TgWsProxyService.FindListeningTcpPortOwner(cfg.TgPort);
        bool listening = pid > 0;
        string link = cfg.BuildTgLink();

        return new TgProxyServiceStatus(
            ServiceInstalled: installed,
            ServiceRunning: running,
            AutoStartEnabled: autoStart,
            PortListening: listening,
            OwnerPid: pid,
            OwnerName: owner,
            Host: cfg.TgHost,
            Port: cfg.TgPort,
            TgLink: link);
    }

    public async Task<(bool Ok, string Message)> StartAsync(CliConfig cfg, CancellationToken ct = default)
    {
        if (!ProcessHelper.IsAdministrator())
        {
            return (false, "Требуются права администратора для запуска службы Telegram Прокси.");
        }

        TgProxyServiceStatus before = await GetStatusAsync(cfg, ct).ConfigureAwait(false);
        if (before.ServiceRunning && before.PortListening)
        {
            return (true, $"Telegram Прокси уже работает в фоне на {cfg.TgHost}:{cfg.TgPort}.");
        }

        string exePath = ResolveHostExePath();
        if (!File.Exists(exePath))
        {
            return (false, $"Не найден исполняемый файл службы: {exePath}");
        }

        string binaryCmd = $"\"{exePath}\" --tg-proxy-service";

        if (before.PortListening && !IsOwnProxyProcess(before.OwnerName))
        {
            // Keep the service registered for Windows startup even if another process currently holds the port.
            if (cfg.TgAutoStart)
            {
                WindowsServiceHelper.EnsureRegistered(ServiceName, DisplayName, binaryCmd, autoStart: true);
            }

            string ownerLabel = string.IsNullOrWhiteSpace(before.OwnerName)
                ? $"PID {before.OwnerPid}"
                : $"{before.OwnerName} (PID {before.OwnerPid})";
            return (false, $"Порт {cfg.TgPort} занят процессом {ownerLabel}.");
        }

        if (before.ServiceRunning && !before.PortListening)
        {
            // Restart stale service instance so updated settings take effect immediately.
            await StopAsync(disableAutostart: false, ct).ConfigureAwait(false);
        }

        cfg.Save();

        (bool ok, string err) = WindowsServiceHelper.InstallOrUpdateAndStart(
            ServiceName,
            DisplayName,
            binaryCmd,
            cfg.TgAutoStart);

        if (!ok)
        {
            return (false, $"Не удалось запустить службу {ServiceName}: {err}");
        }

        for (int i = 0; i < 24; i++)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            (bool _, bool running) = await QueryServiceStateAsync(ct).ConfigureAwait(false);
            (int pid, string? owner) = TgWsProxyService.FindListeningTcpPortOwner(cfg.TgPort);
            if (running && pid > 0)
            {
                return (true, $"Telegram Прокси запущен в фоне ({cfg.TgHost}:{cfg.TgPort}).");
            }

            if (!running && i >= 6)
            {
                break;
            }
        }

        TgProxyServiceStatus after = await GetStatusAsync(cfg, ct).ConfigureAwait(false);
        if (after.ServiceRunning)
        {
            return (true, $"Служба {ServiceName} запущена, ожидается готовность порта {cfg.TgPort}.");
        }

        if (after.PortListening && !IsOwnProxyProcess(after.OwnerName))
        {
            return (false, $"Служба остановилась: порт {cfg.TgPort} занят ({after.OwnerName}).");
        }

        return (false, $"Служба {ServiceName} не удержалась в запущенном состоянии.");
    }

    public async Task<(bool Ok, string Message)> StopAsync(bool disableAutostart = false, CancellationToken ct = default)
    {
        if (!ProcessHelper.IsAdministrator())
        {
            return (false, "Требуются права администратора для остановки службы Telegram Прокси.");
        }

        (bool installed, bool running) = await QueryServiceStateAsync(ct).ConfigureAwait(false);
        if (!installed)
        {
            return (true, "Служба Telegram Прокси не установлена.");
        }

        if (running)
        {
            await ProcessHelper.RunHiddenAsync("sc.exe", $"stop {ServiceName}", 10000, ct).ConfigureAwait(false);
            for (int i = 0; i < 25; i++)
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                (bool _, bool stillRunning) = await QueryServiceStateAsync(ct).ConfigureAwait(false);
                if (!stillRunning)
                {
                    break;
                }
            }
        }

        if (disableAutostart)
        {
            WindowsServiceHelper.SetServiceAutoStart(ServiceName, autoStart: false);
        }

        (bool _, bool finalRunning) = await QueryServiceStateAsync(ct).ConfigureAwait(false);
        return finalRunning
            ? (false, $"Служба {ServiceName} не успела остановиться.")
            : (true, "Telegram Прокси остановлен.");
    }

    public async Task<(bool Ok, string Message)> SyncAutostartAsync(bool autoStart, CancellationToken ct = default)
    {
        (bool installed, bool _) = await QueryServiceStateAsync(ct).ConfigureAwait(false);
        if (!installed)
        {
            return (true, autoStart ? "Автозапуск включён в конфигурации." : "Автозапуск отключён в конфигурации.");
        }

        if (!ProcessHelper.IsAdministrator())
        {
            return (false, "Требуются права администратора для изменения автозапуска службы.");
        }

        (bool ok, string err) = WindowsServiceHelper.SetServiceAutoStart(ServiceName, autoStart);
        return ok
            ? (true, autoStart ? "Автозапуск службы с Windows включён." : "Автозапуск службы с Windows отключён.")
            : (false, $"Ошибка настройки автозапуска: {err}");
    }

    public async Task<(bool Ok, string Message)> RestartIfRunningAsync(CliConfig cfg, CancellationToken ct = default)
    {
        (bool installed, bool running) = await QueryServiceStateAsync(ct).ConfigureAwait(false);
        cfg.Save();

        if (!running)
        {
            if (installed && ProcessHelper.IsAdministrator())
            {
                WindowsServiceHelper.SetServiceAutoStart(ServiceName, cfg.TgAutoStart);
            }
            return (true, "Настройки Telegram Прокси сохранены.");
        }

        (bool stopped, string stopMsg) = await StopAsync(disableAutostart: false, ct).ConfigureAwait(false);
        if (!stopped)
        {
            return (false, stopMsg);
        }

        await Task.Delay(250, ct).ConfigureAwait(false);
        return await StartAsync(cfg, ct).ConfigureAwait(false);
    }

    private static string ResolveHostExePath()
    {
        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) &&
            procPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileName(procPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return procPath;
        }

        return Path.Combine(AppContext.BaseDirectory, "ZapretFK.Cli.exe");
    }

    private static bool IsOwnProxyProcess(string? ownerName)
    {
        if (string.IsNullOrWhiteSpace(ownerName))
        {
            return false;
        }

        return ownerName.Equals("ZapretFK.Cli", StringComparison.OrdinalIgnoreCase) ||
               ownerName.Equals("TgWsProxy", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(bool Installed, bool Running)> QueryServiceStateAsync(CancellationToken ct)
    {
        (int code, string output, _) = await ProcessHelper.RunHiddenAsync(
            "sc.exe", $"query {ServiceName}", 5000, ct).ConfigureAwait(false);
        if (code != 0 || output.Contains("1060", StringComparison.OrdinalIgnoreCase))
        {
            return (false, false);
        }

        bool running = output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        return (true, running);
    }

    private static async Task<bool> QueryServiceAutoStartAsync(CancellationToken ct)
    {
        (int code, string output, _) = await ProcessHelper.RunHiddenAsync(
            "sc.exe", $"qc {ServiceName}", 5000, ct).ConfigureAwait(false);
        if (code != 0)
        {
            return false;
        }

        return output.Contains("AUTO_START", StringComparison.OrdinalIgnoreCase);
    }
}
