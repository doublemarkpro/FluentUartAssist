using FluentUartAssist.Core;
using FluentUartAssist.Drawings;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Writers;
using OriginalCircuit.Eda.Primitives;
using SkiaSharp;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class HardwareDrawingTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("fb-draw-");
    private string FileIn(string name) => Path.Combine(_temp.FullName, name);
    public void Dispose() => _temp.Delete(true);
    private static CoordPoint At(double x, double y) => new(Coord.FromMm(x), Coord.FromMm(y));

    [Fact]
    public async Task ReadBinaryPcbAndFilterTheTwoFacesWithoutTouchingTheInput()
    {
        string file = FileIn("测试.PcBDoc");
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0), At(40,25)));
        board.AddTrack(new PcbTrack { Layer=1, Start=At(1,5), End=At(20,5), Width=Coord.FromMm(1) });
        board.AddTrack(new PcbTrack { Layer=32, Start=At(4,10), End=At(34,10), Width=Coord.FromMm(1) });
        board.AddTrack(new PcbTrack { Layer=2, Start=At(4,15), End=At(34,15), Width=Coord.FromMm(1) });
        board.AddVia(new PcbVia { Location=At(20,5) });
        board.AddComponent(new PcbComponent { Designator="U8", Pattern="TSSOP", X=Coord.FromMm(7), Y=Coord.FromMm(8) });
        await new PcbDocWriter().WriteAsync(board, file);
        var original = await File.ReadAllBytesAsync(file);
        await using var drawing = await AltiumDrawing.OpenAsync(file);
        Assert.True(drawing.IsBoard);
        Assert.Equal("U8",Assert.Single(drawing.Items).Title);
        Assert.Equal(7,drawing.Items[0].Point.X,4);
        Assert.Contains(1,drawing.Preset(BoardSide.Front));
        Assert.DoesNotContain(32,drawing.Preset(BoardSide.Front));
        Assert.Contains(32,drawing.Preset(BoardSide.Back));
        Assert.DoesNotContain(1,drawing.Preset(BoardSide.Back));
        Assert.Contains(2,drawing.Preset(BoardSide.Stack));
        var view = GerberView.Fit(drawing.Bounds,500,400,0,false);
        var render = new DrawingRender(drawing,view,500,400,1,true,drawing.Preset(BoardSide.Front));
        var front = render.Pixels(default);
        Assert.True(front.Distinct().Count() > 10);
        Assert.False(front.SequenceEqual((render with { Layers = [] }).Pixels(default)));
        Assert.False(front.SequenceEqual((render with { Layers=drawing.Preset(BoardSide.Back), View=view with { Back=true } }).Pixels(default)));
        var export = FileIn("board.png");
        render.Export(export);
        using var png = SKBitmap.Decode(export);
        Assert.Equal(SKColors.White,png.GetPixel(0,0));
        var pad = view.Screen(new(10,5));
        var red = png.GetPixel((int)pad.X,(int)pad.Y);
        Assert.True(red.Red > red.Blue);
        Assert.Equal(original,await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task PourDisplayModesAreReversibleAndPreserveTracks()
    {
        string path = FileIn("pour.PcbDoc");
        await using var pcb = new PcbDocument();
        pcb.SetBoardOutline(new CoordRect(At(0,0),At(40,25)));
        var region = new PcbRegion { Layer=1, PolygonIndex=0, SubPolyIndex=0 };
        region.SetOutline([At(2,2),At(38,2),At(38,23),At(2,23)]);
        pcb.AddRegion(region);
        pcb.AddTrack(new PcbTrack { Layer=1, Start=At(5,5), End=At(20,5), Width=Coord.FromMm(1) });
        await new PcbDocWriter().WriteAsync(pcb,path);
        await using var drawing = await AltiumDrawing.OpenAsync(path);
        Assert.True(drawing.HasPours);
        var view = GerberView.Fit(drawing.Bounds,500,400,0,false);
        var render = new DrawingRender(drawing,view,500,400,1,true,drawing.Preset(BoardSide.Front));
        var full = render with { Pour = PourMode.Full };
        var hidden = render with { Pour = PourMode.Hidden };
        var original = full.Pixels(default);
        var faded = render.Pixels(default);
        var traces = hidden.Pixels(default);
        int Red(byte[] pixels, int y)
        {
            var p = view.Screen(new(10,y));
            return pixels[((int)p.Y * 500 + (int)p.X) * 4 + 2];
        }
        Assert.True(Red(original,10) > Red(faded,10));
        Assert.True(Red(faded,10) > Red(traces,10));
        Assert.Equal(Red(original,5),Red(traces,5));
        Assert.Equal(original,full.Pixels(default));
    }

    [Fact]
    public async Task SchDocIndexesPartsLabelsAndPortsAndPaintsWhitePaperInDarkMode()
    {
        string file = FileIn("原理图.SchDoc");
        await using var doc = new SchDocument();
        var part = new SchComponent { LibReference="OpAmp", Location=At(30,40) };
        part.AddParameter(new SchParameter { Name="Designator", Value="IC7" });
        doc.AddComponent(part);
        doc.AddPrimitive(new SchNetLabel { Text="SPI_CLK", Location=At(55,45) });
        doc.AddPrimitive(new SchPort { Name="DAC_OUT", Location=At(65,55) });
        await new SchDocWriter().WriteAsync(doc,file);
        await using var sheet = await AltiumDrawing.OpenAsync(file);
        Assert.False(sheet.IsBoard);
        Assert.Contains(sheet.Items,i=>i.Title=="IC7");
        Assert.Contains(sheet.Items,i=>i.Title=="DAC_OUT");
        Assert.Equal(55, sheet.Items.Single(i=>i.Title=="SPI_CLK").Point.X,4);
        var view=GerberView.Fit(sheet.Bounds,800,600,0,false);
        var render=new DrawingRender(sheet,view,800,600,1,false,[]);
        var pixels=render.Pixels(default);
        Assert.True(pixels.Distinct().Count()>10);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(()=>render.Pixels(stop.Token));
    }

    [Theory]
    [InlineData("a.pcbdoc")]
    [InlineData("b.SCHDOC")]
    public async Task RejectTextAndRespectCancellation(string name)
    {
        var path = FileIn(name);
        await File.WriteAllTextAsync(path, "|RECORD=1|Designator=R5");
        Assert.True(AltiumDrawing.Supports(path));
        Assert.False(AltiumDrawing.Supports("sample.zip"));
        await Assert.ThrowsAsync<InvalidDataException>(()=>AltiumDrawing.OpenAsync(path));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>AltiumDrawing.OpenAsync(path,new(true)));
    }

    [Fact]
    public async Task PanelDoesNotLoadExternalBoardReferences()
    {
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0),At(90,60)));
        board.AddEmbeddedBoard(new PcbEmbeddedBoard { DocumentPath="missing.PcbDoc", X2Location=Coord.FromMm(10),
            Y2Location=Coord.FromMm(10), ColCount=3, RowCount=2 });
        string path = FileIn("panel.PcbDoc");
        await new PcbDocWriter().WriteAsync(board,path);
        await using var panel = await AltiumDrawing.OpenAsync(path);
        Assert.Contains(panel.Warnings, text=>text.Contains("排布轮廓"));
        Assert.Single(_temp.GetFiles());
    }
}
