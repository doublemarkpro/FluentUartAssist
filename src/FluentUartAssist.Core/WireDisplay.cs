using System.Globalization;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

[JsonConverter(typeof(JsonStringEnumConverter<WireDisplay>))]
public enum WireDisplay { Default, Decimal, Hex, Float }

public static class WirePresentation
{
    // Reinterpret the ordered bits only. Never feed display overrides back to alarms, trends or CSV.
    public static DecodedValue Show(this PayloadField field, DecodedValue original, byte[] data, WireDisplay mode)
    {
        if (mode == WireDisplay.Default) mode = field.Display;
        if (mode == WireDisplay.Default || field.Type is ValueTypeCode.ASCII or ValueTypeCode.UTF8 ||
            field.Size > 8 || field.ByteOffset > data.Length - field.Size || original.Raw == "—" ||
            mode == WireDisplay.Float && field.Size is not (4 or 8)) return original;
        var bytes = data.AsSpan(field.ByteOffset, field.Size);
        ulong bits = 0;
        for (int i = 0; i < bytes.Length; i++)
            bits = bits << 8 | bytes[field.Order.Length == 0 ? i : field.Order[i] - 'A'];

        var culture = CultureInfo.InvariantCulture;
        string text = mode switch
        {
            WireDisplay.Hex => "0x" + bits.ToString($"X{field.Size * 2}", culture),
            WireDisplay.Float when field.Size == 4 => BitConverter.UInt32BitsToSingle((uint)bits).ToString("R", culture),
            WireDisplay.Float => BitConverter.UInt64BitsToDouble(bits).ToString("R", culture),
            _ when field.Type is ValueTypeCode.Int8 or ValueTypeCode.Int16 or ValueTypeCode.Int32 or ValueTypeCode.Int64
                => ((long)(bits << (64 - field.Size * 8)) >> (64 - field.Size * 8)).ToString(culture),
            _ => bits.ToString(culture)
        };
        return original with { Text = text, Unit = "" };
    }
}
