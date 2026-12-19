using System.Diagnostics;

namespace FluentUartAssist.Core;

[Flags]
public enum MspStep { None = 0, Erase = 1, Blank = 2, Write = 4, Verify = 8, Reset = 16, All = 31 }
public enum MspScope { Image, Main, Custom }
public readonly record struct MspProgress(MspStep Step, int Percent, TimeSpan Elapsed);

public sealed record MspWorkflow(MspStep Steps, MspScope Scope, int Start = 0, int End = 0)
{
    public static readonly MspStep[] Order = [MspStep.Erase, MspStep.Blank, MspStep.Write, MspStep.Verify, MspStep.Reset];
    public static string Label(MspStep s) => s switch
    {
        MspStep.Erase => "擦除", MspStep.Blank => "查空", MspStep.Write => "写入",
        MspStep.Verify => "校验", MspStep.Reset => "复位", _ => "烧录"
    };
    public bool Has(MspStep step) => (Steps & step) != 0;
    public string Description => string.Join(" → ", Order.Where(Has).Select(Label));
    public bool NeedsImage => Has(MspStep.Write | MspStep.Verify) || Scope == MspScope.Image && Steps != MspStep.Reset;

    public static MspWorkflow Create(MspStep steps, MspScope scope, string start, string end)
    {
        if (steps == 0 || (steps & ~MspStep.All) != 0) throw new InvalidDataException("请勾选需要执行的步骤。");
        if (steps == MspStep.Reset) return new(steps, MspScope.Main);
        if (steps.HasFlag(MspStep.Reset) && !steps.HasFlag(MspStep.Verify))
            throw new InvalidDataException("自动复位前需要校验。可勾选校验、取消复位或单独执行复位。");
        if (scope != MspScope.Custom) return new(steps, scope);
        var (a, b) = ParseRange(start, end);
        return new(steps, scope, a, b);
    }

    public static (int Start, int End) ParseRange(string start, string end)
    {
        int a = FirmwareFile.ParseAddress(start), b = FirmwareFile.ParseAddress(end);
        if (b < a || b >= MspImage.Limit) throw new InvalidDataException("范围起止地址无效，结束地址含在范围内。");
        return (a, b + 1);
    }

    public void CheckImage(FlashBlock[] data)
    {
        if (!NeedsImage) return;
        FirmwareFile.Validate(data, MspImage.Limit);
        if (Scope == MspScope.Custom && data.Any(b => b.Address < Start || b.End > End))
            throw new InvalidDataException("固件超出自定义操作范围。");
    }

    private (int Start, int End)[] Ranges(MspDevice d, FlashBlock[] data)
    {
        CheckImage(data);
        if (Steps == MspStep.Reset) return [];
        (int Start, int End)[] ranges = Scope switch
        {
            MspScope.Image => data.Select(b => (b.Address, b.End)).ToArray(),
            MspScope.Main => [(d.Start, d.End)],
            MspScope.Custom => [(Start, End)],
            _ => throw new InvalidDataException("范围无效。")
        };
        if (ranges.Any(x => x.Start < d.Start || x.End > d.End || x.Start >= x.End)
            || data.Any(b => b.Address < d.Start || b.End > d.End))
            throw new InvalidDataException($"超出 {d.Name} 主存储区 0x{d.Start:X5} – 0x{d.End - 1:X5}。");
        if (Has(MspStep.Erase) && !d.Fram && Scope != MspScope.Main)
        {
            if (d.Segment is < 2 or > 65536 || (d.Segment & (d.Segment - 1)) != 0 || d.Start % d.Segment != 0)
                throw new InvalidDataException("无法确认擦除粒度，已停止。");
            if (Scope == MspScope.Custom && ((Start - d.Start) % d.Segment != 0 || End != d.End && (End - d.Start) % d.Segment != 0))
                throw new InvalidDataException($"自定义擦除范围必须按 {d.Segment} B 扇区对齐。");
        }
        return ranges;
    }

    public string Describe(MspDevice device, FlashBlock[] data)
    {
        var ranges = Ranges(device, data);
        if (ranges.Length == 0) return Description;
        string mode = Scope switch { MspScope.Main => "全部主存储区", MspScope.Custom => "自定义区域", _ => "固件区域" };
        string detail = $"{mode} · 0x{ranges[0].Start:X5} – 0x{ranges[^1].End - 1:X5} · {ranges.Sum(r => r.End - r.Start):N0} B";
        if (Has(MspStep.Erase))
            detail += Scope == MspScope.Image
                ? device.Fram ? " · FRAM 填充 FF" : $" · 涉及 {device.Pages(data).Length} 个扇区，保留映像外数据"
                : "\n所选范围将全部擦除，包括未加载的固件与其他数据。";
        return detail;
    }

