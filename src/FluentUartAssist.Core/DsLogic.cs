using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed record DsLogic(string Path, int Product, string Model, string? Image)
{
    public static DsLogic? FromPath(string path)
    {
        var match = Regex.Match(path, @"(?i)#vid_2a0e&pid_([0-9a-f]{4})#");
        if (!match.Success) return null;
        int pid = Convert.ToInt32(match.Groups[1].Value, 16);
        (string name, string? image) = pid switch
        {
            0x20 => ("DSLogic Plus", "DSLogicPlus.bin"),
            0x21 => ("DSLogic Basic", "DSLogicBasic.bin"),
            0x29 => ("DSLogic U2Basic", "DSLogicU2Basic.bin"),
            1 => ("DSLogic", null),
            3 => ("DSLogic Pro", null),
            0x2a => ("DSLogic U3Pro16", null),
            0x2c => ("DSLogic U3Pro32", null),
            0x2d => ("DSLogic U2Pro16", null),
            0x30 or 0x34 => ("DSLogic Plus PGL", null),
            0x31 or 0x35 => ("DSLogic U2Basic PGL", null),
            _ => ("DSL USB", null)
        };
        return new(path, pid, name, image);
    }

    public override string ToString() => $"{Model} · {Product:X4}" + (Image == null ? "（仅识别）" : "");

    // DSLogic USB2 wire format. Triggering is done in the host ring, including pre-trigger samples.
    public static byte[] StreamSetup(LogicSampling settings)
    {
        settings.Validate();
        var bytes = new byte[372];
        void Put(int index, int value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * index), (ushort)value);
        int mask = settings.Pins.Sum(p => 1 << p.Id);
        int flags = 0x1000 | (settings.Rate * settings.Pins.Length < 8_192_000 ? 0x0400 : 0);
        int divider = (int)(100_000_000 / settings.Rate);
        int[] config = [0xf5a5,0xf5a5,1,flags,0x0102,divider,0,0x0302,0xffc0,0xffff,
            0x0502,64,0,0x0701,settings.Pins.Length<<8,0x0802,0xffc0,0xffff,0x0a02,mask,0,0x0c01,0,0x40a0];
        for (int i = 0; i < config.Length; i++) Put(i, config[i]);
        for (int i = 0; i < 32; i++) { Put(24 + i, 0xffff); Put(120 + i, 2); }
        Put(184, 0xfa5a); Put(185, 0xfa5a);
        return bytes;
    }
}
