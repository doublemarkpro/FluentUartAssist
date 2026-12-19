using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.Unicode;

namespace FluentUartAssist.Core;

public sealed record ByteMatch(int Offset, byte Value, byte Mask = 255);

public sealed record FrameLayout(string Name, ByteMatch[] When, PayloadField[] Fields)
{
    public bool Matches(ReadOnlySpan<byte> data)
    {
        foreach (var test in When)
            if (test.Offset >= data.Length || (data[test.Offset] & test.Mask) != test.Value) return false;
        return true;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<CarryMode>))]
public enum CarryMode { Discard, Once, Repeat }

// Sum words in transmission order, treating the embedded checksum bytes as zero.
public sealed record WordChecksum(int Offset, bool LittleEndian, CarryMode Carry, bool Invert, bool PadOdd)
{
    public ushort Calculate(ReadOnlySpan<byte> data, int skip)
    {
        uint sum = 0;
        for (int i = skip; i < data.Length; i += 2)
        {
            if (i + 1 == data.Length && !PadOdd) break;
            int a = i == Offset || i == Offset + 1 ? 0 : data[i];
            int b = i + 1 == data.Length || i + 1 == Offset || i == Offset ? 0 : data[i + 1];
            sum += (uint)(LittleEndian ? a | b << 8 : a << 8 | b);
        }
        if (Carry != CarryMode.Discard) sum = (sum & 65535) + (sum >> 16);
        if (Carry == CarryMode.Repeat) sum = (sum & 65535) + (sum >> 16);
        return (ushort)(Invert ? ~sum : sum);
    }
}

// The interchange file is data only. No type activation, links to external files or executable plugins.
public sealed record WirePackage(int Version, FrameSpec Frame)
{
    public const int MaxBytes = 8 * 1024 * 1024;

    private sealed class HeaderConverter : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > 192)
                throw new JsonException("帧头应为 HEX 字符串。");
            return CheckAlgorithm.Input(reader.GetString()!, true);
        }

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Packet.FormatHex(value));
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 14, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), WriteIndented = true,
        Converters = { new HeaderConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            if (info.Type == typeof(FrameSpec))
                foreach (var prop in info.Properties)
                    if (prop.Name is "Header" or "Fields" or "Check") prop.IsRequired = true;
            if (info.Type != typeof(PayloadField)) return;
            var defaults = new PayloadField();
            foreach (var prop in info.Properties)
            {
                if (prop.Name is "Name" or "Type" or "ByteOffset") { prop.IsRequired = true; continue; }
                if (prop.Get == null || prop.Set == null) continue;
                object? initial = prop.Get(defaults);
                prop.ShouldSerialize = (_, value) => !Equals(value, initial);
            }
        })
    };

    public static byte[] Export(FrameSpec spec)
    {
        spec.Validate();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new WirePackage(1, spec), Options);
        CheckSize(bytes.Length);
        return bytes;
    }

    private static void CheckSize(long length)
    {
        if (length is < 1 or > MaxBytes) throw new InvalidDataException("协议包不能为空或超过 8 MiB。");
    }

    public static FrameSpec Read(string path)
    {
        using var stream = File.OpenRead(path);
        CheckSize(stream.Length);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Parse(bytes);
    }

    public static FrameSpec Parse(ReadOnlySpan<byte> bytes)
    {
        CheckSize(bytes.Length);
        if (bytes.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
        var pack = JsonSerializer.Deserialize<WirePackage>(bytes, Options);
        if (pack is not { Version: 1, Frame: not null }) throw new InvalidDataException("无法识别协议包版本。");
        pack.Frame.Validate();
        return pack.Frame;
    }
}
