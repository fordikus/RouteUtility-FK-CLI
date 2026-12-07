using System;
using System.Text;

namespace ZapretFK.Cli.Tui;

/// <summary>
/// Renders the compact half-block pixel lock logo (open when Zapret is running, closed when stopped).
/// </summary>
public static class PixelLogo
{
    // 12 rows x 14 cols -> renders as 6 terminal lines using half-blocks (▀ / ▄ / █)
    // 'S' = silver-gray shackle, '#' = aqua-cyan body, '.' = transparent
    private static readonly string[] OpenLockMask =
    [
        "....SSSSSS....",
        "...SS....SS...",
        "...SS....SS...",
        ".........SS...",
        ".........SS...",
        "...########...",
        "..##########..",
        "..####..####..",
        "..####..####..",
        "..####..####..",
        "..##########..",
        "...########..."
    ];

    private static readonly string[] ClosedLockMask =
    [
        "..............",
        "....SSSSSS....",
        "...SS....SS...",
        "...SS....SS...",
        "...SS....SS...",
        "...########...",
        "..##########..",
        "..####..####..",
        "..####..####..",
        "..####..####..",
        "..##########..",
        "...########..."
    ];

    private static readonly string[] BodyOnlyMask =
    [
        "..............",
        "..............",
        "..............",
        "..............",
        "..............",
        "...########...",
        "..##########..",
        "..####..####..",
        "..####..####..",
        "..####..####..",
        "..##########..",
        "...########..."
    ];

    /// <summary>
    /// Sub-pixel smooth latch interpolation: openProgress = 0.0 (closed) .. 1.0 (open).
    /// Produces fluid ~50 FPS vertical lift of the shackle without jarring 2-frame jumps.
    /// </summary>
    public static string[] RenderSmoothLatch(double openProgress, int shackleFlash = 0)
    {
        double t = Math.Clamp(openProgress, 0.0, 1.0);
        // Vertical lift: closed sits at yOffset=0 (rows 1..4), open lifts smoothly to yOffset=-1 (rows 0..3)
        double yShift = -t;
        // Left leg lifts cleanly out of the body once unlock begins (row 4 disappears by t=1.0 while row 3 stays solid)
        double leftCutY = 4.2 - t * 1.0;

        const int rows = 12;
        const int cols = 14;
        int termRows = rows / 2;
        var result = new string[termRows];

        for (int tr = 0; tr < termRows; tr++)
        {
            int rTop = tr * 2;
            int rBot = tr * 2 + 1;
            var sb = new StringBuilder();

            for (int c = 0; c < cols; c++)
            {
                (bool on1, int r1, int g1, int b1) = SampleSmoothPixel(rTop, c, yShift, leftCutY, t, shackleFlash);
                (bool on2, int r2, int g2, int b2) = SampleSmoothPixel(rBot, c, yShift, leftCutY, t, shackleFlash);

                if (!on1 && !on2)
                {
                    sb.Append(' ');
                    continue;
                }

                if (on1 && on2)
                {
                    if (r1 == r2 && g1 == g2 && b1 == b2)
                    {
                        sb.Append(Ansi.Rgb(r1, g1, b1)).Append('█').Append(Ansi.Reset);
                    }
                    else
                    {
                        sb.Append(Ansi.Rgb(r1, g1, b1)).Append(Ansi.BgRgb(r2, g2, b2)).Append('▀').Append(Ansi.Reset);
                    }
                }
                else if (on1)
                {
                    sb.Append(Ansi.Rgb(r1, g1, b1)).Append('▀').Append(Ansi.Reset);
                }
                else
                {
                    sb.Append(Ansi.Rgb(r2, g2, b2)).Append('▄').Append(Ansi.Reset);
                }
            }

            result[tr] = sb.ToString();
        }

        return result;
    }

