using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ZapretFK.Cli.Core;

namespace ZapretFK.Cli.Tui;

public sealed class MenuApp : IDisposable
{
    private readonly CliConfig _cfg;
    private readonly ZapretEngine _engine;
    private readonly TgProxyManager _tgManager;
    private readonly List<string> _recentLogs = new();
    private string _lastBanner = string.Empty;
    private bool _lastBannerOk = true;
    private int _mainSelected = 0;
    private bool? _lastUnlockedState;
    private int _idleAnimTick = 0;

    public MenuApp(CliConfig cfg, ZapretEngine engine, TgProxyManager? tgManager = null)
    {
        _cfg = cfg;
        _engine = engine;
        _tgManager = tgManager ?? new TgProxyManager();
    }

    private void Log(string msg, LogLevel level = LogLevel.Info)
    {
        string prefix = level switch
        {
            LogLevel.Success => $"{Ansi.Ok}[OK]{Ansi.Reset}",
            LogLevel.Warning => $"{Ansi.Warn}[!]{Ansi.Reset}",
            LogLevel.Error => $"{Ansi.Err}[ERR]{Ansi.Reset}",
            _ => $"{Ansi.Accent}[*]{Ansi.Reset}"
        };
        lock (_recentLogs)
        {
            _recentLogs.Add($"{Ansi.Muted}{DateTime.Now:HH:mm:ss}{Ansi.Reset} {prefix} {msg}");
            if (_recentLogs.Count > 4) _recentLogs.RemoveAt(0);
        }
    }

    public async Task RunAsync()
    {
        if (Console.IsInputRedirected)
        {
            Task<ZapretStatus> stTask = _engine.GetStatusAsync();
            Task<TgProxyServiceStatus> tgTask = _tgManager.GetStatusAsync(_cfg);
            await Task.WhenAll(stTask, tgTask).ConfigureAwait(false);
            ZapretStatus st = stTask.Result;
            TgProxyServiceStatus tg = tgTask.Result;
            DrawMainDashboard(st, tg, BuildMainMenuItems(st, tg), _mainSelected, animTick: 0, fullClear: true);
            return;
        }

        try
        {
            Console.Write(Ansi.EnterAltScreen);
            Console.CursorVisible = false;
        }
        catch { }
        try
        {
            while (true)
            {
                Task<ZapretStatus> stTask = _engine.GetStatusAsync();
                Task<TgProxyServiceStatus> tgTask = _tgManager.GetStatusAsync(_cfg);
                await Task.WhenAll(stTask, tgTask).ConfigureAwait(false);
                ZapretStatus st = stTask.Result;
                TgProxyServiceStatus tg = tgTask.Result;
                (string Label, Func<Task<bool>> Action)[] items = BuildMainMenuItems(st, tg);
                if (_mainSelected >= items.Length) _mainSelected = items.Length - 1;

                bool isNowUnlocked = st.ServiceRunning || st.WinwsRunning;
                if (_lastUnlockedState.HasValue && _lastUnlockedState.Value != isNowUnlocked)
                {
                    DrawMainDashboard(st, tg, items, _mainSelected, animTick: _idleAnimTick, fullClear: true, lockOpenOverride: _lastUnlockedState.Value);
                    AnimateLatchTransition(isNowUnlocked);
                }
                else
                {
                    DrawMainDashboard(st, tg, items, _mainSelected, animTick: _idleAnimTick, fullClear: true);
                }
                _lastUnlockedState = isNowUnlocked;

                // Subtle simultaneous idle wave across header title & silk divider; logo stays crisp and static
                (int prevWinW, int prevWinH) = GetConsoleSize();
                ConsoleKeyInfo key;
                bool resized = false;
                while (true)
                {
                    if (Console.KeyAvailable)
                    {
                        key = Console.ReadKey(true);
                        if (key.Key == ConsoleKey.UpArrow)
                        {
                            int prev = _mainSelected;
                            _mainSelected = (_mainSelected - 1 + items.Length) % items.Length;
                            RedrawMainMenuSelection(st, items, prev, _mainSelected);
                            continue;
                        }
                        if (key.Key == ConsoleKey.DownArrow)
                        {
                            int prev = _mainSelected;
                            _mainSelected = (_mainSelected + 1) % items.Length;
                            RedrawMainMenuSelection(st, items, prev, _mainSelected);
                            continue;
                        }
                        if (key.Key == ConsoleKey.Enter || key.Key == ConsoleKey.Escape || char.ToUpperInvariant(key.KeyChar) == 'R')
                        {
                            break;
                        }
                        continue;
                    }

                    (int curW, int curH) = GetConsoleSize();
                    if (curW != prevWinW || curH != prevWinH)
                    {
                        resized = true;
                        key = default;
                        break;
                    }

                    RedrawIdleHeaderEffects(_idleAnimTick);
                    _idleAnimTick++;
                    Thread.Sleep(45);
                }

                if (resized)
                {
                    continue;
                }

                char ch = char.ToUpperInvariant(key.KeyChar);
                if (ch == 'R')
                {
                    SetBanner("Статус обновлён.", true);
                    continue;
                }
                if (key.Key == ConsoleKey.Escape)
                {
                    return;
                }
                if (key.Key == ConsoleKey.Enter)
                {
                    bool shouldExit = await items[_mainSelected].Action().ConfigureAwait(false);
                    if (shouldExit) return;
                }
            }
        }
        finally
        {
            try
            {
                Console.CursorVisible = true;
                Console.Write(Ansi.ExitAltScreen);
            }
            catch { }
        }
    }

    private (string Label, Func<Task<bool>> Action)[] BuildMainMenuItems(ZapretStatus st, TgProxyServiceStatus tg)
    {
        var list = new List<(string Label, Func<Task<bool>> Action)>();
        bool tgOn = tg.ServiceRunning || tg.PortListening;

        if (st.ForeignZapret)
        {
            list.Add((
                $"{Ansi.Warn}Взять управление{Ansi.Reset} {Ansi.Muted}(остановить сторонний Zapret){Ansi.Reset}",
                async () => { await TakeoverForeignAsync().ConfigureAwait(false); return false; }
            ));
        }

        list.Add((
            (st.ServiceRunning || st.WinwsRunning) ? "Остановить zapret" : "Запустить zapret",
            async () => { await ToggleServiceAsync(st, tg).ConfigureAwait(false); return false; }
        ));
        list.Add((
            "Выбрать стратегию",
            async () => { await PickStrategyScreenAsync().ConfigureAwait(false); return false; }
        ));
        list.Add((
            "Автоподбор стратегии",
            async () => { await AutoBenchmarkScreenAsync().ConfigureAwait(false); return false; }
        ));
        list.Add((
            "Фильтры и сеть",
            async () => { await FiltersScreenAsync().ConfigureAwait(false); return false; }
        ));
        list.Add((
            "Списки доменов и IP",
            () => { ListsScreen(); return Task.FromResult(false); }
        ));
        list.Add((
            $"Telegram Прокси  {(tgOn ? $"{Ansi.Ok}● вкл{Ansi.Reset}" : $"{Ansi.Err}○ выкл{Ansi.Reset}")}",
            async () => { await TgProxyScreenAsync().ConfigureAwait(false); return false; }
        ));
        list.Add((
            "Обновления",
            async () => await UpdatesScreenAsync().ConfigureAwait(false)
        ));
        list.Add((
            $"{Ansi.Muted}Выход{Ansi.Reset}",
            () => Task.FromResult(true)
        ));

        return list.ToArray();
    }

    private async Task TakeoverForeignAsync()
    {
        (bool ok, string msg) = await _engine.TakeoverForeignZapretAsync().ConfigureAwait(false);
        Log(msg, ok ? LogLevel.Success : LogLevel.Error);
        SetBanner(msg, ok);
    }

    private void SetBanner(string msg, bool ok)
    {
        _lastBanner = (msg ?? string.Empty).Replace("\r", "").Replace("\n", " ").Trim();
        _lastBannerOk = ok;
    }

    private static (int Width, int Height) GetConsoleSize()
    {
        try
        {
            if (!Console.IsOutputRedirected && Console.WindowWidth > 0 && Console.WindowHeight > 0)
            {
                return (Console.WindowWidth, Console.WindowHeight);
            }
        }
        catch { }
        return (120, 30);
    }

    private static readonly string DashboardTitle = $"ZAPRET FK CLI {UpdatesService.CurrentAppVersion.TrimStart('v', 'V')}";
    private const int DividerLength = 64;

