using System.Security.Cryptography;
using System.Text.Json;

namespace FluentUartAssist.Core;

public sealed record LyLinkExperiment(string Title, LyLinkWatchPoint[] Samples)
{
    public static LyLinkExperiment Open(string path)
    {
        var data = JsonSerializer.Deserialize<LyLinkExperiment>(FirmwareFile.ReadLimited(path, 8 * 1024 * 1024));
        if (data?.Samples is not { Length: > 0 and <= 32768 } || string.IsNullOrWhiteSpace(data.Title) || data.Title.Length > 96)
            throw new InvalidDataException("请选择已保存的实验曲线。");
        double last = 0;
        foreach (var s in data.Samples)
        {
            if (s.Channel is < 0 or > 7 || !double.IsFinite(s.Value) || !double.IsFinite(s.Seconds) ||
                Math.Abs(s.Value) > 1E100 || s.Seconds < last || s.Seconds > 864000 ||
                s.Name is not { Length: > 0 and <= 256 } || s.Text is not { Length: <= 128 } ||
                s.Hex is not { Length: <= 32 } || s.Type is not { Length: > 0 and <= 32 })
                throw new InvalidDataException("记录的时间、通道或数值无效。");
            if (!SameVariable(data.Samples[0], s) || s.Channel != data.Samples[0].Channel)
                throw new InvalidDataException("请选择单个变量的实验记录。");
            last = s.Seconds;
        }
        return data;
    }

    static bool SameVariable(LyLinkWatchPoint a, LyLinkWatchPoint b) =>
        a.Name == b.Name && a.Type == b.Type && a.Address == b.Address;

    public static double Align(IReadOnlyList<LyLinkWatchPoint> samples, bool rising)
    {
        if (samples.Count == 0) throw new InvalidDataException("所选变量没有数据。");
        if (!rising) return samples[0].Seconds;
        double mid = samples.Min(x => x.Value) / 2 + samples.Max(x => x.Value) / 2;
        for (int i = 1; i < samples.Count; i++)
            if (!samples[i].Gap && samples[i - 1].Value < mid && samples[i].Value >= mid) return samples[i].Seconds;
        throw new InvalidDataException("找不到跨过中间值的上升沿，请改用起点对齐。");
    }

    public static LyLinkWatchPoint[] Compare(LyLinkWatchPoint[] a, LyLinkWatchPoint[] b, bool rising)
    {
        double startA = Align(a, rising), startB = Align(b, rising);
        if (!SameVariable(a[0], b[0]))
            throw new InvalidDataException("请核对实验 A 与当前曲线的变量名、地址、类型和显示倍率。");
        var output = new List<LyLinkWatchPoint>();
        foreach (var item in a.Where(s => s.Seconds >= startA))
            output.Add(item with { Name = "A · " + item.Name, Channel = 0, Seconds = item.Seconds - startA });
        foreach (var item in b.Where(s => s.Seconds >= startB))
            output.Add(item with { Name = "B · " + item.Name, Channel = 1, Seconds = item.Seconds - startB });
        return output.OrderBy(s => s.Seconds).ToArray();
    }
}

public sealed record LyLinkWatchList(string ImageId, LyLinkWatchVariable[] Variables)
{
    public static string Identify(LyLinkElf file)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in file.FlashSegments.OrderBy(p => p.Address))
        {
            hash.AppendData(BitConverter.GetBytes(part.Address));
            hash.AppendData(BitConverter.GetBytes(part.Data.Length));
            hash.AppendData(part.Data);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public LyLinkWatchVariable[] Resolve(LyLinkElf image)
    {
        if (image.FlashSegments.Length == 0 || ImageId != Identify(image))
            throw new InvalidDataException("观察列表与当前固件不匹配，请重新选择变量。");
        if (Variables is not { Length: >= 1 and <= 8 } || Variables.Any(v => v?.Symbol == null ||
            !image.Symbols.Contains(v.Symbol) || !LyLinkWatchVariable.Types(v.Symbol.Size).Contains(v.Type)) ||
            Variables.Select(v => v.Symbol.Address).Distinct().Count() != Variables.Length)
            throw new InvalidDataException("变量地址或类型已改变，请按当前构建重新选择。");
        return [.. Variables];
    }
}