    private static (bool On, int R, int G, int B) SampleSmoothPixel(
        int row,
        int col,
        double yShift,
        double leftCutY,
        double openProgress,
        int shackleFlash)
    {
        if (row >= 5 && BodyOnlyMask[row][col] == '#')
        {
            (int bodyR, int bodyG, int bodyB) = GetPixelColor(row, col, '#', shimmerOffset: -1);
            return (true, bodyR, bodyG, bodyB);
        }

        if (row > 4)
        {
            return (false, 0, 0, 0);
        }

        // Compute sub-pixel alpha of the closed shackle shifted upward by yShift (-1..0)
        double alpha = 0.0;
        double srcRow = row - yShift; // between row and row+1

        // Sample two nearest source rows for smooth vertical linear interpolation
        int r0 = (int)Math.Floor(srcRow);
        int r1 = r0 + 1;
        double frac = srcRow - r0;

        bool s0 = IsClosedShackleAt(r0, col) && !(col <= 4 && r0 > leftCutY);
        bool s1 = IsClosedShackleAt(r1, col) && !(col <= 4 && r1 > leftCutY);
        alpha = (s0 ? (1.0 - frac) : 0.0) + (s1 ? frac : 0.0);

        // Right leg (cols 9..10) stays anchored into body row 4 while shackle is raised
        if (col is 9 or 10 && row == 4)
        {
            alpha = Math.Max(alpha, 1.0);
        }

        if (alpha < 0.14)
        {
            return (false, 0, 0, 0);
        }

        (int sr, int sg, int sb) = GetPixelColor(row, col, 'S', shimmerOffset: -1, flashBoost: shackleFlash);
        // Blend partial edge pixels cleanly toward dark terminal background (#14161A)
        const double bgR = 20.0;
        const double bgG = 22.0;
        const double bgB = 26.0;
        int rr = (int)Math.Round(bgR + (sr - bgR) * alpha);
        int gg = (int)Math.Round(bgG + (sg - bgG) * alpha);
        int bb = (int)Math.Round(bgB + (sb - bgB) * alpha);
        return (true, rr, gg, bb);
    }

    private static bool IsClosedShackleAt(int r, int c)
    {
        if (r < 0 || r >= ClosedLockMask.Length || c < 0 || c >= 14) return false;
        return ClosedLockMask[r][c] == 'S';
    }

    public static string[] RenderLines(int shimmerOffset = -1, int revealRows = 12, bool isOpen = false)
    {
        string[] mask = isOpen ? OpenLockMask : ClosedLockMask;
        return RenderLinesFromMask(mask, shimmerOffset, revealRows, flashBoost: 0);
    }

    private static string[] RenderLinesFromMask(string[] mask, int shimmerOffset, int revealRows, int flashBoost)
    {
        int rows = mask.Length;
        int cols = mask[0].Length;
        int termRows = rows / 2;
        var result = new string[termRows];

        for (int tr = 0; tr < termRows; tr++)
        {
            int rTop = tr * 2;
            int rBot = tr * 2 + 1;
            var sb = new StringBuilder();

            for (int c = 0; c < cols; c++)
            {
                char chTop = rTop < revealRows ? mask[rTop][c] : '.';
                char chBot = rBot < revealRows ? mask[rBot][c] : '.';
                bool topOn = chTop != '.';
                bool botOn = chBot != '.';

                if (!topOn && !botOn)
                {
                    sb.Append(' ');
                    continue;
                }

                (int r1, int g1, int b1) = topOn ? GetPixelColor(rTop, c, chTop, shimmerOffset, flashBoost) : default;
                (int r2, int g2, int b2) = botOn ? GetPixelColor(rBot, c, chBot, shimmerOffset, flashBoost) : default;

                if (topOn && botOn)
                {
                    if (r1 == r2 && g1 == g2 && b1 == b2)
                    {
                        sb.Append(Ansi.Rgb(r1, g1, b1)).Append('█').Append(Ansi.Reset);
                    }
                    else
                    {
                        sb.Append(Ansi.Rgb(r1, g1, b1)).Append(Ansi.BgRgb(r2, g2, b2)).Append('▀').Append(Ansi.Reset);
                    }
                }
                else if (topOn)
                {
                    sb.Append(Ansi.Rgb(r1, g1, b1)).Append('▀').Append(Ansi.Reset);
                }
                else
                {
                    sb.Append(Ansi.Rgb(r2, g2, b2)).Append('▄').Append(Ansi.Reset);
                }
            }

            result[tr] = sb.ToString();
        }

        return result;
    }