    private static void AnimateLatchTransition(bool opening)
    {
        if (Console.IsOutputRedirected) return;

        const int totalFrames = 18;
        const int frameMs = 18;
        var sw = Stopwatch.StartNew();

        for (int f = 0; f <= totalFrames; f++)
        {
            double u = f / (double)totalFrames;
            // Smooth cubic easing
            double eased = u < 0.5
                ? 4.0 * u * u * u
                : 1.0 - Math.Pow(-2.0 * u + 2.0, 3) / 2.0;
            double progress = opening ? eased : (1.0 - eased);

            // Gentle shackle sheen peak right as the latch settles into place
            int flash = 0;
            if (u > 0.7)
            {
                double fu = (u - 0.7) / 0.3;
                flash = (int)Math.Round(Math.Sin(fu * Math.PI) * 24.0);
            }

            string[] logo = PixelLogo.RenderSmoothLatch(progress, flash);
            var sb = new StringBuilder("\x1b[?2026h");
            for (int i = 0; i < logo.Length; i++)
            {
                sb.Append($"\x1b[{i + 2};4H").Append(logo[i]);
            }
            sb.Append("\x1b[?2026l");
            Console.Write(sb.ToString());

            long targetMs = (f + 1) * (long)frameMs;
            while (sw.ElapsedMilliseconds < targetMs)
            {
                int rem = (int)(targetMs - sw.ElapsedMilliseconds);
                if (rem > 2) Thread.Sleep(rem - 1);
                else Thread.SpinWait(100);
            }
        }
    }

    private static void RedrawIdleHeaderEffects(int animTick)
    {
        if (Console.IsOutputRedirected) return;
        string header = BuildAnimatedHeader(animTick);
        // Row 2 col 23 = "ZAPRET FK CLI 1.5.0"
        Console.Write($"\x1b[?2026h\x1b[2;23H{header}\x1b[?2026l");
    }

    private static string BuildAnimatedHeader(int animTick)
    {
        const int period = 108;
        const int active = 64;
        int phase = animTick % period;
        double progress = phase < active ? phase / (double)(active - 1) : -1.0;
        double wavePos = progress >= 0.0
            ? progress * (DashboardTitle.Length + 6) - 3.0
            : -100.0;

        var sb = new StringBuilder(Ansi.Bold);
        for (int i = 0; i < DashboardTitle.Length; i++)
        {
            double dist = Math.Abs(i - wavePos);
            double w = dist < 3.2 ? 1.0 - dist / 3.2 : 0.0;
            int r = (int)Math.Round(76 + (222 - 76) * w);
            int g = (int)Math.Round(165 + (246 - 165) * w);
            sb.Append(Ansi.Rgb(r, g, 255)).Append(DashboardTitle[i]);
        }
        sb.Append(Ansi.Reset);
        return sb.ToString();
    }

    private void DrawMainDashboard(
        ZapretStatus st,
        TgProxyServiceStatus tg,
        (string Label, Func<Task<bool>> Action)[] items,
        int selected,
        int animTick,
        bool fullClear,
        bool? lockOpenOverride = null)
    {
        bool showOpen = lockOpenOverride ?? (st.ServiceRunning || st.WinwsRunning);
        string[] logo = PixelLogo.RenderLines(shimmerOffset: -1, isOpen: showOpen);

        string zapretStatePlain = st.ServiceRunning
            ? "● Служба активна"
            : (st.WinwsRunning ? "● Запущен" : "○ Остановлен");
        string zapretState = st.ServiceRunning
            ? $"{Ansi.Ok}{zapretStatePlain}{Ansi.Reset}"
            : (st.WinwsRunning
                ? $"{Ansi.Ok}{zapretStatePlain}{Ansi.Reset}"
                : $"{Ansi.Err}{zapretStatePlain}{Ansi.Reset}");

        string stratPlain = (string.IsNullOrWhiteSpace(st.InstalledStrategy) ||
                             string.Equals(st.InstalledStrategy, _cfg.ActiveStrategy, StringComparison.OrdinalIgnoreCase))
            ? _cfg.ActiveStrategy
            : $"{_cfg.ActiveStrategy}  •  служба: {st.InstalledStrategy}";

        string driverStyled = st.WinDivertLoaded
            ? $"{Ansi.Muted}Драйвер: {Ansi.Ok}загружен{Ansi.Reset}"
            : $"{Ansi.Muted}Драйвер: {Ansi.Err}выкл{Ansi.Reset}";

        string gameFilterPlain = $"Game Filter: {_cfg.GameFilterLabel}";
        string gameFilterStyled = $"{Ansi.Muted}{gameFilterPlain}{Ansi.Reset}";
        string ipsetPlain = $"IPSet Filter: {_cfg.IpSetLabel}";
        string ipsetStyled = $"{Ansi.Muted}{ipsetPlain}{Ansi.Reset}";

        bool tgOn = tg.ServiceRunning || tg.PortListening;
        string tgStyled = tgOn
            ? $"{Ansi.Muted}ТГ Прокси: {Ansi.Ok}● вкл{Ansi.Reset}"
            : $"{Ansi.Muted}ТГ Прокси: {Ansi.Err}○ выкл{Ansi.Reset}";

        int colWidth = Math.Max(stratPlain.Length, gameFilterPlain.Length) + 2;
        string padTop = new(' ', Math.Max(2, colWidth - stratPlain.Length));
        string padBot = new(' ', Math.Max(2, colWidth - gameFilterPlain.Length));

        int col2Width = Math.Max(zapretStatePlain.Length, ipsetPlain.Length) + 2;
        string padMidTop = new(' ', Math.Max(2, col2Width - zapretStatePlain.Length));
        string padMidBot = new(' ', Math.Max(2, col2Width - ipsetPlain.Length));

        (int winW, int winH) = GetConsoleSize();
        int maxLineLen = Math.Max(30, winW - 3);

        var sb = new StringBuilder("\x1b[?2026h");
        sb.Append(fullClear ? Ansi.ClearScreen : Ansi.Home);
        sb.AppendLine(Ansi.ClearLine);
        sb.AppendLine(Ansi.TruncateVisible($"   {logo[0]}     {BuildAnimatedHeader(animTick)}", maxLineLen) + Ansi.ClearLine);
        sb.AppendLine($"   {logo[1]}{Ansi.ClearLine}");
        sb.AppendLine($"   {logo[2]}{Ansi.ClearLine}");
        sb.AppendLine(Ansi.TruncateVisible($"   {logo[3]}     {Ansi.Muted}{stratPlain}{padTop}·  {zapretState}{padMidTop}{Ansi.Muted}·  {driverStyled}", maxLineLen) + Ansi.ClearLine);
        sb.AppendLine($"   {logo[4]}{Ansi.ClearLine}");
        sb.AppendLine(Ansi.TruncateVisible($"   {logo[5]}     {gameFilterStyled}{padBot}{Ansi.Muted}·  {ipsetStyled}{padMidBot}{Ansi.Muted}·  {tgStyled}", maxLineLen) + Ansi.ClearLine);
        sb.AppendLine(Ansi.ClearLine);
        sb.AppendLine($"  {Ansi.Line}{new string('─', Math.Min(DividerLength, Math.Max(20, winW - 4)))}{Ansi.Reset}{Ansi.ClearLine}");

        int fixedRows = 12 + items.Length + 2; // top 9 rows + space before menu + items + 2 group spacers + bottom 2 rows
        if (st.ForeignZapret)
        {
            sb.AppendLine(Ansi.TruncateVisible($"  {Ansi.Warn}! Сторонний Zapret: управление WinDivert занято другой копией{Ansi.Reset}", maxLineLen) + Ansi.ClearLine);
            fixedRows++;
        }

        if (st.VpnActive)
        {
            string vpnClean = (st.VpnReason ?? string.Empty).Replace("\r", "").Replace("\n", " ");
            sb.AppendLine(Ansi.TruncateVisible($"  {Ansi.Warn}! Конфликт: {vpnClean}{Ansi.Reset}", maxLineLen) + Ansi.ClearLine);
            fixedRows++;
        }

        if (!string.IsNullOrEmpty(_lastBanner))
        {
            string bCol = _lastBannerOk ? Ansi.Ok : Ansi.Err;
            sb.AppendLine(Ansi.TruncateVisible($"  {bCol}» {_lastBanner}{Ansi.Reset}", maxLineLen) + Ansi.ClearLine);
            fixedRows++;
        }

        sb.AppendLine(Ansi.ClearLine);
        int groupOffset = st.ForeignZapret ? 1 : 0;
        for (int i = 0; i < items.Length; i++)
        {
            // Subtle spacing between logical menu groups:
            // [Takeover?], [Start/Stop, Strategy, Auto-pick] | [Filters, Lists, Diagnostics] | [Exit]
            if (i == 3 + groupOffset || i == items.Length - 1)
            {
                sb.AppendLine(Ansi.ClearLine);
            }

            string itemLine = i == selected
                ? $"  {Ansi.Accent}{Ansi.Bold}❯ {items[i].Label}{Ansi.Reset}"
                : $"    {Ansi.Text}{items[i].Label}{Ansi.Reset}";
            sb.AppendLine(Ansi.TruncateVisible(itemLine, maxLineLen) + Ansi.ClearLine);
        }

        lock (_recentLogs)
        {
            int maxLogs = Math.Max(0, winH - fixedRows - 2);
            if (_recentLogs.Count > 0 && maxLogs > 0)
            {
                sb.AppendLine(Ansi.ClearLine);
                sb.AppendLine($"  {Ansi.Line}{new string('─', Math.Min(DividerLength, Math.Max(20, winW - 4)))}{Ansi.Reset}{Ansi.ClearLine}");
                int skip = Math.Max(0, _recentLogs.Count - maxLogs);
                for (int i = skip; i < _recentLogs.Count; i++)
                {
                    sb.AppendLine(Ansi.TruncateVisible($"  {_recentLogs[i]}", maxLineLen) + Ansi.ClearLine);
                }
            }
        }

        sb.AppendLine(Ansi.ClearLine);
        sb.Append(Ansi.TruncateVisible($"  {Ansi.Muted}↑/↓ Выбор   Enter Открыть   R Обновить{Ansi.Reset}", maxLineLen) + $"{Ansi.ClearLine}{Ansi.ClearToEnd}\x1b[?2026l");
        Console.Write(sb.ToString());
    }

