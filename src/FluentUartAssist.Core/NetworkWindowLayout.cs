using System.Drawing;

namespace FluentUartAssist.Core;

public static class NetworkWindowLayout
{
    public const int MinimumWidth = 540;

    // Work areas and drop points are in desktop pixels. An adjacent monitor can have a negative origin.
    public static Rectangle Place(Rectangle area, double scale, Point? drop)
    {
        int width = Math.Min((int)(720 * scale), area.Width);
        int height = Math.Min((int)(700 * scale), area.Height);
        int right = area.Right - width, bottom = area.Bottom - height;
        int x = drop?.X - (int)(60 * scale) ?? right - (int)(16 * scale);
        int y = drop?.Y - (int)(16 * scale) ?? area.Y + (area.Height - height) / 2;
        return new(Math.Clamp(x, area.X, right), Math.Clamp(y, area.Y, bottom), width, height);
    }

    public static int? TerminalWidth(int screenWidth, double scale, int terminalMinimum)
    {
        int left = Math.Max(screenWidth / 2, (int)Math.Ceiling(terminalMinimum * scale));
        return screenWidth - left >= Math.Ceiling(MinimumWidth * scale) ? left : null;
    }
}
