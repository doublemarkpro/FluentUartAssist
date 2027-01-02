using System.Buffers.Binary;

namespace FluentUartAssist.Core;

public enum LyLinkPatternKind { Pulse = 1, Sequence = 2 }

/// <summary>Same pattern can be searched on a recording without starting a device acquisition.</summary>
public sealed record LyLinkLogicPattern(LyLinkPatternKind Kind, int Channel, bool High,
    double MinUs, double MaxUs, int NextChannel = 0, bool NextHigh = true)
{
    public string Label => Kind == LyLinkPatternKind.Pulse
        ? $"CH{Channel} {(High ? "高" : "低")}电平 {MinUs:G5} – {(MaxUs == 0 ? "不限" : MaxUs.ToString("G5"))} µs"
        : $"CH{Channel}{(High ? "↑" : "↓")} → CH{NextChannel}{(NextHigh ? "↑" : "↓")}  " +
            (MaxUs == 0 ? "间隔不限" : $"间隔 ≤ {MaxUs:G5} µs");

    private (uint Low, uint High) Limits(long rate)
    {
        if (!Enum.IsDefined(Kind) || Channel is < 0 or > 3 || NextChannel is < 0 or > 3 ||
            MinUs is not (>= 0 and <= 15_000_000) || MaxUs is not (>= 0 and <= 15_000_000) ||
            Kind == LyLinkPatternKind.Pulse && (MinUs + MaxUs == 0 || MaxUs > 0 && MinUs > MaxUs) ||
            rate is < 1 or > 20_000_000)
            throw new ArgumentException("请检查通道与脉宽，脉宽至少填写一个正数，最大 15 秒。");
        uint Samples(double us) => Math.Max(1U, (uint)Math.Round(us * rate / 1e6, MidpointRounding.AwayFromZero));
        return (Samples(MinUs), MaxUs == 0 ? 0 : Samples(MaxUs));
    }

    public void Validate(int rate) => Limits(rate);

    internal void Encode(byte[] packet, int rate, LyLinkLogicTrigger[] triggers)
    {
        var (min, max) = Limits(rate);
        if (triggers.Any(t => t != LyLinkLogicTrigger.Ignore))
            throw new ArgumentException("高级触发不能与普通边沿触发叠加。");
        packet[21] = (byte)Kind;
        if (Kind == LyLinkPatternKind.Pulse)
        {
            packet[22] = (byte)Channel;
            packet[23] = High ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(24), min);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(28), max);
        }
        else
        {
            packet[10 + Channel] = (byte)(High ? LyLinkLogicTrigger.Rising : LyLinkLogicTrigger.Falling);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(24), max);
            packet[28 + NextChannel] = (byte)(NextHigh ? LyLinkLogicTrigger.Rising : LyLinkLogicTrigger.Falling);
        }
    }

    public (long First, long Last)? Find(LogicCapture wave, long from = 0)
    {
        var (min, max) = Limits(wave.Rate);
        var source = wave.Channel(Channel);
        var second = wave.Channel(NextChannel);
        int i = source.After(Math.Max(0, from) - 1);
        if ((source.Initial ^ ((i & 1) == 0)) != High) i++;
        int j = 0;
        for (; i < source.Edges.Length; i += 2)
        {
            long start = source.Edges[i], end;
            if (Kind == LyLinkPatternKind.Pulse)
            {
                // Never use a truncated pulse touching either boundary.
                if (i + 1 >= source.Edges.Length) break;
                end = source.Edges[i + 1];
                if (end - start < min) continue;
            }
            else
            {
                while (j < second.Edges.Length && second.Edges[j] <= start) j++;
                if ((second.Initial ^ ((j & 1) == 0)) != NextHigh) j++;
                if (j >= second.Edges.Length) break;
                end = second.Edges[j];
            }
            if (max == 0 || end - start <= max) return (start, end);
        }
        return null;
    }
}