    public static byte[] Read(IMspMemory target, MspDevice device, int start, int end, CancellationToken token)
    {
        if (start < device.Start || start >= end || end > device.End) throw new InvalidDataException("读取范围超出主存储区。");
        byte[] result = new byte[end - start];
        for (int a = start; a < end;)
        {
            token.ThrowIfCancellationRequested();
            int stop = Math.Min(end, a + 4096), aligned = a & ~1;
            var bytes = Exact(target, aligned, ((stop + 1) & ~1) - aligned);
            bytes.AsSpan(a - aligned, stop - a).CopyTo(result.AsSpan(a - start));
            a = stop;
        }
        return result;
    }

    private static byte[] Exact(IMspMemory target, int a, int size)
    {
        var bytes = target.Read(a, size);
        if (bytes.Length != size) throw new IOException($"0x{a:X5} 读取长度不完整。");
        return bytes;
    }

    private static IEnumerable<FlashBlock> ChangedWords(int start, byte[] before, byte[] after)
    {
        int run = -1;
        for (int i = 0; i <= after.Length; i += 2)
        {
            if (i < after.Length && (before[i] != after[i] || before[i + 1] != after[i + 1]))
            {
                if (run < 0) run = i;
            }
            else if (run >= 0) { yield return new(start + run, after[run..i]); run = -1; }
        }
    }

    public void Execute(IMspMemory target, MspDevice d, FlashBlock[] image, Action<MspProgress> notify,
        CancellationToken token, Action? beforeReset = null)
    {
        var ranges = Ranges(d, image);
        // Map only the selected addresses. Gaps in sparse files never become implicit FF data.
        var selected = new bool[d.End - d.Start];
        foreach (var (start, end) in ranges) selected.AsSpan(start - d.Start, end - start).Fill(true);
        var desired = new byte[selected.Length];
        var used = new bool[selected.Length];
        foreach (var b in image)
        {
            b.Data.CopyTo(desired, b.Address - d.Start);
            used.AsSpan(b.Address - d.Start, b.Data.Length).Fill(true);
        }
        var clock = new Stopwatch();
        foreach (var step in Order.Where(Has))
        {
            token.ThrowIfCancellationRequested();
            clock.Restart();
            int last = -1;
            void Tick(int percent)
            {
                if (percent == last) return;
                last = percent;
                notify(new(step, percent, clock.Elapsed));
            }
            Tick(0);
            if (step == MspStep.Reset)
            {
                beforeReset?.Invoke();
                target.Reset();
            }
            else if (step == MspStep.Erase && Scope == MspScope.Main && !d.Fram) target.EraseMain(d.Start, d.End - d.Start);
            else
            {
                var writes = new List<FlashBlock>();
                int stride = step == MspStep.Erase && !d.Fram ? d.Segment : 512;
                for (int offset = 0; offset < selected.Length; offset += stride)
                {
                    token.ThrowIfCancellationRequested();
                    int n = Math.Min(stride, selected.Length - offset), a = d.Start + offset;
                    var mask = step is MspStep.Write or MspStep.Verify ? used : selected;
                    if (!mask.AsSpan(offset, n).Contains(true)) continue;
                    var current = Exact(target, a, n);
                    var next = current.ToArray();
                    for (int k = 0; k < n; k++)
                    {
                        int pos = offset + k;
                        if (!mask[pos]) continue;
                        byte value = step is MspStep.Erase or MspStep.Blank ? (byte)255 : desired[pos];
                        if (step is MspStep.Verify or MspStep.Blank && value != current[k])
                            throw new IOException($"{Label(step)}失败 · 0x{a + k:X5} 期望 {value:X2}，实读 {current[k]:X2}。");
                        if (step == MspStep.Write && !d.Fram && (value & current[k]) != value)
                            throw new IOException($"0x{a + k:X5} 需先擦除，未执行写入。");
                        next[k] = value;
                    }
                    if (step == MspStep.Erase)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!d.Fram)
                        {
                            target.Erase(a, n);
                            Array.Fill(current, (byte)255);
                        }
                        // Finish restoring bytes outside this range before honoring cancellation.
                        foreach (var w in ChangedWords(a, current, next)) target.Write(w.Address, w.Data);
                        if (mask.AsSpan(offset, n).Contains(false))
                        {
                            var readback = Exact(target, a, n);
                            for (int k = 0; k < n; k++)
                                if (!mask[offset+k] && readback[k] != next[k])
                                    throw new IOException($"0x{a+k:X5} 原始内容恢复失败。");
                        }
                    }
                    if (step == MspStep.Write) writes.AddRange(ChangedWords(a, current, next));
                    Tick((offset + n) * (step == MspStep.Write ? 25 : 99) / selected.Length);
                }
                // Write only after preflighting every destination, including the last page.
                for (int i = 0; i < writes.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    target.Write(writes[i].Address, writes[i].Data);
                    Tick(25 + (i + 1) * 74 / writes.Count);
                }
            }
            Tick(100);
        }
    }
}
