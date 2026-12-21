using System.Text.Json;

namespace FluentUartAssist.Core;

[Flags]
public enum BleAccess { None = 0, Read = 1, Write = 2, WriteNoResponse = 4, Notify = 8, Indicate = 16 }

public sealed record BleChannel(Guid Service, Guid Id, ushort Handle, BleAccess Access)
{
    public string Key => $"{Service:D}/{Id:D}@{Handle:X4}";
    public bool Supports(BleAccess access) => (Access & access) != 0;
    public bool Writable => Supports(BleAccess.Write | BleAccess.WriteNoResponse);
    public bool Subscribable => Supports(BleAccess.Notify | BleAccess.Indicate);
    public bool WithoutResponse(bool requested) =>
        Supports(BleAccess.WriteNoResponse) && (requested || !Supports(BleAccess.Write));

    public static string ShortId(Guid uuid)
    {
        string s = uuid.ToString("D").ToUpperInvariant();
        return s.EndsWith("-0000-1000-8000-00805F9B34FB", StringComparison.Ordinal) && s.StartsWith("0000", StringComparison.Ordinal)
            ? s[4..8] : s[..8];
    }

    public static string Label(string key)
    {
        int slash = key.IndexOf('/'), at = key.LastIndexOf('@');
        return slash >= 0 && at > slash && Guid.TryParse(key.AsSpan(slash + 1, at - slash - 1), out var id)
            ? ShortId(id) : key;
    }

    // A handle distinguishes repeated UUIDs. After a firmware change, only migrate an unambiguous UUID pair.
    public static BleChannel? Match(IEnumerable<BleChannel> channels, string key)
    {
        int at = key.LastIndexOf('@');
        if (at < 0) return null;
        string pair = key[..(at + 1)];
        var candidates = channels.Where(c => c.Key.StartsWith(pair, StringComparison.OrdinalIgnoreCase)).ToArray();
        return candidates.FirstOrDefault(c => c.Key == key) ?? (candidates.Length == 1 ? candidates[0] : null);
    }
}

public sealed record BleSubscription(string Key, bool Indicate);

public sealed record BleProfile
{
    public string? Target { get; init; }
    public bool NoResponse { get; init; }
    public BleSubscription[]? Subscriptions { get; init; }
    public Charset Send { get; init; }
    public Charset Receive { get; init; }
    public bool HexSend { get; init; }
    public bool HexReceive { get; init; }
    public LineEnding Ending { get; init; }
    public int GapMs { get; init; } = 10;
    public int RepeatMs { get; init; } = 1000;

    public static BleProfile Load(string path)
    {
        try
        {
            var p = JsonSerializer.Deserialize<BleProfile>(File.ReadAllText(path));
            if (p != null && Enum.IsDefined(p.Send) && Enum.IsDefined(p.Receive) && Enum.IsDefined(p.Ending) &&
                p.GapMs is >= 0 and <= 60000 && p.RepeatMs is >= 10 and <= 3600000 &&
                (p.Subscriptions == null || p.Subscriptions.All(s => !string.IsNullOrEmpty(s?.Key)))) return p;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public BleProfile Resolve(IReadOnlyList<BleChannel> channels)
    {
        var writers = channels.Where(c => c.Writable).ToArray();
        var listeners = channels.Where(c => c.Subscribable).ToArray();
        var paired = writers.Where(w => listeners.Any(l => l.Service == w.Service)).ToArray();
        var preferred = paired.Length > 0 ? paired : writers;
        // Do not guess a write destination if there are multiple choices or a saved target disappeared.
        var target = Target == null ? (preferred.Length == 1 ? preferred[0] : null) : BleChannel.Match(writers, Target);
        var subscriptions = new List<BleSubscription>();
        if (Subscriptions != null)
        {
            foreach (var item in Subscriptions)
                if (BleChannel.Match(listeners, item.Key) is { } ch &&
                    ch.Supports(item.Indicate ? BleAccess.Indicate : BleAccess.Notify) && !subscriptions.Any(s => s.Key == ch.Key))
                    subscriptions.Add(item with { Key = ch.Key });
        }
        else
        {
            var candidates = listeners.Where(c => target != null && c.Service == target.Service).ToArray();
            var notify = candidates.Where(c => c.Supports(BleAccess.Notify)).ToArray();
            var channel = notify.Length == 1 ? notify[0] : candidates.Length == 1 ? candidates[0] : null;
            if (channel != null) subscriptions.Add(new(channel.Key, !channel.Supports(BleAccess.Notify)));
        }
        return this with { Target = target?.Key, NoResponse = target?.WithoutResponse(NoResponse) == true, Subscriptions = [.. subscriptions] };
    }
}
