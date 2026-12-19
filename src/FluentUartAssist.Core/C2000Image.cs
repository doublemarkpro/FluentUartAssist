using System.Buffers.Binary;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace FluentUartAssist.Core;

public sealed record C2000Image(string Model, string Format, string Sectors, int WordCount)
{
    public static string CheckTarget(byte[] xml, string model)
    {
        if (model is not ("F2806" or "F28035")) throw new InvalidDataException("请选择 F2806 或 F28035。");
        using var reader = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2097152 });
        var doc = XDocument.Load(reader);
        var devices = doc.Descendants().Where(x => x.Name.LocalName == "instance")
            .Select(x => (string?)x.Attribute("href") ?? "")
            .Select(x => x.Replace('\\','/')).Where(x => Regex.IsMatch(x, @"(?:^|/)devices/", RegexOptions.IgnoreCase)).ToList();
        if (devices.Count != 1 || !Path.GetFileName(devices[0]).Equals(model + ".xml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"请选择 CCS 或 UniFlash 导出的单芯片 {model} .ccxml，核对 devices/{model.ToLowerInvariant()}.xml。");
        return model;
    }

    // C28x load addresses and COFF lengths count 16-bit words. ELF p_filesz counts bytes.
    public static C2000Image Parse(byte[] data, string model)
    {
        int first = model switch { "F2806" => 0x3F0000, "F28035" => 0x3E8000, _ => throw new InvalidDataException("不支持该型号。") };
        InvalidDataException Bad() => new("需要 TI C28x COFF2 或 ELF32 可执行映像，请检查文件完整性。");
        int U16(int i) => i < 0 || i > data.Length - 2 ? throw Bad() : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i));
        int U32(int i) => i < 0 || i > data.Length - 4 ? throw Bad() : BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i));
        var sectors = new SortedSet<char>();
        var used = new bool[0x3F8000 - first];
        int words = 0;
        void Load(int addr, int length, int offset)
        {
            if (length == 0) return;
            if (length < 0 || (length & 1) != 0 || offset <= 0 || offset > data.Length - length) throw Bad();
            if (addr < first || addr > 0x3F8000 - length / 2)
                throw new InvalidDataException($"0x{addr:X} 不在 {model} 主 Flash 字地址范围，仅支持独立 Flash 镜像。");
            for (int i = 0; i < length / 2; i++)
            {
                int a = addr + i;
                if (used[a - first]) throw new InvalidDataException($"C28x 加载区重叠 0x{a:X}。");
                if (a >= 0x3F7FF8 && U16(offset + 2 * i) != 0xffff)
                    throw new InvalidDataException("镜像包含非空 CSM 密码字，已停止。");
                used[a - first] = true;
                sectors.Add((char)('A' + ((0x3F7FFF - a) / 0x2000)));
                words++;
            }
        }

        string format;
        if (U16(0) == 0xc2 && U16(20) == 0x9d && (U16(18) & 2) != 0)
        {
            format = "COFF2";
            int count = U16(2), table = 22 + U16(16);
            if (table + 48 * count > data.Length) throw Bad();
            for (int i = 0; i < count; i++)
            {
                int pos = table + i * 48, flags = U32(pos + 40);
                // Skip dummy/no-load/copy/debug and uninitialised BSS sections.
                if ((flags & 0x93) != 0 || (flags & 0x60) == 0) continue;
                Load(U32(pos + 8), checked(2 * U32(pos + 16)), U32(pos + 20));
            }
        }
        else if (U32(0) == 0x464C457F && U16(4) == 0x0101 && U16(16) == 2 && U16(18) == 141)
        {
            format = "ELF32";
            int table = U32(28), count = U16(44);
            if (U16(42) != 32 || table < 52 || table > data.Length - count * 32) throw Bad();
            for (int i = 0; i < count; i++)
            {
                int pos = table + i * 32;
                if (U32(pos) == 1) Load(U32(pos + 12), U32(pos + 16), U32(pos + 4));
            }
        }
        else throw Bad();
        if (words == 0) throw new InvalidDataException("未找到可加载的 C28x Flash 段。");
        return new(model, format, new string(sectors.ToArray()), words);
    }
}