    private void RedrawMainMenuSelection(
        ZapretStatus st,
        (string Label, Func<Task<bool>> Action)[] items,
        int prevSelected,
        int newSelected)
    {
        if (Console.IsOutputRedirected || prevSelected == newSelected) return;

        int rowBase = 10; // rows 1..9 are header + blank + divider
        if (st.ForeignZapret) rowBase++;
        if (st.VpnActive) rowBase++;
        if (!string.IsNullOrEmpty(_lastBanner)) rowBase++;
        rowBase++; // blank line before menu items

        int groupOffset = st.ForeignZapret ? 1 : 0;
        int RowForIndex(int idx)
        {
            int r = rowBase;
            for (int k = 0; k <= idx; k++)
            {
                if (k == 3 + groupOffset || k == items.Length - 1) r++;
                if (k < idx) r++;
            }
            return r;
        }

        (int winW, _) = GetConsoleSize();
        int maxLineLen = Math.Max(30, winW - 3);
        string FormatItem(int idx, bool sel) => sel
            ? Ansi.TruncateVisible($"  {Ansi.Accent}{Ansi.Bold}❯ {items[idx].Label}{Ansi.Reset}", maxLineLen) + Ansi.ClearLine
            : Ansi.TruncateVisible($"    {Ansi.Text}{items[idx].Label}{Ansi.Reset}", maxLineLen) + Ansi.ClearLine;

        int rPrev = RowForIndex(prevSelected);
        int rNew = RowForIndex(newSelected);
        Console.Write($"\x1b[?2026h\x1b[{rPrev};1H{FormatItem(prevSelected, false)}\x1b[{rNew};1H{FormatItem(newSelected, true)}\x1b[?2026l");
    }

    private static int PickArrowMenu(string title, string subtitle, Func<string[]> getItems, int initialIndex = 0)
    {
        int selected = initialIndex;
        string[] items = getItems();
        if (items.Length == 0) return -1;
        if (selected >= items.Length) selected = items.Length - 1;
        if (selected < 0) selected = 0;

        (int winW, _) = GetConsoleSize();
        int maxLineLen = Math.Max(30, winW - 3);

        var sb = new StringBuilder("\x1b[?2026h");
        sb.Append(Ansi.ClearScreen);
        sb.AppendLine(Ansi.ClearLine);
        sb.AppendLine(Ansi.TruncateVisible($"  {Ansi.Accent}{Ansi.Bold}{title}{Ansi.Reset}", maxLineLen) + Ansi.ClearLine);
        if (!string.IsNullOrEmpty(subtitle))
        {
            string subStyled = subtitle.Contains('\x1b')
                ? subtitle
                : $"{Ansi.Muted}{subtitle}{Ansi.Reset}";
            sb.AppendLine(Ansi.TruncateVisible($"  {subStyled}", maxLineLen) + Ansi.ClearLine);
        }
        sb.AppendLine($"  {Ansi.Line}{new string('─', Math.Min(74, Math.Max(30, winW - 4)))}{Ansi.Reset}{Ansi.ClearLine}");
        sb.AppendLine(Ansi.ClearLine);

        int itemStartRow = string.IsNullOrEmpty(subtitle) ? 5 : 6;
        string FormatRow(string label, bool isSel) => isSel
            ? Ansi.TruncateVisible($"  {Ansi.Accent}{Ansi.Bold}❯ {label}{Ansi.Reset}", maxLineLen) + Ansi.ClearLine
            : Ansi.TruncateVisible($"    {Ansi.Text}{label}{Ansi.Reset}", maxLineLen) + Ansi.ClearLine;

        for (int i = 0; i < items.Length; i++)
        {
            sb.AppendLine(FormatRow(items[i], i == selected));
        }

        sb.AppendLine(Ansi.ClearLine);
        sb.Append($"  {Ansi.Muted}↑/↓ Выбор   Enter Применить   Esc Назад{Ansi.Reset}{Ansi.ClearLine}{Ansi.ClearToEnd}\x1b[?2026l");
        Console.Write(sb.ToString());

        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Escape) return -1;
            if (key.Key == ConsoleKey.Enter) return selected;

            int next = selected;
            if (key.Key == ConsoleKey.UpArrow) next = (selected - 1 + items.Length) % items.Length;
            else if (key.Key == ConsoleKey.DownArrow) next = (selected + 1) % items.Length;
            else continue;

