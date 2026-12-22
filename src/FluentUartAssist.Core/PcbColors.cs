using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

// RGB values are stored without opacity. Resist transparency is applied only
// while compositing a board, never to the swatch or a standalone mask plot.
public sealed record PcbColors(
    uint TopMask = 0x086245, uint BottomMask = 0x195b92,
    uint TopCopper = 0xffcf5a, uint BottomCopper = 0x53b2ff,
    uint Pads = 0xffcf5a, uint Silk = 0xf7fbf4, uint Holes = 0x050d19, uint Base = 0x092e34)
{
    public static readonly PcbColors Default = new();
    public bool? LinkSides { get; init; }

    // Earlier versions stored two independent colours without a link preference.
    // Preserve explicitly edited backs, and migrate top-only edits on first use.
    public PcbColors ForDisplay() => (LinkSides ??
        ((BottomMask == Default.BottomMask || BottomMask == TopMask) &&
         (BottomCopper == Default.BottomCopper || BottomCopper == TopCopper)))
        ? LinkFrom(false) : this with { LinkSides = false };

    public PcbColors LinkFrom(bool back) => this with
    {
        LinkSides = true,
        TopMask = Mask(back), BottomMask = Mask(back),
        TopCopper = Copper(back), BottomCopper = Copper(back)
    };

    [JsonIgnore]
    public bool Valid => (TopMask | BottomMask | TopCopper | BottomCopper | Pads | Silk | Holes | Base) <= 0xffffff;
    public uint Mask(bool back) => back ? BottomMask : TopMask;
    public uint Copper(bool back) => back ? BottomCopper : TopCopper;
}
