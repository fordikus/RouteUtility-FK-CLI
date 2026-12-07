using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ZapretFK.Cli.Core;

public readonly record struct TcpGlobalState(
    bool TimestampsEnabled,
    bool RscEnabled,
    bool AutoTuningDisabled);

/// <summary>
/// Headless Windows network compatibility service:
/// manages TCP Timestamps and Windows 11 NIC LSO/RSC optimization for WinDivert.
/// </summary>
public static class SystemNetworkService
{
    private const string NicClassRegPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";

    private const string MultimediaProfileRegPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";

    public static async Task<TcpGlobalState> ReadTcpGlobalStateAsync(CancellationToken ct = default)
    {
        CmdResult res = await ProcessHelper.RunHiddenAsync(
            "cmd.exe",
            "/c chcp 437 >nul && netsh interface tcp show global",
            3000,
            Encoding.UTF8,
            ct).ConfigureAwait(false);

        string text = res.StdOut;
        if (string.IsNullOrWhiteSpace(text))
        {
            return new TcpGlobalState(TimestampsEnabled: true, RscEnabled: false, AutoTuningDisabled: false);
        }

        bool timestampsEnabled = true;
        bool rscEnabled = false;
        bool autoTuningDisabled = false;

        foreach (string rawLine in text.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Contains("1323", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Timestamps", StringComparison.OrdinalIgnoreCase))
            {
                timestampsEnabled = !IsDisabledValue(line);
            }
            else if (line.Contains("Coalescing", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("объединен", StringComparison.OrdinalIgnoreCase))
            {
                rscEnabled = IsEnabledValue(line);
            }
            else if (line.Contains("Auto-Tuning", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("автонастр", StringComparison.OrdinalIgnoreCase))
            {
                autoTuningDisabled = IsDisabledValue(line);
            }
        }

        return new TcpGlobalState(timestampsEnabled, rscEnabled, autoTuningDisabled);
    }

    public static async Task EnsureTcpTimestampsAsync(Action<string, LogLevel>? log = null, CancellationToken ct = default)
    {
        try
        {
            TcpGlobalState tcp = await ReadTcpGlobalStateAsync(ct).ConfigureAwait(false);
            if (tcp.TimestampsEnabled && !tcp.AutoTuningDisabled)
            {
                return;
            }

            if (!tcp.TimestampsEnabled)
            {
                bool ok = await RunNetshOrElevateAsync("interface tcp set global timestamps=enabled").ConfigureAwait(false);
                if (ok)
                {
                    log?.Invoke("[TCP] Включены RFC 1323 Timestamps для стабильного обхода", LogLevel.Info);
                }
            }

            if (tcp.AutoTuningDisabled)
            {
                await RunNetshOrElevateAsync("interface tcp set global autotuninglevel=normal").ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    public static async Task<bool> IsWinDivertNetworkOptimizationActiveAsync()
    {
        try
        {
            TcpGlobalState tcp = await ReadTcpGlobalStateAsync().ConfigureAwait(false);
            if (tcp.RscEnabled || !tcp.TimestampsEnabled)
            {
                return false;
            }

            using RegistryKey? mmKey = Registry.LocalMachine.OpenSubKey(MultimediaProfileRegPath);
            object? throttle = mmKey?.GetValue("NetworkThrottlingIndex");
            bool throttlingDisabled = throttle is int i && unchecked((uint)i) == uint.MaxValue;
            if (!throttlingDisabled)
            {
                return false;
            }

            return !AnyActivePhysicalNicHasLsoEnabled();
        }
        catch
        {
            return false;
        }
    }

    public static bool AnyActivePhysicalNicHasLsoEnabled()
    {
        try
        {
            var activeGuids = new HashSet<string>(
                NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .Select(n => n.Id),
                StringComparer.OrdinalIgnoreCase);

            if (activeGuids.Count == 0) return false;

            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(NicClassRegPath);
            if (classKey == null) return false;

            foreach (string subName in classKey.GetSubKeyNames())
            {
                using RegistryKey? nicKey = classKey.OpenSubKey(subName);
                string? cfgId = nicKey?.GetValue("NetCfgInstanceId")?.ToString();
                if (string.IsNullOrEmpty(cfgId) || !activeGuids.Contains(cfgId))
                {
                    continue;
                }

                string? lsoV4 = nicKey?.GetValue("*LsoV2IPv4")?.ToString();
                string? lsoV6 = nicKey?.GetValue("*LsoV2IPv6")?.ToString();
                if (lsoV4 == "1" || lsoV6 == "1")
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    public static async Task<bool> ApplyWinDivertNetworkOptimizationAsync(bool enable, Action<string, LogLevel>? log = null)
    {
        try
        {
            string lsoState = enable ? "Disabled" : "Enabled";
            string rscGlobal = enable ? "disabled" : "enabled";
            string lsoReg = enable ? "0" : "1";
            string throttleReg = enable ? "4294967295" : "10";
            string respReg = enable ? "0" : "20";

            string psCommands =
                $"$adapters = Get-NetAdapter | Where-Object {{ -not $_.Virtual -and $_.Status -eq 'Up' }}; " +
                $"foreach ($a in $adapters) {{ " +
                $"Set-NetAdapterLso -Name $a.Name -IPv4State {lsoState} -IPv6State {lsoState} -ErrorAction SilentlyContinue; " +
                $"Set-NetAdapterRsc -Name $a.Name -IPv4State {lsoState} -IPv6State {lsoState} -ErrorAction SilentlyContinue; " +
                $"Set-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword '*LsoV2IPv4' -RegistryValue {lsoReg} -ErrorAction SilentlyContinue; " +
                $"Set-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword '*LsoV2IPv6' -RegistryValue {lsoReg} -ErrorAction SilentlyContinue " +
                $"}}";

            string encodedPs = Convert.ToBase64String(Encoding.Unicode.GetBytes(psCommands));

            string batchCmd = enable
                ? $"netsh int tcp set global autotuninglevel=normal >nul && " +
                  $"netsh int tcp set global timestamps=enabled >nul && " +
                  $"netsh int tcp set global rsc=disabled >nul && " +
                  $"netsh int tcp set global hystart=enabled >nul && " +
                  $"netsh int tcp set global prr=enabled >nul && " +
                  $"netsh int tcp set global fastopen=enabled >nul && " +
                  $"netsh int tcp set global fastopenfallback=enabled >nul && " +
                  $"reg add \"HKLM\\{MultimediaProfileRegPath}\" /v NetworkThrottlingIndex /t REG_DWORD /d {throttleReg} /f >nul && " +
                  $"reg add \"HKLM\\{MultimediaProfileRegPath}\" /v SystemResponsiveness /t REG_DWORD /d {respReg} /f >nul && " +
                  $"powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand {encodedPs} && " +
                  $"ipconfig /flushdns >nul"
                : $"netsh int tcp set global rsc={rscGlobal} >nul && " +
                  $"reg add \"HKLM\\{MultimediaProfileRegPath}\" /v NetworkThrottlingIndex /t REG_DWORD /d {throttleReg} /f >nul && " +
                  $"reg add \"HKLM\\{MultimediaProfileRegPath}\" /v SystemResponsiveness /t REG_DWORD /d {respReg} /f >nul && " +
                  $"powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand {encodedPs} && " +
                  $"ipconfig /flushdns >nul";

            bool ok;
            if (ProcessHelper.IsAdministrator())
            {
                CmdResult res = await ProcessHelper.RunHiddenAsync("cmd.exe", $"/c {batchCmd}", 15000).ConfigureAwait(false);
                ok = res.Ok;
            }
            else
            {
                ok = await ProcessHelper.RunElevatedAsync("cmd.exe", $"/c {batchCmd}", 18000).ConfigureAwait(false);
            }

            if (ok)
            {
                log?.Invoke(
                    enable
                        ? "Применена совместимость Windows 11 для WinDivert (LSO/RSC отключены, TCP Timestamps включены)"
                        : "Сетевые параметры Windows (LSO/RSC) возвращены к стандартным",
                    enable ? LogLevel.Success : LogLevel.Info);
            }
            else
            {
                log?.Invoke("Не удалось изменить параметры LSO/RSC (требуются права администратора)", LogLevel.Warning);
            }

            return ok;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Ошибка настройки сети WinDivert: {ex.Message}", LogLevel.Warning);
            return false;
        }
    }

    private static async Task<bool> RunNetshOrElevateAsync(string netshArgs)
    {
        if (ProcessHelper.IsAdministrator())
        {
            CmdResult r = await ProcessHelper.RunHiddenAsync("netsh.exe", netshArgs, 3500).ConfigureAwait(false);
            return r.Ok;
        }

        return await ProcessHelper.RunElevatedAsync("netsh.exe", netshArgs, 10000).ConfigureAwait(false);
    }

    private static bool IsDisabledValue(string line) =>
        line.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("отключ", StringComparison.OrdinalIgnoreCase);

    private static bool IsEnabledValue(string line) =>
        line.Contains("enabled", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("включ", StringComparison.OrdinalIgnoreCase);
}