            if (next != selected && !Console.IsOutputRedirected)
            {
                int prev = selected;
                selected = next;
                Console.Write(
                    $"\x1b[?2026h\x1b[{itemStartRow + prev};1H{FormatRow(items[prev], false)}" +
                    $"\x1b[{itemStartRow + selected};1H{FormatRow(items[selected], true)}\x1b[?2026l");
            }
        }
    }

    private async Task ToggleServiceAsync(ZapretStatus st, TgProxyServiceStatus tg)
    {
        if (!ProcessHelper.IsAdministrator())
        {
            const string adminErr = "Для запуска/остановки zapret и драйвера WinDivert нужны права Администратора.";
            Log(adminErr, LogLevel.Warning);
            SetBanner(adminErr, false);
            return;
        }

        if (st.ServiceRunning || st.WinwsRunning || st.ServiceInstalled)
        {
            SetBanner("Остановка zapret...", true);
            DrawMainDashboard(st, tg, BuildMainMenuItems(st, tg), _mainSelected, _idleAnimTick, fullClear: false);
            (bool ok, string msg) = await _engine.StopAsync(removeService: true).ConfigureAwait(false);
            Log(msg, ok ? LogLevel.Warning : LogLevel.Error);
            SetBanner(msg, ok);
        }
        else
        {
            SetBanner($"Запуск zapret: {_cfg.ActiveStrategy}...", true);
            DrawMainDashboard(st, tg, BuildMainMenuItems(st, tg), _mainSelected, _idleAnimTick, fullClear: false);
            (bool ok, string msg) = await _engine.StartAsync(_cfg, asService: true).ConfigureAwait(false);
            Log(msg, ok ? LogLevel.Success : LogLevel.Error);
            SetBanner(msg, ok);
        }
    }

    private async Task PickStrategyScreenAsync()
    {
        List<string> names = _engine.GetStrategyNames();
        if (names.Count == 0)
        {
            SetBanner("Файл data/flowseal-strategies.json пуст или не найден.", false);
            return;
        }

        int selected = Math.Max(0, names.IndexOf(_cfg.ActiveStrategy));
        bool firstDraw = true;
        int prevStart = -1;
        int prevSelected = selected;

        while (true)
        {
            int winH = 30;
            try
            {
                if (!Console.IsOutputRedirected && Console.WindowHeight > 0)
                {
                    winH = Console.WindowHeight;
                }
            }
            catch { }

            // 4 header lines + 1 bottom status reserve when scrolling -> show all 22 when terminal fits
            int windowSize = Math.Min(names.Count, Math.Max(10, winH - 5));
            int start = Math.Max(0, Math.Min(selected - windowSize / 2, Math.Max(0, names.Count - windowSize)));
            int end = Math.Min(names.Count, start + windowSize);

            string FormatStrategyRow(int idx, bool isSel)
            {
                string mark = names[idx] == _cfg.ActiveStrategy ? $" {Ansi.Ok}[активна]{Ansi.Reset}" : "";
                return isSel
                    ? $"  {Ansi.Accent}{Ansi.Bold}❯ {names[idx]}{Ansi.Reset}{mark}{Ansi.ClearLine}"
                    : $"    {Ansi.Text}{names[idx]}{Ansi.Reset}{mark}{Ansi.ClearLine}";
            }

            if (!firstDraw && start == prevStart && !Console.IsOutputRedirected)
            {
                const int listStartRow = 5;
                Console.Write(
                    $"\x1b[?2026h\x1b[{listStartRow + (prevSelected - start)};1H{FormatStrategyRow(prevSelected, false)}" +
                    $"\x1b[{listStartRow + (selected - start)};1H{FormatStrategyRow(selected, true)}\x1b[?2026l");
            }
            else
            {
                var sb = new StringBuilder("\x1b[?2026h");
                sb.Append(firstDraw ? Ansi.ClearScreen : Ansi.Home);
                sb.AppendLine(Ansi.ClearLine);
                sb.AppendLine($"  {Ansi.Accent}{Ansi.Bold}ВЫБОР СТРАТЕГИИ{Ansi.Reset}      {Ansi.Muted}↑/↓ Выбор   Enter Применить   Esc Назад{Ansi.Reset}{Ansi.ClearLine}");
                sb.AppendLine($"  {Ansi.Line}{new string('─', 74)}{Ansi.Reset}{Ansi.ClearLine}");
                sb.AppendLine(Ansi.ClearLine);

                for (int i = start; i < end; i++)
                {
                    string row = FormatStrategyRow(i, i == selected);
                    if (i < end - 1 || start > 0 || end < names.Count)
                    {
                        sb.AppendLine(row);
                    }
                    else
                    {
                        sb.Append(row);
                    }
                }

                if (start > 0 || end < names.Count)
                {
                    sb.Append($"  {Ansi.Muted}Листайте ↑/↓ ({start + 1}–{end}){Ansi.Reset}{Ansi.ClearLine}");
                }

                sb.Append(Ansi.ClearToEnd).Append("\x1b[?2026l");
                Console.Write(sb.ToString());
                firstDraw = false;
            }

            prevStart = start;
            prevSelected = selected;

            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(true);
                if (key.Key == ConsoleKey.Escape) return;
                if (key.Key == ConsoleKey.UpArrow) { selected = (selected - 1 + names.Count) % names.Count; break; }
                if (key.Key == ConsoleKey.DownArrow) { selected = (selected + 1) % names.Count; break; }
                if (key.Key == ConsoleKey.Enter)
                {
                    _cfg.ActiveStrategy = names[selected];
                    _cfg.Save();
                    _engine.GenerateFlowsealBatchFiles(_cfg);
                    Log($"Выбрана стратегия: {_cfg.ActiveStrategy}", LogLevel.Success);
                    ZapretStatus st = await _engine.GetStatusAsync().ConfigureAwait(false);
                    if (st.WinwsRunning || st.ServiceRunning)
                    {
                        (bool ok, string msg) = await _engine.StartAsync(_cfg, asService: true).ConfigureAwait(false);
                        SetBanner(msg, ok);
                    }
                    else
                    {
                        SetBanner($"Стратегия переключена на: {_cfg.ActiveStrategy}", true);
                    }
                    return;
                }
            }
        }
    }

    private async Task AutoBenchmarkScreenAsync()
    {
        if (!ProcessHelper.IsAdministrator())
        {
            SetBanner("Для автоподбора стратегий нужны права Администратора.", false);
            return;
        }

        List<string> allNames = _engine.GetStrategyNames();
        int modeChoice = PickArrowMenu(
            "АВТОПОДБОР СТРАТЕГИЙ",
            "Выберите режим проверки",
            () =>
            [
                "Быстрый подбор  — основные стратегии для Discord и YouTube",
                "Полный подбор   — все стратегии и тест DPI 16–20 КБ",
                $"{Ansi.Muted}Назад{Ansi.Reset}"
            ],
            0);

        if (modeChoice < 0 || modeChoice == 2) return;

        bool includeDpi = modeChoice == 1;
        IReadOnlyList<string> candidates = includeDpi
            ? allNames
            : ZapretEngine.QuickBenchmarkPresets.Where(p => allNames.Contains(p)).ToList();
        if (candidates.Count == 0) candidates = allNames.Take(8).ToList();

        ZapretStatus before = await _engine.GetStatusAsync().ConfigureAwait(false);
        if (before.VpnActive)
        {
            Console.Write(Ansi.ClearScreen);
            Console.WriteLine();
            Console.WriteLine($"  {Ansi.Warn}{Ansi.Bold}Обнаружен активный VPN: {before.VpnReason}{Ansi.Reset}");
            Console.WriteLine($"  {Ansi.Muted}Пока работает сторонний VPN, трафик идёт в обход WinDivert и автоподбор покажет 0/4 или таймауты.{Ansi.Reset}");
            int vpnChoice = PickYesNo("Отключить активный VPN перед проверкой стратегий?", "Да, отключить и проверить", "Нет, проверить с текущим подключением");
            if (vpnChoice == 0)
            {
                Console.WriteLine($"\n  {Ansi.Muted}Отключение VPN...{Ansi.Reset}");
                await ZapretEngine.DisableVpnAsync().ConfigureAwait(false);
                await Task.Delay(700).ConfigureAwait(false);
                before = await _engine.GetStatusAsync().ConfigureAwait(false);
            }
        }

        bool wasRunning = before.ServiceRunning || before.WinwsRunning;

        Console.Write(Ansi.ClearScreen);
        Console.WriteLine();
        Console.WriteLine($"  {Ansi.Accent}{Ansi.Bold}АВТОПОДБОР СТРАТЕГИЙ ({(includeDpi ? "Полный + DPI 16-20 КБ" : "Быстрый")}){Ansi.Reset}");
        Console.WriteLine($"  {Ansi.Muted}Проверка {candidates.Count} стратегий...{Ansi.Reset}");
        Console.WriteLine($"  {Ansi.Line}{new string('─', 64)}{Ansi.Reset}");
        Console.WriteLine();

        (List<StrategyBenchmarkRow> rows, string bestPreset) = await _engine.RunAutoSelectBenchmarkAsync(
            _cfg,
            candidates,
            includeDpi,
            wasRunning,
            status => Console.WriteLine($"  {Ansi.Accent}•{Ansi.Reset} {status}")).ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine($"  {Ansi.Text}{Ansi.Bold}Результаты:{Ansi.Reset}");
        for (int i = 0; i < rows.Count; i++)
        {
            StrategyBenchmarkRow r = rows[i];
            int totalOk = r.DiscordOk + r.YouTubeOk;
            int totalMax = r.DiscordTotal + r.YouTubeTotal;
            string col = (totalOk == totalMax && r.Dpi16To20KbOk && !r.HasSslHijack)
                ? Ansi.Ok
                : (totalOk > 0 ? Ansi.Warn : Ansi.Err);
            string dpiTag = includeDpi ? (r.Dpi16To20KbOk ? "  DPI:OK" : "  DPI:блок") : string.Empty;
            string sslTag = r.HasSslHijack ? "  SSL!" : string.Empty;
            string tlsTag = r.Tls13Ok ? "  TLS1.3" : string.Empty;
            string msLabel = r.AvgMs > 0 ? $"{r.AvgMs,3} мс" : "   —  ";
            Console.WriteLine($"  {col}{i + 1,2}. {r.Strategy,-28}  DC {r.DiscordOk}/{r.DiscordTotal} · YT {r.YouTubeOk}/{r.YouTubeTotal}{tlsTag}{dpiTag}{sslTag}  {msLabel}{Ansi.Reset}");
        }

        if (!Console.IsInputRedirected)
        {
            while (Console.KeyAvailable) Console.ReadKey(true);
        }

        if (rows.Count > 0 && (rows[0].DiscordOk + rows[0].YouTubeOk) > 0)
        {
            int choice = PickYesNo($"Применить лучшую ({bestPreset}) и запустить?");
            if (choice == 0)
            {
                _cfg.ActiveStrategy = bestPreset;
                _cfg.Save();
                (bool ok, string msg) = await _engine.StartAsync(_cfg, asService: true).ConfigureAwait(false);
                SetBanner(msg, ok);
                Log(msg, ok ? LogLevel.Success : LogLevel.Error);
            }
            return;
        }

        Console.WriteLine($"\n  {Ansi.Muted}Нажмите любую клавишу для возврата...{Ansi.Reset}");
        Console.ReadKey(true);
    }

    private static int PickYesNo(string question, string yesLabel = "Да, применить и запустить", string noLabel = "Нет, вернуться в меню")
    {
        if (!Console.IsInputRedirected)
        {
            while (Console.KeyAvailable) Console.ReadKey(true);
        }

        int sel = 0;
        string[] opts = [yesLabel, noLabel];
        Console.WriteLine();
        Console.WriteLine($"  {Ansi.Text}{question}{Ansi.Reset}");
        while (true)
        {
            for (int i = 0; i < opts.Length; i++)
            {
                string line = i == sel
                    ? $"  {Ansi.Accent}{Ansi.Bold}❯ {opts[i]}{Ansi.Reset}"
                    : $"    {Ansi.Muted}{opts[i]}{Ansi.Reset}";
                Console.WriteLine($"{line}{Ansi.ClearLine}");
            }

            while (true)
            {
                ConsoleKeyInfo k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.UpArrow || k.Key == ConsoleKey.DownArrow)
                {
                    sel = 1 - sel;
                    Console.SetCursorPosition(0, Math.Max(0, Console.CursorTop - 2));
                    break;
                }
                if (k.Key == ConsoleKey.Enter) return sel;
                if (k.Key == ConsoleKey.Escape) return 1;
            }
        }
    }

    private async Task FiltersScreenAsync()
    {
        int sel = 0;
        while (true)
        {
            ZapretStatus st = await _engine.GetStatusAsync().ConfigureAwait(false);
            bool win11Opt = await SystemNetworkService.IsWinDivertNetworkOptimizationActiveAsync().ConfigureAwait(false);
            int choice = PickArrowMenu(
                "ФИЛЬТРЫ И СЕТЬ",
                "Нажмите Enter для переключения",
                () =>
                [
                    $"Game Filter     : {Ansi.Accent}{_cfg.GameFilterLabel,-10}{Ansi.Reset} {Ansi.Muted}— Обход для онлайн-игр{Ansi.Reset}",
                    $"IPSet Filter    : {Ansi.Accent}{_cfg.IpSetLabel,-10}{Ansi.Reset} {Ansi.Muted}— Обход по базе IP или всех сайтов{Ansi.Reset}",
                    $"YouTube WS      : {Ansi.Accent}{_cfg.YoutubeWsLabel,-10}{Ansi.Reset} {Ansi.Muted}— Ускорение видеопотока YouTube (v2){Ansi.Reset}",
                    $"Блокировка QUIC : {(st.QuicBlocked ? $"{Ansi.Ok}{"включена",-10}{Ansi.Reset}" : $"{Ansi.Err}{"выключена",-10}{Ansi.Reset}")} {Ansi.Muted}— Помогает, если тормозит YouTube{Ansi.Reset}",
                    $"Сброс кэша DNS  : {(_cfg.FlushDnsOnStart ? $"{Ansi.Ok}{"вкл",-10}{Ansi.Reset}" : $"{Ansi.Err}{"выкл",-10}{Ansi.Reset}")} {Ansi.Muted}— Очистка сетевого кэша при запуске{Ansi.Reset}",
                    $"Фикс сети Win11 : {(win11Opt ? $"{Ansi.Ok}{"включён",-10}{Ansi.Reset}" : $"{Ansi.Muted}{"выкл",-10}{Ansi.Reset}")} {Ansi.Muted}— Стабильная работа драйвера Win 11{Ansi.Reset}",
                    $"{Ansi.Muted}Назад{Ansi.Reset}"
                ],
                sel);

            if (choice < 0 || choice == 6) return;
            sel = choice;

            if (choice == 0)
            {
                int mode = PickArrowMenu(
                    "GAME FILTER",
                    "Выберите режим обхода для онлайн-игр",
                    () =>
                    [
                        $"{("disabled"),-12} {Ansi.Muted}— Отключён{Ansi.Reset}{(_cfg.GameFilterMode == 0 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{("TCP+UDP"),-12} {Ansi.Muted}— Для всех онлайн-игр{Ansi.Reset}{(_cfg.GameFilterMode == 1 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{("TCP"),-12} {Ansi.Muted}— Только игровой TCP-трафик{Ansi.Reset}{(_cfg.GameFilterMode == 2 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{("UDP"),-12} {Ansi.Muted}— Только игровой UDP и голос{Ansi.Reset}{(_cfg.GameFilterMode == 3 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{Ansi.Muted}Назад{Ansi.Reset}"
                    ],
                    _cfg.GameFilterMode);
                if (mode >= 0 && mode < 4 && mode != _cfg.GameFilterMode)
                {
                    _cfg.GameFilterMode = mode;
                    _cfg.Save();
                    _engine.GenerateFlowsealBatchFiles(_cfg);
                    Log($"Game Filter: {_cfg.GameFilterLabel}", LogLevel.Info);
                    if (st.ServiceRunning || st.WinwsRunning)
                    {
                        await _engine.StartAsync(_cfg, asService: true).ConfigureAwait(false);
                    }
                }
            }
            else if (choice == 1)
            {
                int mode = PickArrowMenu(
                    "IPSET FILTER",
                    "Выберите режим фильтрации по IP-адресам",
                    () =>
                    [
                        $"{("none"),-12} {Ansi.Muted}— Только сайты из списков{Ansi.Reset}{(_cfg.IpSetMode == 0 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{("loaded"),-12} {Ansi.Muted}— Сайты и база IP-адресов{Ansi.Reset}{(_cfg.IpSetMode == 1 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{("any"),-12} {Ansi.Muted}— Весь трафик без списка IP{Ansi.Reset}{(_cfg.IpSetMode == 2 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{Ansi.Muted}Назад{Ansi.Reset}"
                    ],
                    _cfg.IpSetMode);
                if (mode >= 0 && mode < 3 && mode != _cfg.IpSetMode)
                {
                    _cfg.IpSetMode = mode;
                    ZapretEngine.ApplyIpSetMode(_cfg.IpSetMode);
                    _cfg.Save();
                    Log($"IPSet Filter: {_cfg.IpSetLabel}", LogLevel.Info);
                    if (st.ServiceRunning || st.WinwsRunning)
                    {
                        await _engine.StartAsync(_cfg, asService: true).ConfigureAwait(false);
                    }
                }
            }
            else if (choice == 2)
            {
                string[] ytModes = ["ws-disorder", "ws-disorder2", "ws-fake", "disabled"];
                int curIdx = Math.Max(0, Array.IndexOf(ytModes, _cfg.YoutubeWsLabel));
                int mode = PickArrowMenu(
                    "YOUTUBE WS (GOOGLEVIDEO)",
                    "Выберите режим wssize-обхода видеосерверов YouTube",
                    () =>
                    [
                        $"{"ws-disorder",-12} {Ansi.Muted}— Рекомендуемый режим Flowseal 2.0{Ansi.Reset}{(curIdx == 0 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{"ws-disorder2",-12} {Ansi.Muted}— Расширенный multidisorder{Ansi.Reset}{(curIdx == 1 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{"ws-fake",-12} {Ansi.Muted}— Fake-пакет + multidisorder{Ansi.Reset}{(curIdx == 2 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{"disabled",-12} {Ansi.Muted}— Отключён{Ansi.Reset}{(curIdx == 3 ? $"  {Ansi.Ok}●{Ansi.Reset}" : "")}",
                        $"{Ansi.Muted}Назад{Ansi.Reset}"
                    ],
                    curIdx);
                if (mode >= 0 && mode < ytModes.Length && ytModes[mode] != _cfg.YoutubeWsLabel)
                {
                    _cfg.YoutubeWsMode = ytModes[mode];
                    _cfg.Save();
                    _engine.GenerateFlowsealBatchFiles(_cfg);
                    Log($"YouTube WS: {_cfg.YoutubeWsLabel}", LogLevel.Info);
                    if (st.ServiceRunning || st.WinwsRunning)
                    {
                        await _engine.StartAsync(_cfg, asService: true).ConfigureAwait(false);
                    }
                }
            }
            else if (choice == 3)
            {
                _cfg.DisableQuic = !st.QuicBlocked;
                _cfg.Save();
                bool ok = await ZapretEngine.SetQuicFirewallRuleAsync(_cfg.DisableQuic).ConfigureAwait(false);
                Log(ok ? $"QUIC UDP:443 -> {(_cfg.DisableQuic ? "Blocked" : "Open")}" : "Ошибка настройки правила Брандмауэра QUIC", ok ? LogLevel.Info : LogLevel.Error);
                SetBanner(ok ? (_cfg.DisableQuic ? "Блокировка QUIC (UDP:443) включена." : "Блокировка QUIC выключена.") : "Не удалось изменить правило Брандмауэра Windows.", ok);
            }
            else if (choice == 4)
            {
                _cfg.FlushDnsOnStart = !_cfg.FlushDnsOnStart;
                _cfg.Save();
            }
            else if (choice == 5)
            {
                Console.WriteLine($"\n  {Ansi.Muted}Применяю параметры сети Windows (LSO/RSC и TCP)...{Ansi.Reset}");
                bool ok = await SystemNetworkService.ApplyWinDivertNetworkOptimizationAsync(!win11Opt, Log).ConfigureAwait(false);
                SetBanner(ok ? (!win11Opt ? "Фикс сети Win11 включён (LSO/RSC отключены)." : "Сетевые параметры Windows возвращены к стандартным.") : "Не удалось изменить параметры сети.", ok);
            }
        }
    }

    private void ListsScreen()
    {
        (string FileName, string Desc)[] listEntries =
        [
            ("list-general-user.txt", "Свои сайты для обхода"),
            ("list-exclude-user.txt", "Свои сайты без обхода"),
            ("ipset-exclude-user.txt", "Свои IP без обхода"),
            ("list-general.txt", "Общий список сайтов")
        ];
        int sel = 0;
        while (true)
        {
            int choice = PickArrowMenu(
                "СПИСКИ ДОМЕНОВ И IP",
                "Нажмите Enter, чтобы открыть файл в Блокноте",
                () =>
                {
                    var items = new List<string>();
                    foreach ((string f, string desc) in listEntries)
                    {
                        items.Add($"{f,-24}  {Ansi.Muted}— {desc}{Ansi.Reset}");
                    }
                    items.Add($"{"hosts",-24}  {Ansi.Muted}— Системный файл Windows{Ansi.Reset}");
                    items.Add($"{Ansi.Muted}Назад{Ansi.Reset}");
                    return items.ToArray();
                },
                sel);

            if (choice < 0 || choice == 5) return;
            sel = choice;

            if (choice < 4)
            {
                string p = Path.Combine(CliPaths.ListsDir, listEntries[choice].FileName);
                if (!File.Exists(p)) File.WriteAllText(p, string.Empty, new UTF8Encoding(false));
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{p}\"") { UseShellExecute = true });
            }
            else if (choice == 4)
            {
                string hostsPath = CliPaths.HostsFilePath;
                if (File.Exists(hostsPath))
                {
                    Process.Start(new ProcessStartInfo("notepad.exe", $"\"{hostsPath}\"") { UseShellExecute = true });
                }
                else
                {
                    SetBanner("Системный файл hosts не найден.", false);
                }
            }
        }
    }

    private async Task TgProxyScreenAsync()
    {
        int sel = 0;
        string? notice = null;
        bool noticeOk = true;
        bool autoEnsured = false;

        while (true)
        {
            TgProxyServiceStatus st = await _tgManager.GetStatusAsync(_cfg).ConfigureAwait(false);
            if (!autoEnsured && _cfg.TgEnabled && _cfg.TgAutoStart && (!st.ServiceRunning || !st.AutoStartEnabled))
            {
                autoEnsured = true;
                await _tgManager.StartAsync(_cfg).ConfigureAwait(false);
                st = await _tgManager.GetStatusAsync(_cfg).ConfigureAwait(false);
            }

            bool tgOn = st.ServiceRunning || st.PortListening;
            bool svcRunning = st.ServiceRunning;
            string statusLine = tgOn
                ? $"{Ansi.Ok}● Прокси включён{Ansi.Reset}  {Ansi.Muted}•  {st.Host}:{st.Port}  •  Автозапуск с Windows: {(_cfg.TgAutoStart ? "вкл" : "выкл")}{Ansi.Reset}"
                : $"{Ansi.Err}○ Прокси выключен{Ansi.Reset}  {Ansi.Muted}•  {st.Host}:{st.Port}  •  Автозапуск с Windows: {(_cfg.TgAutoStart ? "вкл" : "выкл")}{Ansi.Reset}";
            string subtitle = string.IsNullOrEmpty(notice)
                ? statusLine
                : (noticeOk
                    ? $"{Ansi.Ok}✓ {notice}{Ansi.Reset}"
                    : $"{Ansi.Warn}! {notice}{Ansi.Reset}");

            int choice = PickArrowMenu(
                "TELEGRAM ПРОКСИ (MTPROTO WS)",
                subtitle,
                () =>
                [
                    $"Служба прокси   : {(svcRunning ? $"{Ansi.Err}{"остановить",-12}{Ansi.Reset}" : $"{Ansi.Ok}{"запустить",-12}{Ansi.Reset}")} {Ansi.Muted}— {(svcRunning ? "Остановить фоновую службу прокси" : "Запустить фоновую службу прокси")}{Ansi.Reset}",
                    $"Открыть Telegram: {Ansi.Accent}{"подключить",-12}{Ansi.Reset} {Ansi.Muted}— Применить прокси в Telegram Desktop{Ansi.Reset}",
                    $"Ссылка tg://    : {Ansi.Accent}{"скопировать",-12}{Ansi.Reset} {Ansi.Muted}— Копировать ссылку в буфер обмена{Ansi.Reset}",
                    $"Автозапуск Win  : {(_cfg.TgAutoStart ? $"{Ansi.Ok}{"вкл",-12}{Ansi.Reset}" : $"{Ansi.Err}{"выкл",-12}{Ansi.Reset}")} {Ansi.Muted}— Автостарт фоновой службы с Windows{Ansi.Reset}",
                    $"Порт прокси     : {Ansi.Accent}{_cfg.TgPort,-12}{Ansi.Reset} {Ansi.Muted}— Локальный порт (по умолч. 1443){Ansi.Reset}",
                    $"{Ansi.Muted}Назад{Ansi.Reset}"
                ],
                sel);

            if (choice < 0 || choice == 5) return;
            sel = choice;
            notice = null;

            if (choice == 0)
            {
                if (svcRunning)
                {
                    _cfg.TgEnabled = false;
                    _cfg.Save();
                    (bool ok, string msg) = await _tgManager.StopAsync(disableAutostart: false).ConfigureAwait(false);
                    notice = msg;
                    noticeOk = ok;
                    Log(msg, ok ? LogLevel.Info : LogLevel.Warning);
                }
                else
                {
                    _cfg.TgEnabled = true;
                    _cfg.Save();
                    (bool ok, string msg) = await _tgManager.StartAsync(_cfg).ConfigureAwait(false);
                    notice = msg;
                    noticeOk = ok;
                    Log(msg, ok ? LogLevel.Success : LogLevel.Warning);
                }
            }
            else if (choice == 1)
            {
                string link = _cfg.BuildTgLink();
                await CopyTextToClipboardAsync(link).ConfigureAwait(false);
                bool launched = false;
                try
                {
                    Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
                    launched = true;
                }
                catch
                {
                }

                if (launched)
                {
                    notice = "Открываем в Telegram (ссылка также скопирована в буфер).";
                    noticeOk = true;
                    Log("Ссылка Telegram Прокси открыта и скопирована.", LogLevel.Info);
                }
                else
                {
                    notice = "Ссылка tg:// скопирована — вставьте её в Telegram.";
                    noticeOk = true;
                }
            }
            else if (choice == 2)
            {
                string link = _cfg.BuildTgLink();
                bool copied = await CopyTextToClipboardAsync(link).ConfigureAwait(false);
                notice = copied
                    ? $"Скопировано: {link}"
                    : $"Ссылка: {link}";
                noticeOk = copied;
                if (copied) Log("Ссылка Telegram Прокси скопирована.", LogLevel.Success);
            }
            else if (choice == 3)
            {
                _cfg.TgAutoStart = !_cfg.TgAutoStart;
                _cfg.Save();

                (bool ok, string msg) = await _tgManager.SyncAutostartAsync(_cfg.TgAutoStart).ConfigureAwait(false);
                Log(msg, ok ? LogLevel.Info : LogLevel.Warning);
                notice = msg;
                noticeOk = ok;
            }
            else if (choice == 4)
            {
                string? rawPort = PromptInputLine(
                    "ПОРТ TELEGRAM ПРОКСИ",
                    "Введите порт (1..65535, стандартно 1443)",
                    _cfg.TgPort.ToString());
                if (rawPort != null)
                {
                    if (int.TryParse(rawPort.Trim(), out int newPort) && newPort is >= 1 and <= 65535)
                    {
                        _cfg.TgPort = newPort;
                        _cfg.Save();
                        (bool ok, string msg) = (_cfg.TgAutoStart && _cfg.TgEnabled)
                            ? (st.ServiceRunning
                                ? await _tgManager.RestartIfRunningAsync(_cfg).ConfigureAwait(false)
                                : await _tgManager.StartAsync(_cfg).ConfigureAwait(false))
                            : await _tgManager.RestartIfRunningAsync(_cfg).ConfigureAwait(false);
                        notice = $"Порт {newPort}: {msg}";
                        noticeOk = ok;
                        Log(notice, ok ? LogLevel.Success : LogLevel.Warning);
                    }
                    else
                    {
                        notice = "Некорректный порт: укажите число от 1 до 65535.";
                        noticeOk = false;
                    }
                }
            }
        }
    }

    private static string? PromptInputLine(string title, string hint, string initialValue)
    {
        Console.Write(Ansi.ClearScreen);
        Console.WriteLine();
        Console.WriteLine($"  {Ansi.Accent}{Ansi.Bold}{title}{Ansi.Reset}");
        Console.WriteLine($"  {Ansi.Muted}{hint}{Ansi.Reset}");
        Console.WriteLine($"  {Ansi.Line}{new string('─', 68)}{Ansi.Reset}");
        Console.WriteLine();
        Console.Write($"  {Ansi.Accent}❯ {Ansi.Reset}");

        var sb = new StringBuilder(initialValue ?? string.Empty);
        Console.Write(sb.ToString());
        try { Console.CursorVisible = true; } catch { }

        try
        {
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Escape)
                {
                    return null;
                }

                if (key.Key == ConsoleKey.Enter)
                {
                    return sb.ToString();
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0)
                    {
                        sb.Remove(sb.Length - 1, 1);
                        Console.Write("\b \b");
                    }
                    continue;
                }

                if (!char.IsControl(key.KeyChar))
                {
                    sb.Append(key.KeyChar);
                    Console.Write(key.KeyChar);
                }
            }
        }
        finally
        {
            try { Console.CursorVisible = false; } catch { }
        }
    }

    private static async Task<bool> CopyTextToClipboardAsync(string text)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "clip.exe",
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardInputEncoding = new UTF8Encoding(false)
                }
            };
            if (!proc.Start())
            {
                return false;
            }

            await proc.StandardInput.WriteAsync(text).ConfigureAwait(false);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync().ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void AppendFrameLine(StringBuilder sb, string content)
    {
        sb.Append(content).Append(Ansi.ClearLine).AppendLine();
    }

    private async Task<bool> UpdatesScreenAsync()
    {
        UpdateCheckOutcome? flowseal = null;
        UpdateCheckOutcome? core = null;
        UpdateCheckOutcome? tgProxy = null;
        UpdateCheckOutcome? app = null;

        bool busyFlowseal = true;
        bool busyCore = true;
        bool busyTgProxy = true;
        bool busyApp = true;
        string? customFlowsealMsg = null;
        string? customCoreMsg = null;
        string? customTgProxyMsg = null;
        string? customAppMsg = null;

        var stateLock = new object();
        bool dirty = true;
        int selected = 0;

        void StartCheckAll()
        {
            lock (stateLock)
            {
                busyFlowseal = true;
                busyCore = true;
                busyTgProxy = true;
                busyApp = true;
                customFlowsealMsg = null;
                customCoreMsg = null;
                customTgProxyMsg = null;
                customAppMsg = null;
                dirty = true;
            }

            _ = Task.Run(async () =>
            {
                UpdateCheckOutcome res = await UpdatesService.CheckFlowsealAsync(_cfg.InstalledFlowsealVersion).ConfigureAwait(false);
                lock (stateLock) { flowseal = res; busyFlowseal = false; dirty = true; }
            });

            _ = Task.Run(async () =>
            {
                bool useV2 = _engine.IsCurrentEngineV2();
                string coreVer = useV2 ? _cfg.InstalledCore2Version : _cfg.InstalledCoreVersion;
                UpdateCheckOutcome res = await UpdatesService.CheckCoreAsync(coreVer, useV2).ConfigureAwait(false);
                lock (stateLock) { core = res; busyCore = false; dirty = true; }
            });

            _ = Task.Run(async () =>
            {
                UpdateCheckOutcome res = await UpdatesService.CheckTgProxyAsync(_cfg.InstalledTgProxyVersion).ConfigureAwait(false);
                lock (stateLock) { tgProxy = res; busyTgProxy = false; dirty = true; }
            });

            _ = Task.Run(async () =>
            {
                UpdateCheckOutcome res = await UpdatesService.CheckAppUpdateAsync().ConfigureAwait(false);
                lock (stateLock) { app = res; busyApp = false; dirty = true; }
            });
        }

        StartCheckAll();

        Console.Write(Ansi.ClearScreen);
        try { Console.CursorVisible = false; } catch { }

        int spinnerIdx = 0;
        char[] spinnerChars = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏'];

        try
        {
            while (true)
            {
                bool shouldDraw;
                bool anyBusy;
                lock (stateLock)
                {
                    anyBusy = busyFlowseal || busyCore || busyTgProxy || busyApp;
                    shouldDraw = dirty || anyBusy;
                    dirty = false;
                }

                if (shouldDraw)
                {
                    string frame = RenderUpdatesFrame(
                        stateLock,
                        flowseal, core, tgProxy, app,
                        busyFlowseal, busyCore, busyTgProxy, busyApp,
                        customFlowsealMsg, customCoreMsg, customTgProxyMsg, customAppMsg,
                        selected,
                        spinnerChars[spinnerIdx % spinnerChars.Length]);
                    Console.Write($"\x1b[?2026h{Ansi.Home}{frame}{Ansi.ClearToEnd}\x1b[?2026l");
                }

                if (Console.IsInputRedirected)
                {
                    return false;
                }

                if (Console.KeyAvailable)
                {
                    ConsoleKeyInfo key = Console.ReadKey(true);
                    if (key.Key == ConsoleKey.Escape) return false;

                    if (key.Key == ConsoleKey.UpArrow)
                    {
                        selected = (selected - 1 + 6) % 6;
                        lock (stateLock) { dirty = true; }
                        continue;
                    }

                    if (key.Key == ConsoleKey.DownArrow)
                    {
                        selected = (selected + 1) % 6;
                        lock (stateLock) { dirty = true; }
                        continue;
                    }

                    if (key.Key == ConsoleKey.Enter)
                    {
                        if (selected == 5) return false;

                        if (selected == 4)
                        {
                            StartCheckAll();
                            continue;
                        }

                        if (selected == 0 && !busyFlowseal)
                        {
                            bool hasUpdate = flowseal?.HasUpdate == true;
                            if (hasUpdate)
                            {
                                lock (stateLock) { busyFlowseal = true; customFlowsealMsg = "Скачивание стратегий и списков..."; dirty = true; }
                                string frame = RenderUpdatesFrame(stateLock, flowseal, core, tgProxy, app, busyFlowseal, busyCore, busyTgProxy, busyApp, customFlowsealMsg, customCoreMsg, customTgProxyMsg, customAppMsg, selected, spinnerChars[spinnerIdx % spinnerChars.Length]);
                                Console.Write($"\x1b[?2026h{Ansi.Home}{frame}{Ansi.ClearToEnd}\x1b[?2026l");

                                (bool ok, string? newVer, string msg) = await UpdatesService.UpdateFlowsealAsync(_engine, Log).ConfigureAwait(false);
                                if (ok && !string.IsNullOrEmpty(newVer))
                                {
                                    _cfg.InstalledFlowsealVersion = newVer;
                                    _cfg.Save();
                                    _engine.GenerateFlowsealBatchFiles(_cfg);
                                    ZapretStatus st = await _engine.GetStatusAsync().ConfigureAwait(false);
                                    if (st.ServiceRunning || st.WinwsRunning)
                                    {
                                        await _engine.StartAsync(_cfg, asService: true).ConfigureAwait(false);
                                    }
                                    flowseal = new UpdateCheckOutcome(true, false, newVer, newVer, $"Установлена последняя версия ({newVer})", flowseal?.ReleaseUrl);
                                    lock (stateLock) { busyCore = true; dirty = true; }
                                    _ = Task.Run(async () =>
                                    {
                                        bool useV2 = _engine.IsCurrentEngineV2();
                                        string coreVer = useV2 ? _cfg.InstalledCore2Version : _cfg.InstalledCoreVersion;
                                        UpdateCheckOutcome res = await UpdatesService.CheckCoreAsync(coreVer, useV2).ConfigureAwait(false);
                                        lock (stateLock) { core = res; busyCore = false; dirty = true; }
                                    });
                                }
                                lock (stateLock) { busyFlowseal = false; customFlowsealMsg = ok ? null : msg; dirty = true; }
                                SetBanner(msg, ok);
                            }
                            else
                            {
                                lock (stateLock) { busyFlowseal = true; customFlowsealMsg = null; dirty = true; }
                                _ = Task.Run(async () =>
                                {
                                    UpdateCheckOutcome res = await UpdatesService.CheckFlowsealAsync(_cfg.InstalledFlowsealVersion).ConfigureAwait(false);
                                    lock (stateLock) { flowseal = res; busyFlowseal = false; dirty = true; }
                                });
                            }
                            continue;
                        }

                        if (selected == 1 && !busyCore)
                        {
                            bool hasUpdate = core?.HasUpdate == true;
                            if (hasUpdate)
                            {
                                lock (stateLock) { busyCore = true; customCoreMsg = "Загрузка и замена winws / WinDivert..."; dirty = true; }
                                string frame = RenderUpdatesFrame(stateLock, flowseal, core, tgProxy, app, busyFlowseal, busyCore, busyTgProxy, busyApp, customFlowsealMsg, customCoreMsg, customTgProxyMsg, customAppMsg, selected, spinnerChars[spinnerIdx % spinnerChars.Length]);
                                Console.Write($"\x1b[?2026h{Ansi.Home}{frame}{Ansi.ClearToEnd}\x1b[?2026l");

                                (bool ok, string? newVer, string msg) = await UpdatesService.UpdateCoreAsync(_engine, _cfg, Log).ConfigureAwait(false);
                                if (ok && !string.IsNullOrEmpty(newVer))
                                {
                                    core = new UpdateCheckOutcome(true, false, newVer, newVer, $"Установлена последняя версия ({newVer})", core?.ReleaseUrl);
                                }
                                lock (stateLock) { busyCore = false; customCoreMsg = ok ? null : msg; dirty = true; }
                                SetBanner(msg, ok);
                            }
                            else
                            {
                                lock (stateLock) { busyCore = true; customCoreMsg = null; dirty = true; }
                                _ = Task.Run(async () =>
                                {
                                    bool useV2 = _engine.IsCurrentEngineV2();
                                    string coreVer = useV2 ? _cfg.InstalledCore2Version : _cfg.InstalledCoreVersion;
                                    UpdateCheckOutcome res = await UpdatesService.CheckCoreAsync(coreVer, useV2).ConfigureAwait(false);
                                    lock (stateLock) { core = res; busyCore = false; dirty = true; }
                                });
                            }
                            continue;
                        }

                        if (selected == 2 && !busyTgProxy)
                        {
                            if (tgProxy.HasValue && tgProxy.Value.HasUpdate && !string.IsNullOrWhiteSpace(tgProxy.Value.ReleaseUrl))
                            {
                                try
                                {
                                    Process.Start(new ProcessStartInfo(tgProxy.Value.ReleaseUrl) { UseShellExecute = true });
                                }
                                catch { }
                            }

                            lock (stateLock) { busyTgProxy = true; customTgProxyMsg = null; dirty = true; }
                            _ = Task.Run(async () =>
                            {
                                UpdateCheckOutcome res = await UpdatesService.CheckTgProxyAsync(_cfg.InstalledTgProxyVersion).ConfigureAwait(false);
                                lock (stateLock) { tgProxy = res; busyTgProxy = false; dirty = true; }
                            });
                            continue;
                        }

                        if (selected == 3 && !busyApp)
                        {
                            if (app.HasValue && app.Value.HasUpdate)
                            {
                                UpdateCheckOutcome curApp = app.Value;
                                if (!string.IsNullOrWhiteSpace(curApp.AssetDownloadUrl))
                                {
                                    Console.Write(Ansi.ClearScreen);
                                    Console.WriteLine();
                                    Console.WriteLine($"  {Ansi.Accent}{Ansi.Bold}ОБНОВЛЕНИЕ ZAPRET FK{Ansi.Reset}");
                                    Console.WriteLine($"  {Ansi.Muted}Текущая: {UpdatesService.CurrentAppVersion}  ->  Новая: {curApp.LatestVersion}{Ansi.Reset}");
                                    int ans = PickYesNo(
                                        $"Установить обновление {curApp.LatestVersion}?",
                                        "Да, скачать и перезапустить",
                                        "Нет, отмена");
                                    if (ans == 0)
                                    {
                                        lock (stateLock) { busyApp = true; customAppMsg = "Скачивание обновления..."; dirty = true; }
                                        Console.Write(Ansi.ClearScreen);
                                        string frame = RenderUpdatesFrame(stateLock, flowseal, core, tgProxy, app, busyFlowseal, busyCore, busyTgProxy, busyApp, customFlowsealMsg, customCoreMsg, customTgProxyMsg, customAppMsg, selected, spinnerChars[spinnerIdx % spinnerChars.Length]);
                                        Console.Write($"\x1b[?2026h{Ansi.Home}{frame}{Ansi.ClearToEnd}\x1b[?2026l");

                                        (bool ok, string msg) = await UpdatesService.DownloadAndScheduleAppUpdateAsync(curApp, _engine, Log).ConfigureAwait(false);
                                        if (ok)
                                        {
                                            return true;
                                        }
                                        lock (stateLock) { busyApp = false; customAppMsg = msg; dirty = true; }
                                        SetBanner(msg, false);
                                    }
                                    Console.Write(Ansi.ClearScreen);
                                    lock (stateLock) { dirty = true; }
                                }
                                else if (!string.IsNullOrWhiteSpace(curApp.ReleaseUrl))
                                {
                                    try
                                    {
                                        Process.Start(new ProcessStartInfo(curApp.ReleaseUrl) { UseShellExecute = true });
                                    }
                                    catch { }
                                }
                            }
                            else
                            {
                                lock (stateLock) { busyApp = true; customAppMsg = null; dirty = true; }
                                _ = Task.Run(async () =>
                                {
                                    UpdateCheckOutcome res = await UpdatesService.CheckAppUpdateAsync().ConfigureAwait(false);
                                    lock (stateLock) { app = res; busyApp = false; dirty = true; }
                                });
                            }
                            continue;
                        }
                    }
                }

                spinnerIdx++;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        finally
        {
            try { Console.CursorVisible = true; } catch { }
        }
    }

    private string RenderUpdatesFrame(
        object stateLock,
        UpdateCheckOutcome? flowseal,
        UpdateCheckOutcome? core,
        UpdateCheckOutcome? tgProxy,
        UpdateCheckOutcome? app,
        bool busyFlowseal,
        bool busyCore,
        bool busyTgProxy,
        bool busyApp,
        string? customFlowsealMsg,
        string? customCoreMsg,
        string? customTgProxyMsg,
        string? customAppMsg,
        int selected,
        char spin)
    {
        UpdateCheckOutcome? f, c, tp, a;
        bool bf, bc, btp, ba;
        string? cfMsg, ccMsg, ctpMsg, caMsg;
        lock (stateLock)
        {
            f = flowseal; c = core; tp = tgProxy; a = app;
            bf = busyFlowseal; bc = busyCore; btp = busyTgProxy; ba = busyApp;
            cfMsg = customFlowsealMsg; ccMsg = customCoreMsg; ctpMsg = customTgProxyMsg; caMsg = customAppMsg;
        }

        string FormatStatus(UpdateCheckOutcome? outcome, bool busy, string? customMsg, string defVer)
        {
            if (busy) return $"{Ansi.Accent}{spin} {customMsg ?? "Проверка..."}{Ansi.Reset}";
            if (!string.IsNullOrEmpty(customMsg)) return $"{Ansi.Warn}{customMsg}{Ansi.Reset}";
            if (!outcome.HasValue) return $"{Ansi.Muted}Установлена версия ({defVer}){Ansi.Reset}";
            if (outcome.Value.HasUpdate) return $"{Ansi.Ok}● {outcome.Value.StatusText}  [Enter — обновить]{Ansi.Reset}";
            if (!outcome.Value.Success) return $"{Ansi.Warn}{outcome.Value.StatusText}{Ansi.Reset}";
            return $"{Ansi.Muted}{outcome.Value.StatusText}{Ansi.Reset}";
        }

        var sb = new StringBuilder();
        sb.AppendLine(Ansi.ClearLine);
        AppendFrameLine(sb, $"  {Ansi.Accent}{Ansi.Bold}КОМПОНЕНТЫ И ОБНОВЛЕНИЯ{Ansi.Reset}");
        AppendFrameLine(sb, $"  {Ansi.Muted}Проверка и установка обновлений с GitHub{Ansi.Reset}");
        AppendFrameLine(sb, $"  {Ansi.Line}{new string('─', 74)}{Ansi.Reset}");
        AppendFrameLine(sb, string.Empty);

        void AppendModule(int idx, string title, string statusLine)
        {
            string head = idx == selected
                ? $"  {Ansi.Accent}{Ansi.Bold}❯ {title}{Ansi.Reset}"
                : $"    {Ansi.Text}{title}{Ansi.Reset}";
            AppendFrameLine(sb, head);
            AppendFrameLine(sb, $"    {statusLine}");
            AppendFrameLine(sb, string.Empty);
        }

        AppendModule(0, "Основной Zapret (Flowseal)", FormatStatus(f, bf, cfMsg, UpdatesService.DefaultFlowsealVersion));
        bool isV2Core = _engine.IsCurrentEngineV2();
        AppendModule(1, isV2Core ? "Ядро Zapret 2 (winws2 / WinDivert)" : "Ядро Zapret (winws / WinDivert)",
            FormatStatus(c, bc, ccMsg, isV2Core ? UpdatesService.DefaultCore2Version : UpdatesService.DefaultCoreVersion));
        AppendModule(2, "Telegram Прокси (TgWsProxy)", FormatStatus(tp, btp, ctpMsg, UpdatesService.DefaultTgProxyVersion));
        AppendModule(3, "Приложение Zapret FK", FormatStatus(a, ba, caMsg, UpdatesService.CurrentAppVersion));

        AppendFrameLine(sb, $"  {Ansi.Line}{new string('─', 74)}{Ansi.Reset}");
        AppendFrameLine(sb, selected == 4
            ? $"  {Ansi.Accent}{Ansi.Bold}❯ Проверить все обновления{Ansi.Reset}"
            : $"    {Ansi.Text}Проверить все обновления{Ansi.Reset}");
        AppendFrameLine(sb, selected == 5
            ? $"  {Ansi.Accent}{Ansi.Bold}❯ Назад{Ansi.Reset}"
            : $"    {Ansi.Muted}Назад{Ansi.Reset}");

        AppendFrameLine(sb, string.Empty);
        sb.Append($"  {Ansi.Muted}↑/↓ Выбор   Enter Проверить / Обновить   Esc Назад{Ansi.Reset}{Ansi.ClearLine}");
        return sb.ToString();
    }

    public void Dispose()
    {
        _engine.Dispose();
    }
}
