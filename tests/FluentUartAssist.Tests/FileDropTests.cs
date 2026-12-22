using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class FileDropTests
{
    [Theory]
    [InlineData("default.dlog")]
    [InlineData("D:default.dlog")]
    [InlineData(@"\\server\logs\default.dlog")]
    [InlineData("file://server/log.dlog")]
    [InlineData("https://example.org/default.dlog")]
    [InlineData("D:\\log.dlog\r\nD:\\log.dlog")]
    [InlineData("D:\\log.txt:other.dlog")]
    [InlineData("file:///D:/log.dlog?path=1")]
    [InlineData("file:///D:/log%0Adata.dlog")]
    [InlineData(@"D:\folder\")]
    [InlineData("D:\\file.bin\0D:\\file.bin")]
    public void TextMustBeOneLocalPath(string text) => Assert.Null(FileDropData.TextPath(text));

    [Theory]
    [InlineData("记录 01.DLOG")]
    [InlineData("capture.dsl")]
    [InlineData("demo.fbwave")]
    [InlineData("boot.bin")]
    [InlineData("APP.HEX")]
    [InlineData("DSP.out")]
    [InlineData("events.dat")]
    [InlineData("NO_EXTENSION")]
    public void NativeFileListAndTextUseTheSamePathRules(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = @"D:\项目\" + name;
        var source = new DragData([path], @"D:\another.dlog");
        Assert.True(FileDropData.Supported(source));
        Assert.Equal(0, source.Reads);
        Assert.Equal(path, FileDropData.Read(source));
        Assert.Equal(1, source.Reads);
        Assert.Equal(path, FileDropData.Read(new DragData(null, $" \"{path}\"\r\n")));
        Assert.Equal(path, FileDropData.Read(new DragData(null, new Uri(path).AbsoluteUri)));
    }

    [Fact]
    public void UnsupportedOrMultipleFilesNeverFallBackToText()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string path = @"C:\data\default.dlog";
        Assert.Null(FileDropData.Read(new DragData([path, path], path)));
        Assert.Equal(path + ".zip", FileDropData.Read(new DragData([path + ".zip"], path)));
        Assert.Null(FileDropData.Read(new DragData(["relative.bin"], path)));
        Assert.Null(FileDropData.Read(new DragData(null, null)));
        Assert.False(FileDropData.Supported(new DragData(null, null)));
    }

    [Fact]
    public void OnlyOptedInPagesAcceptMultipleShellFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        string[] paths = [@"D:\项目\主板.SchDoc", @"D:\项目\主板.PcbDoc", @"D:\打样.zip"];
        Assert.Equal(paths, FileDropData.ReadPaths(new DragData(paths, null), true));
        Assert.Null(FileDropData.ReadPaths(new DragData(paths, paths[0])));
        Assert.Null(FileDropData.ReadPaths(new DragData([paths[0], "relative"], paths[0]), true));
        Assert.Null(FileDropData.ReadPaths(new DragData(Enumerable.Repeat(paths[0], 129).ToArray(), null), true));
    }

    // Minimal shell payload. GetData hands ownership of its HGLOBAL to the receiver.
    private sealed class DragData(string[]? files, string? text) : IDataObject
    {
        public int Reads { get; private set; }

        public int QueryGetData(ref FORMATETC f) => f.tymed == TYMED.TYMED_HGLOBAL && f.dwAspect == DVASPECT.DVASPECT_CONTENT &&
            f.lindex == -1 && (f.cfFormat == 15 && files != null || f.cfFormat == 13 && text != null) ? 0 : 1;

        public void GetData(ref FORMATETC f, out STGMEDIUM medium)
        {
            Assert.Equal(0, QueryGetData(ref f));
            Reads++;
            int offset = f.cfFormat == 15 ? 20 : 0;
            byte[] data = Encoding.Unicode.GetBytes(offset == 0 ? text + "\0" : string.Join('\0', files!) + "\0\0");
            var bytes = new byte[offset + data.Length];
            if (offset != 0) { bytes[0] = 20; bytes[16] = 1; } // DROPFILES.pFiles and fWide
            data.CopyTo(bytes, offset);
            var memory = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            medium = new() { tymed = TYMED.TYMED_HGLOBAL, unionmember = memory };
        }

        public void GetDataHere(ref FORMATETC f, ref STGMEDIUM medium) => throw new NotSupportedException();
        public int GetCanonicalFormatEtc(ref FORMATETC f, out FORMATETC result) => throw new NotSupportedException();
        public void SetData(ref FORMATETC f, ref STGMEDIUM medium, bool release) => throw new NotSupportedException();
        public IEnumFORMATETC EnumFormatEtc(DATADIR dir) => throw new NotSupportedException();
        public int DAdvise(ref FORMATETC f, ADVF a, IAdviseSink sink, out int connection) => throw new NotSupportedException();
        public void DUnadvise(int c) => throw new NotSupportedException();
        public int EnumDAdvise(out IEnumSTATDATA? e) => throw new NotSupportedException();
    }
}
