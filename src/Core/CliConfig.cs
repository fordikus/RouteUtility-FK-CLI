using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ZapretFK.Cli.Core;

public sealed class CliConfig
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public string ActiveStrategy { get; set; } = "general (ALT11)";
    public int GameFilterMode { get; set; } = 0;   // 0=disabled, 1=all, 2=tcp, 3=udp
    public int IpSetMode { get; set; } = 0;        // 0=none, 1=loaded, 2=any
    public string YoutubeWsMode { get; set; } = "ws-disorder"; // disabled, ws-disorder, ws-disorder2, ws-fake
    public bool AutostartService { get; set; } = true;
    public bool FlushDnsOnStart { get; set; } = true;
    public bool DisableQuic { get; set; } = true;
    public string InstalledFlowsealVersion { get; set; } = UpdatesService.DefaultFlowsealVersion;
    public string InstalledCoreVersion { get; set; } = UpdatesService.DefaultCoreVersion;
    public string InstalledCore2Version { get; set; } = UpdatesService.DefaultCore2Version;
    public string InstalledTgProxyVersion { get; set; } = UpdatesService.DefaultTgProxyVersion;

    public bool TgEnabled { get; set; } = true;
    public bool TgAutoStart { get; set; } = true;
    public bool TgCfProxyFallback { get; set; } = true;
    public string TgHost { get; set; } = "127.0.0.1";
    public int TgPort { get; set; } = 1443;
    public string TgSecret { get; set; } = "fbe0ef2d648014f07fb6f0e41aa2ec03";
    public string TgDcIps { get; set; } = "2:149.154.167.220, 4:149.154.167.220";
    public int TgPoolSize { get; set; } = 4;
    public int TgBufferKb { get; set; } = 256;
    public string TgFakeTlsDomain { get; set; } = string.Empty;

    public TgProxyConfig ToTgProxyConfig()
    {
        int port = TgPort is >= 1 and <= 65535 ? TgPort : 1443;
        string host = string.IsNullOrWhiteSpace(TgHost) ? "127.0.0.1" : TgHost.Trim();
        string secret = TgWsProxyService.NormalizeRaw32Secret(TgSecret);
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = "fbe0ef2d648014f07fb6f0e41aa2ec03";
        }

        string dcIps = string.IsNullOrWhiteSpace(TgDcIps)
            ? "2:149.154.167.220, 4:149.154.167.220"
            : TgDcIps.Trim();

        return new TgProxyConfig
        {
            Host = host,
            Port = port,
            Secret = secret,
            DcIps = dcIps,
            PoolSize = TgPoolSize is >= 1 and <= 32 ? TgPoolSize : 4,
            BufferKb = TgBufferKb is >= 16 and <= 2048 ? TgBufferKb : 256,
            CfProxyFallback = TgCfProxyFallback,
            FakeTlsDomain = (TgFakeTlsDomain ?? string.Empty).Trim()
        };
    }

    public string BuildTgLink()
    {
        TgProxyConfig c = ToTgProxyConfig();
        return TgWsProxyService.BuildTgLink(c.Host, c.Port, c.Secret, c.FakeTlsDomain);
    }

    public void ResetTgDefaults()
    {
        TgEnabled = true;
        TgAutoStart = true;
        TgCfProxyFallback = true;
        TgHost = "127.0.0.1";
        TgPort = 1443;
        TgSecret = "fbe0ef2d648014f07fb6f0e41aa2ec03";
        TgDcIps = "2:149.154.167.220, 4:149.154.167.220";
        TgPoolSize = 4;
        TgBufferKb = 256;
        TgFakeTlsDomain = string.Empty;
    }

    public static CliConfig Load()
    {
        try
        {
            if (File.Exists(CliPaths.ConfigPath))
            {
                string json = File.ReadAllText(CliPaths.ConfigPath, Encoding.UTF8);
                CliConfig? cfg = JsonSerializer.Deserialize<CliConfig>(json, JsonOpts);
                if (cfg != null) return cfg;
            }
        }
        catch
        {
        }

        var fresh = new CliConfig();
        fresh.Save();
        return fresh;
    }

    public void Save()
    {
        try
        {
            CliPaths.EnsureDirectories();
            string json = JsonSerializer.Serialize(this, JsonOpts);
            File.WriteAllText(CliPaths.ConfigPath, json, new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    public string GameFilterLabel => GameFilterMode switch
    {
        1 => "TCP+UDP",
        2 => "TCP",
        3 => "UDP",
        _ => "disabled"
    };

    public string IpSetLabel => IpSetMode switch
    {
        1 => "loaded",
        2 => "any",
        _ => "none"
    };

    public string YoutubeWsLabel => (YoutubeWsMode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "disabled" => "disabled",
        "ws-fake" => "ws-fake",
        "ws-disorder2" => "ws-disorder2",
        _ => "ws-disorder"
    };
}
