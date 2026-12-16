using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class PointBookTests
{
    [Fact]
    public void MixedStationsAndAreasGenerateCorrectInitialWords()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.csv");
        try
        {
            File.WriteAllText(path, "站号,功能码,地址,名称,类型,字节序,比例,初值\n1,03,0,\"温度,1\",Float,CDAB,1,25.5\n1,03,2,湿度,UInt16,AB,0.1,52\n1,01,0,开关,,,1,1\n2,04,10,V,WORD,,0.01,12.5");
            var data = PointBook.Load(path);
            Assert.Equal(3, data.Master.Groups.Length);
            var stations = new SlaveStations(data.CreateSlave());
            Assert.Equal(new ushort[] { 0, 0x41cc, 520 }, stations.Read(1, 2, 0, 3));
            Assert.Equal((ushort)1, stations.Read(1, 0, 0, 1)[0]);
            Assert.Equal((ushort)1250, stations.Read(2, 3, 10, 1)[0]);
            Assert.Equal(4, data.Master.Groups[0].Fields[1].ByteOffset);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SplitByLimitAndRoundTrip()
    {
        var book = PointBook.Parse("测试", [["Name","Address"], ["A","0"], ["B","0x7C"], ["C","125"]]);
        Assert.Equal(2, book.Master.Groups.Length);
        Assert.Equal(125, book.Master.Groups[0].Count);
        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.json");
        try
        {
            LocalFiles.Save(file, book);
            Assert.Equal(125, PointBook.Load(file).Master.Groups[1].Address);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("A", "65536", "UInt16")]
    [InlineData("A", "0", "Bad")]
    [InlineData("", "1", "Int16")]
    public void InvalidRowIsRejected(string name, string address, string type) =>
        Assert.Throws<ArgumentException>(() => PointBook.Parse("t", [["Name","Address","Type"], [name,address,type]]));
}
