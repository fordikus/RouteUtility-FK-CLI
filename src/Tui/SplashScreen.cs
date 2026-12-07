using System;
using System.Text;
using System.Threading;
using ZapretFK.Cli.Core;

namespace ZapretFK.Cli.Tui;

/// <summary>
/// Smooth pixel-drop startup animation: builds the closed/open pixel lock logo matching Zapret state.
/// </summary>
public static class SplashScreen
{
    public static void Play(CliConfig cfg, bool isOpen = false)
    {
        if (Console.IsOutputRedirected || Console.IsInputRedirected) return;

        string fullTitle = $"ZAPRET FK CLI {UpdatesService.CurrentAppVersion.TrimStart('v', 'V')}";
        string[] steps =
        [
            "Инициализация...",
            $"Стратегия: {cfg.ActiveStrategy}",
            "Готово"
        ];
        string[] spinners = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

        try { Console.CursorVisible = false; } catch { }
        Console.Write(Ansi.ClearScreen);
        // Allow newly spawned Windows Terminal window to finish initial paint before animating
        Thread.Sleep(70);

        try
        {
            const int totalFrames = 38;
            for (int tick = 0; tick < totalFrames; tick++)
            {
                double progress = tick * 0.62;
                int shimmer = tick >= 26 ? (tick - 26) : -1;
                string[] logo = PixelLogo.RenderDropLines(progress, shimmer, isOpen);

                int revealLen = Math.Min(fullTitle.Length, (int)Math.Floor(tick * 0.85));
                string titleShown = fullTitle[..revealLen];

                int ruleLen = Math.Min(64, Math.Max(4, (int)Math.Round((tick / 30.0) * 64.0)));
                string statusLine = tick < 13 ? steps[0] : (tick < 28 ? steps[1] : steps[2]);
                string spinner = spinners[(tick / 2) % spinners.Length];

                var sb = new StringBuilder("\x1b[?2026h");
                sb.Append(Ansi.Home);
                sb.AppendLine(Ansi.ClearLine);
                sb.AppendLine($"   {logo[0]}     {Ansi.Accent}{Ansi.Bold}{titleShown}{Ansi.Reset}{Ansi.ClearLine}");
                sb.AppendLine($"   {logo[1]}{Ansi.ClearLine}");
                sb.AppendLine($"   {logo[2]}{Ansi.ClearLine}");
                sb.AppendLine($"   {logo[3]}     {Ansi.Muted}{cfg.ActiveStrategy}{Ansi.Reset}{Ansi.ClearLine}");
                sb.AppendLine($"   {logo[4]}     {Ansi.Muted}{statusLine} {Ansi.Accent}{spinner}{Ansi.Reset}{Ansi.ClearLine}");
                sb.AppendLine($"   {logo[5]}{Ansi.ClearLine}");
                sb.AppendLine(Ansi.ClearLine);
                sb.AppendLine($"  {Ansi.Line}{new string('─', ruleLen)}{Ansi.Reset}{Ansi.ClearLine}");
                sb.Append("\x1b[?2026l");

                Console.Write(sb.ToString());

                if (Console.KeyAvailable)
                {
                    while (Console.KeyAvailable) Console.ReadKey(true);
                    break;
                }

                Thread.Sleep(24);
            }
        }
        finally
        {
            Console.Write(Ansi.Reset);
            try { Console.CursorVisible = true; } catch { }
        }
    }
}