    /// <summary>
    /// Smooth pixel-drop startup frame: lock pixels rain down and lock bottom-to-top into half-blocks.
    /// </summary>
    public static string[] RenderDropLines(double progress, int shimmerOffset = -1, bool isOpen = false)
    {
        string[] mask = isOpen ? OpenLockMask : ClosedLockMask;
        int rows = mask.Length;
        int cols = mask[0].Length;
        int termRows = rows / 2;
        var result = new string[termRows];

        for (int tr = 0; tr < termRows; tr++)
        {
            int rTop = tr * 2;
            int rBot = tr * 2 + 1;
            var sb = new StringBuilder();

            for (int c = 0; c < cols; c++)
            {
                char chTop = mask[rTop][c];
                char chBot = mask[rBot][c];
                bool tMaskOn = chTop != '.';
                bool bMaskOn = chBot != '.';

                if (!tMaskOn && !bMaskOn)
                {
                    sb.Append(' ');
                    continue;
                }

                double colDelay = ((c * 5 + 3) % 6) * 0.85;
                double dTop = (colDelay + (11.0 - rTop) * 1.1) - progress;
                double dBot = (colDelay + (11.0 - rBot) * 1.1) - progress;
                bool tLanded = tMaskOn && dTop <= 0.0;
                bool bLanded = bMaskOn && dBot <= 0.0;

                if (tLanded || bLanded)
                {
                    (int r1, int g1, int b1) = tLanded ? GetSettledColor(rTop, c, chTop, dTop, shimmerOffset) : default;
                    (int r2, int g2, int b2) = bLanded ? GetSettledColor(rBot, c, chBot, dBot, shimmerOffset) : default;

                    if (tLanded && bLanded)
                    {
                        if (r1 == r2 && g1 == g2 && b1 == b2)
                        {
                            sb.Append(Ansi.Rgb(r1, g1, b1)).Append('█').Append(Ansi.Reset);
                        }
                        else
                        {
                            sb.Append(Ansi.Rgb(r1, g1, b1)).Append(Ansi.BgRgb(r2, g2, b2)).Append('▀').Append(Ansi.Reset);
                        }
                    }
                    else if (tLanded)
                    {
                        sb.Append(Ansi.Rgb(r1, g1, b1)).Append('▀').Append(Ansi.Reset);
                    }
                    else
                    {
                        sb.Append(Ansi.Rgb(r2, g2, b2)).Append('▄').Append(Ansi.Reset);
                    }
                    continue;
                }

                double minD = Math.Min(tMaskOn ? dTop : 99.0, bMaskOn ? dBot : 99.0);
                if (minD > 3.8)
                {
                    sb.Append(' ');
                    continue;
                }

                char kind = tMaskOn ? chTop : chBot;
                double fade = 1.0 - Math.Clamp(minD / 3.8, 0.0, 1.0);
                char trail = minD < 1.6 ? '▫' : '·';

                if (kind == 'S')
                {
                    int v = (int)Math.Round(80 + 120 * fade);
                    sb.Append(Ansi.Rgb(v, v + 5, v + 10)).Append(trail).Append(Ansi.Reset);
                }
                else
                {
                    int gr = (int)Math.Round(28 + 38 * fade);
                    int gg = (int)Math.Round(95 + 115 * fade);
                    int gb = (int)Math.Round(135 + 110 * fade);
                    sb.Append(Ansi.Rgb(gr, gg, gb)).Append(trail).Append(Ansi.Reset);
                }
            }

            result[tr] = sb.ToString();
        }

        return result;
    }

    private static (int R, int G, int B) GetSettledColor(int r, int c, char kind, double diff, int shimmerOffset)
    {
        (int red, int green, int blue) = GetPixelColor(r, c, kind, shimmerOffset);
        if (diff > -3.5)
        {
            int glow = (int)Math.Round(45.0 * Math.Exp(diff * 0.65));
            red = Math.Min(255, red + glow);
            green = Math.Min(255, green + glow);
            blue = Math.Min(255, blue + (int)(glow * 0.85));
        }
        return (red, green, blue);
    }

    private static (int R, int G, int B) GetPixelColor(int r, int c, char kind, int shimmerOffset, int flashBoost = 0)
    {
        int red;
        int green;
        int blue;

        if (kind == 'S')
        {
            // Metallic silver-gray shackle
            double ts = Math.Clamp((r + c * 0.45) / 10.0, 0.0, 1.0);
            red = (int)Math.Round(228 - 72 * ts);
            green = (int)Math.Round(233 - 70 * ts);
            blue = (int)Math.Round(240 - 65 * ts);
            if (flashBoost > 0)
            {
                red = Math.Min(255, red + flashBoost);
                green = Math.Min(255, green + flashBoost);
                blue = Math.Min(255, blue + flashBoost);
            }
        }
        else
        {
            // Bright aqua-cyan -> sky-blue gradient body
            double t = Math.Clamp(((r - 5) + c * 0.65) / 14.5, 0.0, 1.0);
            red = (int)Math.Round(72 + (24 - 72) * t);
            green = (int)Math.Round(240 + (144 - 240) * t);
            blue = 255;
            if (flashBoost > 0)
            {
                red = Math.Min(255, red + flashBoost);
                green = Math.Min(255, green + (int)Math.Round(flashBoost * 0.5));
            }
        }

        if (shimmerOffset >= 0)
        {
            int dist = Math.Abs((r + c) - shimmerOffset);
            if (dist <= 1)
            {
                red = Math.Min(255, red + 55);
                green = Math.Min(255, green + 55);
                blue = Math.Min(255, blue + 45);
            }
        }

        return (red, green, blue);
    }
}
