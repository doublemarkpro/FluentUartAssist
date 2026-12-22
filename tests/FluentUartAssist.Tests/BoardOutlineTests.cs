using FluentUartAssist.Core;
using FluentUartAssist.Drawings;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Serialization.Writers;
using OriginalCircuit.Eda.Primitives;
using SkiaSharp;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class BoardOutlineTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("fb-outline-");
    private static CoordPoint At(double x, double y) => new(Coord.FromMm(x), Coord.FromMm(y));
    public void Dispose() => _temp.Delete(true);

    private static void Line(PcbDocument board, int layer, CoordPoint start, CoordPoint end) =>
        board.AddTrack(new PcbTrack { Layer=layer, Start=start, End=end, Width=Coord.FromMm(.15) });

    private static void Box(PcbDocument board, int layer, double x, double y, double width, double height)
    {
        Line(board,layer,At(x,y),At(x+width,y));
        Line(board,layer,At(x,y+height),At(x,y));
        Line(board,layer,At(x+width,y+height),At(x+width,y));
        Line(board,layer,At(x+width,y+height),At(x,y+height));
    }

    private async Task<AltiumDrawing> Read(PcbDocument board)
    {
        var file = Path.Combine(_temp.FullName,"test.PcbDoc");
        await new PcbDocWriter().WriteAsync(board,file);
        return await AltiumDrawing.OpenAsync(file);
    }

    [Theory]
    [InlineData(57,OutlineSource.Mechanical1)]
    [InlineData(56,OutlineSource.KeepOut)]
    public async Task LegacyPerimeterFitsWithoutNotesAndStaysVisibleOnBothSides(int layer, OutlineSource expected)
    {
        await using var board = new PcbDocument();
        Box(board,layer,10,10,40,25);
        Line(board,layer,At(100,120),At(240,120));
        Line(board,1,At(12,14),At(48,32));
        await using var drawing = await Read(board);
        Assert.Equal(expected,drawing.AutomaticOutline?.Source);
        var bounds = drawing.FrameBounds(OutlineSource.Auto);
        Assert.Equal(40,bounds.Width,4);
        Assert.Equal(25,bounds.Height,4);
        foreach (var side in Enum.GetValues<BoardSide>())
        {
            var layers = drawing.Preset(side);
            Assert.DoesNotContain(layer,layers);
            var view = GerberView.Fit(bounds,540,400,1,side==BoardSide.Back);
            var frame = new DrawingRender(drawing,view,540,400,1,true,layers);
            string path = Path.Combine(_temp.FullName,side+".png");
            frame.Export(path);
            using var png = SKBitmap.Decode(path);
            var edge = view.Screen(new(10,20));
            var corner = view.Screen(new(12,12));
            Assert.True(png.GetPixel((int)edge.X,(int)edge.Y).Green > 90);
            Assert.True(png.GetPixel((int)corner.X,(int)corner.Y).Red < 80);
            Assert.Equal(SKColors.White,png.GetPixel(0,0));
        }
    }

    [Fact]
    public async Task RoundedCornersJoinReversedTracksAndIgnoreInteriorKeepout()
    {
        await using var board = new PcbDocument();
        Line(board,56,At(0,0),At(38,0));
        Line(board,56,At(40,20),At(40,2));
        Line(board,56,At(0,20),At(40,20));
        Line(board,56,At(0,0),At(0,20));
        board.AddArc(new PcbArc { Layer=56, Center=At(38,2), Radius=Coord.FromMm(2), StartAngle=270, EndAngle=0 });
        Box(board,56,10,5,6,6);
        Line(board,1,At(3,3),At(37,17));
        await using var drawing = await Read(board);
        var frame = Assert.IsType<BoardOutline>(drawing.AutomaticOutline);
        Assert.Equal(OutlineSource.KeepOut,frame.Source);
        Assert.True(frame.Points.Length > 20);
        Assert.Equal(40,frame.Bounds.Width,4);
        Assert.Equal(20,frame.Bounds.Height,4);
    }

    [Fact]
    public async Task MatchingRoutedPerimetersOverrideASlightlyLargerRectangle()
    {
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0), At(44,34)));
        CoordPoint[] path = [At(2,2), At(42,2), At(42,28), At(38,32), At(2,32)];
        for (int i = 0; i < path.Length; i++)
        {
            Line(board,57,path[i],path[(i+1)%path.Length]);
            Line(board,56,path[(i+1)%path.Length],path[i]);
        }
        Line(board,1,At(3,3),At(40,30));
        await using var drawing = await Read(board);
        Assert.Equal(40, drawing.AutomaticOutline!.Bounds.Width, 4);
        Assert.Equal(44, drawing.Outline(OutlineSource.BoardShape)!.Bounds.Width, 4);
    }

    [Fact]
    public async Task InternalKeepoutCannotReplaceTheBoard()
    {
        await using var board = new PcbDocument();
        Box(board,56,3,2,4,4);
        Line(board,1,At(0,0),At(35,20));
        await using var drawing = await Read(board);
        Assert.Null(drawing.AutomaticOutline);
        Assert.NotNull(drawing.Outline(OutlineSource.KeepOut));
    }

    [Fact]
    public async Task IncompleteDraftIsOnlyOfferedAsRawLines()
    {
        await using var board = new PcbDocument();
        Line(board,57,At(0,0),At(45,0));
        Line(board,57,At(45,0),At(45,30));
        Line(board,57,At(45,30),At(0,30));
        Line(board,57,At(0,30),At(0,1));
        await using var drawing = await Read(board);
        Assert.Null(drawing.AutomaticOutline);
        Assert.False(drawing.Outline(OutlineSource.Mechanical1)!.Closed);
        var view = GerberView.Fit(drawing.Bounds,500,400,0,false);
        var raw = new DrawingRender(drawing,view,500,400,1,true,[],Outline:OutlineSource.Mechanical1);
        var pixels = raw.Pixels(default);
        Assert.Contains(pixels, b => b < 160);
        Assert.Equal(255,pixels[(200*500+250)*4]);
    }

    [Theory]
    [InlineData(45,OutlineSource.BoardShape)]
    [InlineData(250,OutlineSource.Mechanical1)]
    public async Task AutomaticPrefersUsableNativeShapeAndManualOverrideRestoresIt(double nativeWidth, OutlineSource expected)
    {
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0),At(nativeWidth,30)));
        Box(board,57,1,1,40,25);
        Box(board,56,10,8,7,5);
        Line(board,1,At(2,2),At(39,24));
        await using var drawing = await Read(board);
        Assert.Equal(expected,drawing.AutomaticOutline?.Source);
        Assert.Equal(3,drawing.Outlines.Length);
        var view = GerberView.Fit(drawing.Bounds,600,400,0,false);
        var render = new DrawingRender(drawing,view,600,400,1,true,[],Outline:OutlineSource.BoardShape);
        var native = render.Pixels(default);
        var manual = render with { Outline=OutlineSource.Mechanical1 };
        Assert.False(native.SequenceEqual(manual.Pixels(default)));
        Assert.Equal(native,render.Pixels(default));
        Assert.Equal(40,drawing.FrameBounds(OutlineSource.Mechanical1).Width,4);
    }
}
