using System.Text.Json;

namespace FluentUartAssist.Core;

public sealed record AppearanceOptions(uint? Accent = null, uint? ReceiveLight = null, uint? SendLight = null,
    uint? ReceiveDark = null, uint? SendDark = null)
{
    public PcbColors Board { get; init; } = PcbColors.Default;

    public static AppearanceOptions Load(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length < 4096)
            {
                var options = JsonSerializer.Deserialize<AppearanceOptions>(File.ReadAllBytes(path));
                if (options != null && !new[] { options.Accent, options.ReceiveLight, options.ReceiveDark,
                    options.SendLight, options.SendDark }.Any(rgb => rgb > 0xffffff))
                    return options.Board is { Valid: true } ? options : options with { Board = PcbColors.Default };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public uint Receive(bool dark) => dark ? ReceiveDark ?? 0x54E0C0 : ReceiveLight ?? 0x007865;
    public uint Transmit(bool dark) => dark ? SendDark ?? 0xC1A3FF : SendLight ?? 0x704BB8;
    public static double Luminance(uint rgb)
    {
        static double Channel(uint n)
        {
            double c = (n & 255) / 255d;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(rgb >> 16) + 0.7152 * Channel(rgb >> 8) + 0.0722 * Channel(rgb);
    }

    public static uint OnAccent(uint accent) => Luminance(accent) > 0.179 ? 0U : 0xffffffU;

    public static uint AccentText(uint accent, bool dark)
    {
        // Keep small accent text legible against light and dark surfaces.
        for (int i = 0; i < 12 && (dark ? Luminance(accent) < 0.33 : Luminance(accent) > 0.162); i++)
        {
            uint Move(uint n) => (((n & 255) * 4) + (dark ? 255U : 0)) / 5;
            accent = (Move(accent >> 16) << 16) | (Move(accent >> 8) << 8) | Move(accent);
        }
        return accent;
    }
}
