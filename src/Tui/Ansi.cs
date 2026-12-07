using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ZapretFK.Cli.Tui;

public static class Ansi
{
    public const string Reset = "\x1b[0m";
    public const string Bold = "\x1b[1m";
    public const string ClearLine = "\x1b[K";
    public const string ClearScreen = "\x1b[2J\x1b[3J\x1b[H";
    public const string Home = "\x1b[H";
    public const string ClearToEnd = "\x1b[J";
    public const string EnterAltScreen = "\x1b[?1049h";
    public const string ExitAltScreen = "\x1b[?1049l";

    // Calm Antigravity-CLI-inspired palette
    public static readonly string Accent = Rgb(76, 154, 255);     // calm blue (#4C9AFF)
    public static readonly string Text = Rgb(230, 237, 243);      // clean light gray/white
    public static readonly string Muted = Rgb(139, 148, 158);     // muted gray (#8B949E)
    public static readonly string Line = Rgb(68, 76, 86);         // subtle divider (#444C56)
    public static readonly string Ok = Rgb(63, 185, 80);          // calm green (#3FB950)
    public static readonly string Warn = Rgb(210, 153, 34);       // calm amber (#D29922)
    public static readonly string Err = Rgb(248, 81, 73);         // calm red (#F85149)

    public static string Rgb(int r, int g, int b) => $"\x1b[38;2;{r};{g};{b}m";
    public static string BgRgb(int r, int g, int b) => $"\x1b[48;2;{r};{g};{b}m";

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    public static void InitConsole()
    {
        try
        {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
        }

        try
        {
            const int STD_OUTPUT_HANDLE = -11;
            const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
            IntPtr handle = GetStdHandle(STD_OUTPUT_HANDLE);
            if (handle != IntPtr.Zero && GetConsoleMode(handle, out uint mode))
            {
                SetConsoleMode(handle, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Truncates a string to at most maxVisibleChars display columns without breaking ANSI escape sequences.
    /// </summary>
    public static string TruncateVisible(string? input, int maxVisibleChars)
    {
        if (string.IsNullOrEmpty(input) || maxVisibleChars <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        int visible = 0;
        bool hasAnsi = false;
        bool truncated = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '\x1b' && i + 1 < input.Length && input[i + 1] == '[')
            {
                hasAnsi = true;
                int end = i + 2;
                while (end < input.Length && input[end] is not (>= '@' and <= '~'))
                {
                    end++;
                }
                if (end < input.Length)
                {
                    sb.Append(input, i, end - i + 1);
                    i = end;
                    continue;
                }
            }

            if (char.IsControl(c))
            {
                continue;
            }

            if (visible >= maxVisibleChars)
            {
                truncated = true;
                break;
            }

            sb.Append(c);
            visible++;
        }

        if (truncated && hasAnsi)
        {
            sb.Append(Reset);
        }

        return sb.ToString();
    }
}
