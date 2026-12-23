using System.Text;
using FluentUartAssist.Core;
using FluentUartAssist.Drawings;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Writers;
using OriginalCircuit.Eda.Primitives;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class DrawingLinkTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fb-links-");
    public void Dispose() => _root.Delete(true);

    private string FileIn(string path)
    {
        string result = Path.Combine(_root.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(result)!);
        return result;
    }

    private static CoordPoint At(int x, int y) => new(Coord.FromMm(x), Coord.FromMm(y));

    private async Task<AltiumDrawing> Sheet(string path, string first = "CLK", string designator = "U3")
    {
        await using var sheet = new SchDocument();
        var part = new SchComponent { LibReference="AMP", Location=At(5,10) };
        part.AddParameter(new SchParameter { Name="Designator", Value=designator });
        for (int i = 1; i <= 3; i++)
        {
            int y = i*10;
            part.AddPin(new SchPin { Designator=i.ToString(), Location=At(5,y), Length=Coord.FromMm(5) });
            sheet.AddPrimitive(SchWire.Create().From(Coord.FromMm(10), Coord.FromMm(y))
                .To(Coord.FromMm(35), Coord.FromMm(y)).Build());
            if (i > 1 || first.Length > 0)
                sheet.AddPrimitive(new SchNetLabel { Text=i == 1 ? first : i == 2 ? "GND" : "SHEET_ONLY", Location=At(20,y) });
        }
        sheet.AddComponent(part);
        var file = FileIn(path);
        await new SchDocWriter().WriteAsync(sheet,file);
        return await AltiumDrawing.OpenAsync(file);
    }

    private async Task<AltiumDrawing> Board(string path, string first = "CLK", bool crossed = false)
    {
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0),At(50,50)));
        board.AddComponent(new PcbComponent { Designator="U3", Pattern="AMP", X=Coord.FromMm(5), Y=Coord.FromMm(10) });
        for (int i=1; i<=2; i++)
            board.AddPad(new PcbPad { Layer=1, ComponentIndex=0, Designator=(crossed ? 3-i : i).ToString(),
                NetIndex=board.GetOrAddNet(i == 1 ? first : "GND"), Location=At(15,i*10), SizeTop=At(2,2), HoleSize=Coord.Zero });
        var file = FileIn(path);
        await new PcbDocWriter().WriteAsync(board,file);
        return await AltiumDrawing.OpenAsync(file);
    }

    private static DrawingNet Hit(AltiumDrawing doc, int y) =>
        Assert.IsType<DrawingNet>(doc.NetAt(new PcbPoint(15,y),false,tolerance:.01));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectPairsDifferentNamesAndSubfoldersInBothDirections(bool legacy)
    {
        var encoding = legacy ? CodePagesEncodingProvider.Instance.GetEncoding(936)! : Encoding.UTF8;
        File.WriteAllText(FileIn("控制器.PrjPcb"),
            "[Design]\r\n[Document1]\r\nDocumentPath=图纸\\信号.SchDoc\r\n[Document2]\r\nDocumentPath=PCB\\主板.PcbDoc\r\n", encoding);
        await using var schematic = await Sheet("图纸/信号.SchDoc");
        await using var board = await Board("PCB/主板.PcbDoc","clk");
        await using var backup = await Board("PCB/主板 - 副本.PcbDoc");
        var sch = new DrawingLink(schematic,[]);
        Assert.False(sch.Available);
        sch.Select(Hit(schematic,10));
        var pcb = new DrawingLink(board,[sch]);
        var unrelated = new DrawingLink(backup,[sch,pcb]);
        Assert.False(unrelated.Available);
        Assert.True(sch.Enabled && pcb.Enabled);
        Assert.Same(Hit(board,10),pcb.Net);
        Assert.NotSame(sch.Net,pcb.Net);
        pcb.Select(Hit(board,20));
        Assert.Same(Hit(schematic,20),sch.Net);
        Assert.Null(unrelated.Net);
        sch.Select(Hit(schematic,30));
        Assert.Null(pcb.Net);
        Assert.Equal("SHEET_ONLY",pcb.Unmatched);
        pcb.Select(null);
        Assert.Null(sch.Net);
        Assert.Null(pcb.Unmatched);
        pcb.Select(Hit(board,10));
        pcb.Close();
        Assert.False(sch.Available);
        Assert.Same(Hit(schematic,10),sch.Net);
    }

    [Fact]
    public async Task StandalonePairIsLocalToFolderAndSessionAndCanPause()
    {
        await using var board = await Board("a/main.PcbDoc");
        await using var sheet = await Sheet("a/MAIN.SchDoc");
        await using var other = await Sheet("b/main.SchDoc");
        var pcb = new DrawingLink(board,[]);
        var unrelated = new DrawingLink(other,[pcb]);
        var sch = new DrawingLink(sheet,[pcb,unrelated]);
        Assert.True(sch.Enabled);
        Assert.False(unrelated.Enabled);
        pcb.Select(Hit(board,10));
        sch.SetEnabled(false);
        sch.Select(Hit(sheet,20));
        Assert.Same(Hit(board,10),pcb.Net);
        Assert.Null(unrelated.Net);
        sch.SetEnabled(true);
        Assert.Same(Hit(board,20),pcb.Net);
        Assert.Null(new DrawingLink(board,[]).Net);
        sch.Select(null);
        Assert.Null(pcb.Net);
    }

    [Fact]
    public async Task MultipleSheetsShareSelectionOnlyThroughAnOpenBoard()
    {
        File.WriteAllText(FileIn("main.PrjPcb"),
            "[Design]\n[Document1]\nDocumentPath=a.SchDoc\n[Document2]\nDocumentPath=b.SchDoc\n[Document3]\nDocumentPath=main.PcbDoc\n");
        await using var sheetA = await Sheet("a.SchDoc");
        await using var sheetB = await Sheet("b.SchDoc","LOCAL","U5");
        await using var board = await Board("main.PcbDoc");
        var a = new DrawingLink(sheetA,[]);
        var b = new DrawingLink(sheetB,[a]);
        a.Select(Hit(sheetA,20));
        Assert.False(a.Available);
        Assert.Null(b.Net);
        var pcb = new DrawingLink(board,[a,b]);
        Assert.Same(Hit(board,20),pcb.Net);
        Assert.Same(Hit(sheetB,20),b.Net);
        b.Select(Hit(sheetB,30));
        Assert.Null(a.Net);
        Assert.Null(pcb.Net);
        pcb.Select(Hit(board,10));
        Assert.Same(Hit(sheetA,10),a.Net);
        Assert.Null(b.Net);
        Assert.Equal("CLK",b.Unmatched);
    }

    [Fact]
    public async Task AmbiguousProjectMembershipDisablesPairingEvenWithMatchingFilenames()
    {
        File.WriteAllText(FileIn("a.PrjPcb"),
            "[Design]\n[Document1]\nDocumentPath=main.SchDoc\n[Document2]\nDocumentPath=main.PcbDoc\n");
        File.WriteAllText(FileIn("b.PrjPcb"),"[Design]\n[Document1]\nDocumentPath=main.SchDoc\n");
        await using var sheet = await Sheet("main.SchDoc");
        await using var board = await Board("main.PcbDoc");
        var sch = new DrawingLink(sheet,[]);
        var pcb = new DrawingLink(board,[sch]);
        Assert.False(pcb.Available);
        Assert.False(sch.Available);
    }

    [Fact]
    public async Task PinMatchCannotOverrideAConflictingNameOnReturn()
    {
        await using var board = await Board("main.PcbDoc","SHEET_ONLY");
        await using var sheet = await Sheet("main.SchDoc");
        var pcb = new DrawingLink(board,[]);
        var sch = new DrawingLink(sheet,[pcb]);
        sch.Select(Hit(sheet,10));
        Assert.Null(pcb.Net);
        pcb.Select(Hit(board,10));
        Assert.Null(sch.Net);
    }

    [Fact]
    public async Task PinIdentityCanResolveAnAutomaticallyNamedNet()
    {
        await using var board = await Board("main.PcbDoc","NetR20_2");
        await using var sheet = await Sheet("main.SchDoc","");
        var pcb = new DrawingLink(board,[]);
        var sch = new DrawingLink(sheet,[pcb]);
        var source = Hit(sheet,10);
        Assert.NotEqual("NetR20_2",source.Name);
        sch.Select(source);
        Assert.Same(Hit(board,10),pcb.Net);
        pcb.Select(pcb.Net);
        Assert.Same(source,sch.Net);
    }

    [Fact]
    public async Task ContradictoryTerminalsBlockANameMatch()
    {
        await using var board = await Board("board.PcbDoc",crossed:true);
        await using var sheet = await Sheet("board.SchDoc");
        var pcb = new DrawingLink(board,[]);
        var sch = new DrawingLink(sheet,[pcb]);
        sch.Select(Hit(sheet,20));
        Assert.Null(pcb.Net);
        Assert.Equal("GND",pcb.Unmatched);
    }
}
