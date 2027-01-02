using System.Buffers.Binary;
using System.Text;

namespace FluentUartAssist.Core;

public sealed partial class LyLinkFatImage
{
    public static LyLinkFatImage Example() => new(ExampleBytes(), null);

    // The example takes the same parsing path as a local backup, including both FAT copies.
    internal static byte[] ExampleBytes()
    {
        byte[] image = new byte[128 * 512];
        void Word(int p, int value) => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(p), (ushort)value);
        void Ascii(int p, string text) => Encoding.ASCII.GetBytes(text).CopyTo(image, p);
        image[0] = 0xEB;
        image[1] = 0x3C;
        image[2] = 0x90;
        Ascii(3, "FBENCH  ");
        Word(11, 512);
        image[13] = 1;
        Word(14, 1);
        image[16] = 2;
        Word(17, 32);
        Word(19, 128);
        image[21] = 0xF8;
        Word(22, 1);
        image[38] = 0x29;
        Ascii(43, "SENSOR     FAT12   ");
        Word(510, 0xAA55);
        void SetFat(int cluster, int value)
        {
            int p = 512 + cluster * 3 / 2, shift = cluster % 2 * 4;
            int old = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(p));
            Word(p, (old & ~(0xFFF << shift)) | (value << shift));
        }
        void Entry(int p, string alias, int cluster, int size, bool folder = false)
        {
            Ascii(p, alias);
            image[p + 11] = folder ? (byte)0x10 : (byte)0x20;
            Word(p + 22, (9 << 11) | (45 << 5));
            Word(p + 24, (46 << 9) | (10 << 5) | 21);
            Word(p + 26, cluster);
            Word(p + 28, size);
        }
        const int root = 1536, logs = 2560;
        SetFat(0, 0xFF8);
        SetFat(1, 0xFFF);
        SetFat(2, 0xFFF);
        Entry(root, "LOGS       ", 2, 0, true);
        Entry(logs, ".          ", 2, 0, true);
        Entry(logs + 32, "..         ", 0, 0, true);
        void FileAt(int p, string alias, string text, int first)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Entry(p, alias, first, bytes.Length);
            // The first CSV block crosses a discontinuity to exercise fragmented reads.
            int cluster = first;
            for (int pos = 0; pos < bytes.Length; pos += 512)
            {
                int take = Math.Min(512, bytes.Length - pos);
                bytes.AsSpan(pos, take).CopyTo(image.AsSpan(logs + (cluster - 2) * 512));
                int next = pos + take == bytes.Length ? 0xFFF : cluster == 4 ? 9 : cluster == 9 ? 5 : cluster == 8 ? 10 : cluster + 1;
                SetFat(cluster, next);
                cluster = next;
            }
        }
        FileAt(root + 32, "README  TXT", "FluentBench · SPI Flash 文件浏览示例\r\n打开 LOGS 查看模拟温度记录。示例只存在内存中。\r\n", 3);
        void LongFileAt(int longAt, string alias, string name, string text, int cluster)
        {
            FileAt(longAt + 32, alias, text, cluster);
            image[longAt] = 0x41;
            image[longAt + 11] = 0x0F;
            int checksum = 0;
            foreach (char c in alias) checksum = (((checksum >> 1) | ((checksum & 1) << 7)) + c) & 255;
            image[longAt + 13] = (byte)checksum;
            for (int i = 0; i < LongPositions.Length; i++)
                Word(longAt + LongPositions[i], i < name.Length ? name[i] : i == name.Length ? 0 : 0xFFFF);
        }
        LongFileAt(root + 64, "CONFIG~1JSO", "CONFIG.JSON", "{\r\n  \"sensor\": \"TEMP-01\",\r\n  \"interval_ms\": 1000\r\n}\r\n", 100);
        var csv = new StringBuilder("second,temperature_c,humidity_pct\r\n");
        for (int i = 0; i < 1800; i++) csv.Append(FormattableString.Invariant($"{i},{23 + i % 17 / 10.0:F1},{52 + i % 9}\r\n"));
        LongFileAt(logs + 64, "SENSOR~1CSV", "温湿度采样记录.csv", csv.ToString(), 4);
        Array.Copy(image, 512, image, 1024, 512);
        return image;
    }
}
