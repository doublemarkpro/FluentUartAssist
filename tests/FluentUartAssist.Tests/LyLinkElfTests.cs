using System.Buffers.Binary;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkElfTests
{
    private const uint Ram = 0x20000000, Flash = 0x08000000;
    private const int Text = 192, Data = 208, Strings = 384, Info = 768, Abbrev = 900, Addresses = 1000;
    private static int Program(int i) => 52 + i * 32;
    private static int Section(int i) => 1024 + i * 40;
    private static int Symbol(int i) => 512 + i * 16;
    private static void W16(byte[] b, int i, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i), v);
    private static void W32(byte[] b, int i, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i), v);

    // A standalone synthetic ARM executable with deliberately different load/run addresses.
    private static byte[] Image()
    {
        const string sections = "\0.shstrtab\0.strtab\0.symtab\0.text\0.data\0.bss\0.debug_info\0.debug_abbrev\0.debug_addr\0";
        const string names = "\0count\0sample\0flag\0word\0alias\0ignored\0";
        var b = new byte[Section(10)];
        new byte[] { 0x7f, 69, 76, 70, 1, 1, 1 }.CopyTo(b, 0);
        W16(b, 16, 2); W16(b, 18, 40); W32(b, 20, 1); W32(b, 24, Flash + 1);
        W32(b, 28, 52); W32(b, 32, 1024);
        W16(b, 40, 52); W16(b, 42, 32); W16(b, 44, 4);
        W16(b, 46, 40); W16(b, 48, 10); W16(b, 50, 1);
        Encoding.ASCII.GetBytes(sections).CopyTo(b, 256);
        Encoding.ASCII.GetBytes(names).CopyTo(b, Strings);
        for (int i = Text; i < 228; i++) b[i] = (byte)i;

        void Load(int i, uint offset, uint vma, uint lma, uint fileSize, uint memory, uint flags)
        {
            int p = Program(i);
            W32(b, p, 1); W32(b, p + 4, offset); W32(b, p + 8, vma); W32(b, p + 12, lma);
            W32(b, p + 16, fileSize); W32(b, p + 20, memory); W32(b, p + 24, flags);
        }
        Load(0, Text, Flash, Flash, 8, 8, 5);
        Load(1, Data, Ram, Flash + 0x100, 16, 32, 6);
        Load(2, 224, Flash + 8, Flash + 8, 4, 4, 4);
        Load(3, 0, Ram + 32, Ram + 32, 0, 16, 6);

        void AddSection(int i, string name, uint type, uint flags, uint address, uint offset, uint size)
        {
            int p = Section(i);
            W32(b, p, (uint)sections.IndexOf(name, StringComparison.Ordinal));
            W32(b, p + 4, type); W32(b, p + 8, flags); W32(b, p + 12, address);
            W32(b, p + 16, offset); W32(b, p + 20, size);
        }
        AddSection(1, ".shstrtab", 3, 0, 0, 256, (uint)sections.Length);
        AddSection(2, ".strtab", 3, 0, 0, Strings, (uint)names.Length);
        AddSection(3, ".symtab", 2, 0, 0, 512, 13 * 16);
        W32(b, Section(3) + 24, 2); W32(b, Section(3) + 36, 16);
        AddSection(4, ".text", 1, 6, Flash, Text, 8);
        AddSection(5, ".data", 1, 3, Ram, Data, 16);
        AddSection(6, ".bss", 8, 3, Ram + 16, 224, 32);
        AddSection(7, ".debug_info", 1, 0, 0, Info, 0);
        AddSection(8, ".debug_abbrev", 1, 0, 0, Abbrev, 0);
        AddSection(9, ".debug_addr", 1, 0, 0, Addresses, 0);

        void Object(int i, string name, uint address, uint size, byte info, ushort section)
        {
            int p = Symbol(i);
            W32(b, p, (uint)names.IndexOf(name, StringComparison.Ordinal));
            W32(b, p + 4, address); W32(b, p + 8, size);
            b[p + 12] = info; W16(b, p + 14, section);
        }
        Object(1, "count", Ram + 4, 4, 1, 5);
        Object(2, "count", Ram + 8, 8, 1, 5);
        Object(3, "alias", Ram, 4, 1, 5);
        Object(4, "flag", Ram + 16, 1, 0x11, 6);
        Object(5, "word", Ram + 18, 2, 0x11, 6);
        Object(6, "alias", Ram, 4, 0x21, 5);
        Object(7, "sample", Ram, 4, 0x11, 5);
        Object(8, "sample", Ram, 4, 0x11, 5);
        Object(9, "ignored", Ram + 20, 4, 0x12, 6);
        Object(10, "ignored", Ram + 24, 3, 0x11, 6);
        Object(11, "ignored", Flash, 4, 0x11, 4);
        Object(12, "ignored", Ram + 28, 4, 0x11, 0xfff1);
        return b;
    }

    [Fact]
    public void KeepsDistinctStaticsAndPrefersTheStrongSymbolForOneAddress()
    {
        var image = LyLinkElf.Parse(Image());
        Assert.Collection(image.Symbols,
            s => Assert.Equal(new LyLinkSymbol("sample", Ram, 4, false, ".data"), s),
            s => Assert.Equal(new LyLinkSymbol("count", Ram + 4, 4, true, ".data"), s),
            s => Assert.Equal(new LyLinkSymbol("count", Ram + 8, 8, true, ".data"), s),
            s => Assert.Equal(new LyLinkSymbol("flag", Ram + 16, 1, false, ".bss"), s),
            s => Assert.Equal(new LyLinkSymbol("word", Ram + 18, 2, false, ".bss"), s));
    }

    [Fact]
    public void ComparesPhysicalFileBytesOfCodeReadOnlyDataAndRamInitializersButNoBss()
    {
        byte[] b = Image();
        var blocks = LyLinkElf.Parse(b).FlashSegments;
        Assert.Collection(blocks,
            s => { Assert.Equal(Flash, s.Address); Assert.Equal(b[Text..(Text + 8)], s.Data); },
            s => { Assert.Equal(Flash + 8, s.Address); Assert.Equal(b[224..228], s.Data); },
            s => { Assert.Equal(Flash + 0x100, s.Address); Assert.Equal(b[Data..(Data + 16)], s.Data); });
        b[Text] = 0;
        Assert.Equal((byte)Text, blocks[0].Data[0]);
    }

    [Fact]
    public void IdenticalLoadsCollapseButOverlapsAndConflictingBytesAreRejected()
    {
        byte[] b = Image();
        Array.Copy(b, Program(0), b, Program(3), 32);
        Assert.Equal(3, LyLinkElf.Parse(b).FlashSegments.Length);
        W32(b, Program(3) + 4, Data);
        Assert.Throws<InvalidDataException>(() => LyLinkElf.Parse(b));
        W32(b, Program(3) + 12, Flash + 1);
        Assert.Throws<InvalidDataException>(() => LyLinkElf.Parse(b));
    }

    [Fact]
    public void NeverInfersLoadAddressesFromWritableSectionsOrReturnsNonFlashSegments()
    {
        byte[] b = Image();
        W32(b, Program(0) + 24, 6);           // Data with no executable image
        W32(b, Program(1) + 12, Ram);
        W32(b, Program(2) + 12, 0x40000000);
        Assert.Empty(LyLinkElf.Parse(b).FlashSegments);
        W32(b, Program(0) + 24, 5);
        W32(b, Program(0) + 12, 0);           // Absolute zero remains zero, never replaced by the VMA.
        Assert.Equal(0u, Assert.Single(LyLinkElf.Parse(b).FlashSegments).Address);
    }

    [Fact]
    public void ComparesMixedFlashCodeButNeverAcceptsAnInitializerOnlyImage()
    {
        byte[] b = Image();
        W32(b, Program(0) + 24, 7);
        var blocks = LyLinkElf.Parse(b).FlashSegments;
        Assert.Equal(3, blocks.Length);
        Assert.Equal(b[Text..(Text + 8)], blocks[0].Data);
        W32(b, Program(0) + 24, 4);
        Assert.Empty(LyLinkElf.Parse(b).FlashSegments);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(7)] [InlineData(0x403)] [InlineData(0x803)]
    public void ExcludesNonRamExecutableNonAllocatedTlsOrCompressedSections(uint flags)
    {
        byte[] b = Image();
        W32(b, Section(5) + 8, flags);
        W32(b, Section(6) + 12, 0x40000000);
        Assert.Empty(LyLinkElf.Parse(b).Symbols);
    }

    [Fact]
    public void StrippedImageCannotInventVariablesAndMissingProgramsCannotInventFlash()
    {
        byte[] b = Image();
        W32(b, 32, 0); W16(b, 48, 0); W16(b, 50, 0);
        var stripped = LyLinkElf.Parse(b);
        Assert.Empty(stripped.Symbols);
        Assert.Equal(3, stripped.FlashSegments.Length);
        b = Image();
        W32(b, 28, 0); W16(b, 44, 0);
        Assert.Empty(LyLinkElf.Parse(b).FlashSegments);
    }

    [Fact]
    public void EveryTruncatedPrefixFailsWithAFormatError()
    {
        byte[] b = Image();
        for (int length = 0; length < b.Length; length++)
            Assert.Throws<InvalidDataException>(() => LyLinkElf.Parse(b[..length]));
    }

    [Fact]
    public void RejectsWrongArchitectureEndiannessAndInvalidTablesBeforeIndexing()
    {
        Action<byte[]>[] corrupt =
        [
            b => b[0] = 0, b => b[4] = 2, b => b[5] = 2, b => b[6] = 0,
            b => W16(b, 16, 1), b => W16(b, 18, 62), b => W32(b, 20, 0),
            b => W32(b, 28, uint.MaxValue), b => W32(b, 32, uint.MaxValue), b => W32(b, 32, 52),
            b => W16(b, 40, 0), b => W16(b, 42, 31), b => W16(b, 44, ushort.MaxValue),
            b => W16(b, 46, 39), b => W16(b, 48, 0), b => W16(b, 50, 10),
            b => W32(b, Program(0) + 4, uint.MaxValue), b => W32(b, Program(0) + 8, uint.MaxValue),
            b => W32(b, Program(0) + 12, uint.MaxValue), b => W32(b, Program(0) + 20, 7),
            b => W32(b, Program(0) + 12, 0x1fffffff), b => W32(b, Section(5) + 12, uint.MaxValue),
            b => W32(b, Section(3) + 16, uint.MaxValue), b => W32(b, Section(3) + 20, 17),
            b => W32(b, Section(3) + 24, 4), b => W32(b, Section(3) + 36, 1),
            b => W32(b, Section(6), uint.MaxValue), b => b[Strings] = 1,
            b => W32(b, Symbol(1), uint.MaxValue), b => W16(b, Symbol(1) + 14, 10),
            b => W32(b, Symbol(1) + 4, Ram - 1), b => W32(b, Symbol(1) + 4, Ram + 14)
        ];
        foreach (var change in corrupt)
        {
            byte[] b = Image();
            change(b);
            Assert.Throws<InvalidDataException>(() => LyLinkElf.Parse(b));
        }
    }

    private static byte[] WithDwarf(byte version, uint address, byte size, byte encoding, bool indexed = false, bool cycle = false)
    {
        byte[] b = Image();
        byte[] table = [
            1, 0x11, 1, 0x73, 0x17, 0, 0,                   // compile unit, address base
            2, 0x34, 0, 2, (byte)(version < 4 ? 10 : 0x18), 0x49, 0x13, 0, 0,
            3, 0x35, 0, 0x49, 0x13, 0, 0,                   // volatile -> typedef
            4, 0x16, 0, 0x49, 0x13, 0, 0,                   // typedef -> base
            5, 0x24, 0, 0x0b, 0x0b, 0x3e, 0x0b, 0, 0, 0
        ];
        table.CopyTo(b, Abbrev);
        W32(b, Section(8) + 20, (uint)table.Length);
        W32(b, Section(9) + 20, 12);
        W32(b, Addresses, 8); W16(b, Addresses + 4, 5); b[Addresses + 6] = 4;
        W32(b, Addresses + 8, address);
        W16(b, Info + 4, version);
        int pos = Info + 6;
        if (version == 5) { b[pos++] = 1; b[pos++] = 4; }
        pos += 4;
        if (version < 5) b[pos++] = 4;
        b[pos++] = 1;
        W32(b, pos, 8); pos += 4;
        b[pos++] = 2;
        if (indexed) { b[pos++] = 2; b[pos++] = 0xa1; b[pos++] = 0; }
        else { b[pos++] = 5; b[pos++] = 3; W32(b, pos, address); pos += 4; }
        uint qualifier = (uint)(pos + 4 - Info);
        W32(b, pos, qualifier); pos += 4;
        b[pos++] = 3;
        W32(b, pos, qualifier + 5); pos += 4;
        b[pos++] = 4;
        W32(b, pos, cycle ? qualifier : qualifier + 10); pos += 4;
        b[pos++] = 5; b[pos++] = size; b[pos++] = encoding; b[pos++] = 0;
        W32(b, Info, (uint)(pos - Info - 4));
        W32(b, Section(7) + 20, (uint)(pos - Info));
        return b;
    }

    [Theory]
    [InlineData(2, 16, 1, 2, ValueTypeCode.Bool)]
    [InlineData(3, 18, 2, 5, ValueTypeCode.Int16)]
    [InlineData(4, 0, 4, 4, ValueTypeCode.Float32)]
    [InlineData(4, 4, 4, 7, ValueTypeCode.UInt32)]
    [InlineData(5, 8, 8, 4, ValueTypeCode.Float64)]
    public void ResolvesDwarfQualifiersAndTypedefsOnlyAtMatchingAddresses(byte version, uint offset,
        byte size, byte encoding, ValueTypeCode type)
    {
        var symbols = LyLinkElf.Parse(WithDwarf(version, Ram + offset, size, encoding, version == 5)).Symbols;
        var typed = Assert.Single(symbols, s => s.Type != null);
        Assert.Equal(Ram + offset, typed.Address);
        Assert.Equal(type, typed.Type);
    }

    [Fact]
    public void UnsupportedDamagedOrCyclicDebugInfoFallsBackWithoutAddingAddresses()
    {
        byte[] damaged = WithDwarf(4, Ram, 4, 4);
        W32(damaged, Info, uint.MaxValue);
        byte[] invalid = WithDwarf(5, Ram, 4, 4, true);
        W32(invalid, Section(9) + 20, 8);
        var original = LyLinkElf.Parse(Image()).Symbols;
        foreach (var data in new[] { damaged, invalid, WithDwarf(4, Ram, 4, 4, cycle: true),
                     WithDwarf(4, Ram, 8, 4), WithDwarf(4, Ram + 20, 4, 4), WithDwarf(4, Ram, 4, 1) })
            Assert.Equal(original, LyLinkElf.Parse(data).Symbols);
    }

    // A 24-byte .bss object contains padding, a 2x2 array of pairs, and a pointer.
    // Only the two fixed-width, non-bitfield members of each pair may be sampled.
    private static byte[] Composite(byte offset = 4, byte upper = 1, byte size = 24,
        byte highOffset = 2, bool self = false, bool truncate = false)
    {
        byte[] b = Image();
        W32(b, Symbol(10) + 8, 24);
        byte[] abbrev =
        [
            1, 0x11, 1, 0, 0,
            2, 0x34, 0, 2, 0x18, 0x49, 0x11, 0, 0, // location and local type
            3, 0x24, 0, 0x0b, 0x0b, 0x3e, 0x0b, 0, 0,
            4, 0x13, 1, 0x0b, 0x0b, 0, 0,
            5, 0x0d, 0, 3, 8, 0x38, 0x0b, 0x49, 0x11, 0, 0,
            6, 1, 1, 0x49, 0x11, 0, 0,
            7, 0x21, 0, 0x2f, 0x0b, 0, 0,
            8, 0x0f, 0, 0x49, 0x11, 0, 0,
            9, 0x0d, 0, 3, 8, 0x38, 0x0b, 0x49, 0x11, 0x0d, 0x0b, 0, 0,
            10, 0x21, 0, 0x37, 0x0b, 0, 0,
            0
        ];
        abbrev.CopyTo(b, Abbrev);
        W32(b, Section(8) + 20, (uint)abbrev.Length);
        var unit = new List<byte> { 0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 4, 1 };
        byte Add(params byte[] bytes)
        {
            byte pos = (byte)unit.Count;
            unit.AddRange(bytes);
            return pos;
        }
        byte scalar = Add(3, 2, 7);
        byte pointer = Add(8, scalar);
        byte pair = Add(4, 4);
        Add(5, (byte)'x', 0, 0, scalar);
        Add(5, (byte)'y', 0, highOffset, scalar);
        Add(9, (byte)'z', 0, 0, scalar, 1, 0);
        byte array = Add(6, pair);
        Add(7, upper, 10, 2, 0);
        byte root = Add(4, size);
        Add(5, (byte)'m', 0, offset, self ? root : array);
        Add(5, (byte)'p', 0, 20, pointer, 0);
        Add(2, 5, 3, 24, 0, 0, 0x20, root);
        if (!truncate) Add(0);
        unit.CopyTo(b, Info);
        W32(b, Info, (uint)unit.Count - 4);
        W32(b, Section(7) + 20, (uint)unit.Count);
        return b;
    }

    [Fact]
    public void ExpandsFixedArraysAndNestedMembersButNeverPointersOrBitfields()
    {
        var image = LyLinkElf.Parse(Composite());
        var fields = image.Symbols.Where(s => s.Container != null).ToArray();
        Assert.Equal(8, fields.Length);
        for (int i = 0; i < fields.Length; i++)
        {
            var member = fields[i];
            Assert.Equal(new LyLinkContainer("ignored", Ram + 24, 24, false), member.Container);
            Assert.Equal($"ignored.m[{i / 4}][{i / 2 % 2}].{(i % 2 == 0 ? "x" : "y")}", member.Name);
            Assert.Equal(Ram + 28 + (uint)i * 2, member.Address);
            Assert.Equal(2, member.Size);
            Assert.Equal(ValueTypeCode.UInt16, member.Type);
        }
    }

    [Fact]
    public void MismatchedOverlappingMissingAndCyclicLayoutsNeverExtendTheSymbolTable()
    {
        var baseline = LyLinkElf.Parse(Image()).Symbols;
        foreach (var file in new[] { Composite(9), Composite(255), Composite(upper: 255),
                     Composite(size: 23), Composite(highOffset: 1), Composite(highOffset: 4),
                     Composite(offset: 0, self: true), Composite(truncate: true) })
            Assert.Equal(baseline, LyLinkElf.Parse(file).Symbols);
    }
}
