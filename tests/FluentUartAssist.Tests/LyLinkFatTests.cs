using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkFatTests
{
    const int Root = 1536, Logs = 2560;
    static void Word(byte[] bytes, int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), (ushort)value);
    static void Dword(byte[] bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);

    static void Fat12(byte[] bytes, int cluster, int value)
    {
        foreach (int sector in new[] { 512, 1024 })
        {
            int at = sector + cluster * 3 / 2, shift = cluster % 2 * 4;
            int old = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at));
            Word(bytes, at, (old & ~(0xFFF << shift)) | (value << shift));
        }
    }

    [Fact]
    public void Example_reads_fragmented_csv_long_name_and_allocations()
    {
        byte[] bytes = LyLinkFatImage.ExampleBytes();
        var image = LyLinkFatImage.Parse(bytes);
        Array.Clear(bytes);
        Assert.Equal(12, image.FatBits);
        Assert.Equal(123 * 512, image.Capacity);
        Assert.Equal(1, image.FolderCount);
        Assert.Equal(3, image.FileCount);
        var dir = image.Root.Children[0];
        Assert.Equal("LOGS", dir.Name);
        var file = Assert.Single(dir.Children);
        Assert.Equal("温湿度采样记录.csv", file.Name);
        Assert.Equal(new DateTime(2026, 10, 21, 9, 45, 0), file.Modified);
        string text = Encoding.UTF8.GetString(image.ReadFile(file));
        Assert.StartsWith("second,temperature_c,humidity_pct\r\n", text);
        string[] lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1801, lines.Length);
        for (int i = 0; i < 1800; i++) Assert.StartsWith($"{i},", lines[i + 1]);
        Assert.Equal("second", Encoding.UTF8.GetString(image.ReadFile(file, 6)));
        Assert.Equal((3 + (file.Length + 511) / 512) * 512, image.UsedBytes);
        Assert.Equal(image.Capacity, image.UsedBytes + image.FreeBytes);
        Assert.Equal(0, image.UnreferencedBytes);
        Assert.Throws<ArgumentException>(() => image.ReadFile(dir));
        Assert.Throws<ArgumentException>(() => LyLinkFatImage.Example().ReadFile(file));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.ReadFile(file, -1));
    }

    [Fact]
    public void Long_names_fall_back_to_alias_and_deleted_slots_are_ignored()
    {
        var bytes = LyLinkFatImage.ExampleBytes();
        bytes[Logs + 64 + 13]++;
        bytes[Root + 64] = 0xE5;
        bytes[Root + 96] = 0xE5;
        Fat12(bytes, 99, 0xFF7);
        var image = LyLinkFatImage.Parse(bytes);
        Assert.Equal("SENSOR~1.CSV", Assert.Single(image.Root.Children[0].Children).Name);
        Assert.Equal(1, image.InvalidLongNames);
        Assert.Equal(2, image.FileCount);
        Assert.Equal(512, image.BadBytes);
        Assert.Equal(512, image.UnreferencedBytes);
        Assert.Equal(image.Capacity, image.UsedBytes + image.FreeBytes + image.BadBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(129)]
    [InlineData(0xFF0)]
    [InlineData(0xFF7)]
    [InlineData(0xFFF)]
    public void Broken_fragmented_chain_is_rejected(int next)
    {
        var bytes = LyLinkFatImage.ExampleBytes();
        Fat12(bytes, 4, next);
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes));
    }

    [Fact]
    public void Rejects_bad_geometry_truncation_and_untrusted_directory_entries()
    {
        Action<byte[]>[] damage =
        [
            b => b[510] = 0, b => b[13] = 3, b => b[16] = 0, b => Word(b, 14, 0),
            b => Word(b, 17, 65535), b => Word(b, 22, 0), b => b[520] ^= 1, b => b[Root + 32] = (byte)'/',
            b => Dword(b, Root + 60, uint.MaxValue), b => Word(b, Root + 58, 2),
            b => { Word(b, 19, 0); Dword(b, 32, uint.MaxValue); },
            b => Array.Copy(b, Root + 32, b, Root + 96, 11),
            b => { Word(b, 22, 0); Dword(b, 36, uint.MaxValue); }
        ];
        foreach (var mutate in damage)
        {
            var bytes = LyLinkFatImage.ExampleBytes();
            mutate(bytes);
            Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes));
        }
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse([]));
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(LyLinkFatImage.ExampleBytes()[..^1]));
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(LyLinkFatImage.ExampleBytes(), int.MaxValue));
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(LyLinkFatImage.ExampleBytes(), -1));
    }

    [Fact]
    public void Partition_bounds_also_apply_to_explicit_offsets()
    {
        var bytes = new byte[257 * 512];
        LyLinkFatImage.ExampleBytes().CopyTo(bytes, 512);
        Assert.Equal(512, LyLinkFatImage.Parse(bytes, 512).Offset);
        Word(bytes, 510, 0xAA55);
        bytes[450] = 1;
        Dword(bytes, 454, 1);
        Dword(bytes, 458, 128);
        Assert.Equal(512, LyLinkFatImage.Parse(bytes).Offset);
        Dword(bytes, 458, 127);
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes));
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes, 512));
        Dword(bytes, 458, 128);
        bytes[466] = 1;
        Dword(bytes, 470, 129);
        Dword(bytes, 474, 128);
        LyLinkFatImage.ExampleBytes().CopyTo(bytes, 129 * 512);
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes));
        Assert.Equal(129 * 512, LyLinkFatImage.Parse(bytes, 129 * 512).Offset);
        Dword(bytes, 470, 128);
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes, 512));
        Dword(bytes, 470, uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void Fat16_fixed_root_and_fat32_active_table_and_root_chain(int bits)
    {
        bool wide = bits == 32;
        int clusters = wide ? 65530 : 4090;
        int fat = ((clusters + 2) * (bits / 8) + 511) / 512;
        int reserved = wide ? 32 : 1;
        int copies = wide ? 2 : 1;
        int total = reserved + fat * copies + clusters + (wide ? 0 : 1);
        var bytes = new byte[total * 512];
        Word(bytes, 510, 0xAA55);
        bytes[0] = 0xE9;
        Word(bytes, 11, 512);
        bytes[13] = 1;
        Word(bytes, 14, reserved);
        bytes[16] = (byte)copies;
        bytes[21] = 0xF8;
        int start = (reserved + fat * (copies - 1)) * 512;
        if (wide)
        {
            Dword(bytes, 32, (uint)total);
            Dword(bytes, 36, (uint)fat);
            Word(bytes, 40, 0x81);
            Dword(bytes, 44, 2);
            Dword(bytes, start, 0x0FFFFFF8);
            Dword(bytes, start + 4, uint.MaxValue);
            Dword(bytes, start + 8, uint.MaxValue);
            Dword(bytes, start + 12, uint.MaxValue);
        }
        else
        {
            Word(bytes, 17, 16);
            Word(bytes, 19, total);
            Word(bytes, 22, fat);
            Word(bytes, start, 0xFFF8);
            Word(bytes, start + 2, 0xFFFF);
            Word(bytes, start + 4, 0xFFFF);
        }
        int root = start + fat * 512;
        Encoding.ASCII.GetBytes("TEST    BIN").CopyTo(bytes, root);
        Word(bytes, root + 26, wide ? 3 : 2);
        Word(bytes, root + 28, 1);
        bytes[root + 512] = 0xAB;
        var image = LyLinkFatImage.Parse(bytes);
        Assert.Equal(bits, image.FatBits);
        Assert.Equal(0xAB, Assert.Single(image.ReadFile(Assert.Single(image.Root.Children))));
        Assert.Equal(clusters * 512, image.Capacity);
    }

    [Fact]
    public void Empty_files_and_directory_cycles_are_distinguished()
    {
        byte[] bytes = LyLinkFatImage.ExampleBytes();
        Word(bytes, Root + 96 + 26, 0);
        Dword(bytes, Root + 96 + 28, 0);
        Fat12(bytes, 100, 0);
        var image = LyLinkFatImage.Parse(bytes);
        var empty = image.Root.Children.Single(x => x.Name == "CONFIG.JSON");
        Assert.Empty(image.ReadFile(empty));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())), image.FileSha256(empty));
        Array.Copy(bytes, Root, bytes, Logs + 128, 32);
        Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes));
    }

    [Fact]
    public void Deep_directory_trees_are_bounded()
    {
        byte[] bytes = LyLinkFatImage.ExampleBytes();
        Array.Clear(bytes, Root + 32, bytes.Length - Root - 32);
        for (int index = 2; index <= 34; index++)
        {
            int at = Logs + (index - 2) * 512;
            Fat12(bytes, index, 0xFFF);
            if (index == 34) break;
            Array.Copy(bytes, Root, bytes, at, 32);
            Word(bytes, at + 26, index + 1);
        }
        Assert.Contains("32", Assert.Throws<InvalidDataException>(() => LyLinkFatImage.Parse(bytes)).Message);
    }

    [Fact]
    public void File_export_never_overwrites_backup_or_other_files()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        string backup = Path.Combine(folder, "backup.bin"), destination = Path.Combine(folder, "sensors.csv");
        try
        {
            var bytes = LyLinkFatImage.ExampleBytes();
            File.WriteAllBytes(backup, bytes);
            var image = LyLinkFatImage.Open(backup);
            var file = image.Root.Children[0].Children.Single();
            Assert.Throws<IOException>(() => image.ExportNew(file, backup));
            Assert.Throws<IOException>(() => image.ExportNew(file, "relative.txt"));
            image.ExportNew(file, destination);
            Assert.Equal(image.ReadFile(file), File.ReadAllBytes(destination));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destination))), image.FileSha256(file));
            Assert.Throws<IOException>(() => image.ExportNew(file, destination));
            Assert.Equal(bytes, File.ReadAllBytes(backup));
        }
        finally
        {
            File.Delete(destination);
            File.Delete(backup);
            Directory.Delete(folder);
        }
    }
}
