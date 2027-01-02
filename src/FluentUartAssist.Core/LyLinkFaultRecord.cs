using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentUartAssist.Core;

// Keep raw readings only. Derived addresses, stack validity and diagnostic messages are reconstructed on open.
public sealed record LyLinkFaultRecord(
    string Format, string Description, LyLinkTargetInfo Target, bool Example, string CodeId,
    uint[] Registers, uint Hfsr, uint Cfsr, uint Shcsr, uint Mmfar, uint Bfar, uint Dfsr,
    bool WasHalted, uint[]? StackWords)
{
    const string Version = "FluentBench-Fault-1";
    static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        WriteIndented = true, MaxDepth = 6
    };

    public static LyLinkFaultRecord Create(string description, LyLinkTargetInfo target, bool example,
        LyLinkFaultSnapshot snapshot, LyLinkFaultImage? verified)
    {
        var result = new LyLinkFaultRecord(Version, description, target, example, verified?.CodeId ?? "",
            snapshot.Registers.ToArray(), snapshot.Hfsr, snapshot.Cfsr, snapshot.Shcsr, snapshot.Mmfar,
            snapshot.Bfar, snapshot.Dfsr, snapshot.WasHalted, snapshot.Frame?.Words.ToArray());
        result.Decode();
        return result;
    }

    public LyLinkFaultSnapshot Decode()
    {
        if (Format != Version || Target == null || string.IsNullOrWhiteSpace(Description) ||
            Description.Length > 256 || Description.Any(char.IsControl) || string.IsNullOrWhiteSpace(Target.Model) ||
            Target.Model.Length > 128 || Target.Model.Any(char.IsControl) || CodeId == null ||
            CodeId.Length != 0 && (CodeId.Length != 64 || !CodeId.All(Uri.IsHexDigit)) ||
            Registers is not { Length: 19 } || StackWords is { Length: not 8 })
            throw new InvalidDataException("现场文件格式、寄存器数量或堆栈长度不正确。");
        LyLinkMemoryAccess.CheckTarget(Target);
        var result = LyLinkFaultSnapshot.Decode(Target, Registers.ToArray(), Hfsr, Cfsr, Shcsr,
            Mmfar, Bfar, Dfsr, WasHalted, _ => StackWords?.ToArray() ?? []);
        return result;
    }

    public bool MatchesCode(LyLinkFaultImage image) =>
        CodeId.Length > 0 && CodeId.Equals(image.CodeId, StringComparison.OrdinalIgnoreCase);

    public string ToJson()
    {
        Decode();
        return JsonSerializer.Serialize(this, Options);
    }

    public static LyLinkFaultRecord Parse(string json)
    {
        if (json.Length > 32768) throw new InvalidDataException("请选择小于 32 KiB 的现场文件。");
        var result = JsonSerializer.Deserialize<LyLinkFaultRecord>(json, Options)
            ?? throw new InvalidDataException("现场文件为空。");
        result.Decode();
        return result;
    }
}
