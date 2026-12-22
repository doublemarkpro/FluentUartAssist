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

    [Fact]
    public void PcbColorsAreIndependentOfTrafficColorsAndValidateOnLoad()
    {
        string file = FileIn("appearance.json");
        var prefs = new AppearanceOptions(0x123456) { Board = new(TopMask: 0x670095, Holes: 0) };
        LocalFiles.Save(file, prefs);
        Assert.Equal(prefs, AppearanceOptions.Load(file));
        LocalFiles.Save(file, prefs with { Board = prefs.Board with { BottomMask = 0xffab1234 } });
        var loaded = AppearanceOptions.Load(file);
        Assert.Equal(prefs.Accent, loaded.Accent);
        Assert.Equal(PcbColors.Default, loaded.Board);
        File.WriteAllText(file, """{"Accent":123}""");
        Assert.Equal(new AppearanceOptions(123), AppearanceOptions.Load(file));
    }

    [Fact]
    public void TopOnlyEditsMigrateToBothFacesAndExplicitSettingsSurviveReload()
    {
        var edited = new PcbColors(TopMask: 0x663399, TopCopper: 0x554433);
        var linked = edited.ForDisplay();
        Assert.True(linked.LinkSides);
        Assert.Equal(edited.TopMask, linked.BottomMask);
        Assert.Equal(edited.TopCopper, linked.BottomCopper);
        var fromBack = (linked with { BottomMask = 0x121212 }).LinkFrom(true);
        Assert.Equal(0x121212u, fromBack.TopMask);
        var custom = (edited with { BottomMask = 0xab1234 }).ForDisplay();
        Assert.False(custom.LinkSides);
        Assert.Equal(0xab1234u, custom.BottomMask);
        var separate = edited with { LinkSides = false };
        string file = FileIn("options.json");
        LocalFiles.Save(file, new AppearanceOptions { Board = separate });
        Assert.Equal(separate, AppearanceOptions.Load(file).Board.ForDisplay());
    }

    [Fact]
    public void MultiSelectKeepsMatchingAltiumNamesSeparateAndDeduplicatesPaths()
    {
        string[] files = [FileIn("X.SchDoc"), FileIn("X.PcbDoc"), FileIn("Other.schdoc")];
        var groups = DrawingFiles.Group(files.Concat(files)).ToArray();
        Assert.Equal(files, groups.Select(g => Assert.Single(g)));
    }

    [Fact]
    public async Task PadHitAndOverlayFollowNetIndicesAcrossSidesAndRotatedViews()
    {
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0), At(40,20)));
        var a = board.GetOrAddNet("SIGNAL");
        var b = board.GetOrAddNet("GND");
        board.AddPad(new PcbPad { Layer=1, NetIndex=a, Location=At(5,10), Rotation=90, ShapeTop=PadShape.Rectangular,
            SizeTop=At(4,1), HoleSize=Coord.Zero });
        board.AddPad(new PcbPad { Layer=32, NetIndex=b, Location=At(5,10), SizeTop=At(2,2), HoleSize=Coord.Zero });
        board.AddPad(new PcbPad { Layer=74, NetIndex=a, Location=At(32,10), SizeTop=At(3,3), HoleSize=Coord.FromMm(1) });
        board.AddPad(new PcbPad { Layer=1, Location=At(6,4), SizeTop=At(2,2), HoleSize=Coord.Zero });
        board.AddVia(new PcbVia { Location=At(18,10), NetIndex=a, Diameter=Coord.FromMm(2) });
        board.AddTrack(new PcbTrack { Layer=1, NetIndex=a, Start=At(5,10), End=At(18,10), Width=Coord.FromMm(1) });
        board.AddTrack(new PcbTrack { Layer=32, NetIndex=a, Start=At(18,10), End=At(32,10), Width=Coord.FromMm(1) });
        board.AddTrack(new PcbTrack { Layer=1, NetIndex=b, Start=At(12,4), End=At(25,4), Width=Coord.FromMm(1) });
        var boundary = new[] { At(8,14), At(18,14), At(18,19), At(8,19) };
        var polygon = new PcbPolygon { Layer=1, Net="SIGNAL", Name="Top" };
        foreach (var vertex in boundary) polygon.AddVertex(vertex);
        board.AddPolygon(polygon);
        var region = new PcbRegion { Layer=1, PolygonIndex=0, NetIndex=ushort.MaxValue };
        region.SetOutline(boundary);
        board.AddRegion(region);
        string file = FileIn("net.PcbDoc");
        await new PcbDocWriter().WriteAsync(board, file);
        await using var drawing = await AltiumDrawing.OpenAsync(file);
        var net = Assert.IsType<DrawingNet>(drawing.NetAt(new(5,11.6), false));
        Assert.Equal("SIGNAL", net.Name);
        Assert.Equal(2, net.PadCount);
        Assert.Equal(1, net.ViaCount);
        Assert.Null(drawing.NetAt(new(3.8,10), false));
        Assert.Same(net, drawing.NetAt(new(6.2,10), false));
        Assert.Null(drawing.NetAt(new(5,10), false, [74]));
        Assert.Null(drawing.NetAt(new(6,4), false));
        Assert.Same(net, drawing.NetAt(new(12,10), false));
        Assert.Same(net, drawing.NetAt(new(25,10), true));
        Assert.Null(drawing.NetAt(new(25,10), false));
        Assert.Same(net, drawing.NetAt(new(12,16), false));
        Assert.Null(drawing.NetAt(new(12,16), false, [1], pour: PourMode.Hidden));
        Assert.Null(drawing.NetAt(new(12,16), false, surface: SurfaceLayers.Copper));
        Assert.Null(drawing.NetAt(new(12,10), false, surface: SurfaceLayers.Pours));
        Assert.Equal("GND", drawing.NetAt(new(5,10), true)?.Name);
        Assert.Equal("GND", drawing.NetAt(new(5,10), false, [32])?.Name);
        Assert.Same(net, drawing.NetAt(new(18,10), true));
        Assert.Same(net, drawing.NetAt(new(32,10), true));
        foreach (bool back in new[] { true, false })
        {
            var view = new GerberView(new(20,10), new(160,240), 10, 1, back) { Mirror=true };
            Assert.Same(net, drawing.NetAt(view.Board(view.Screen(new(32,10))), back));
            var render = new DrawingRender(drawing, view, 320,480,1,true,drawing.Preset(BoardSide.Stack),
                Surface: back ? null : SurfaceLayers.All);
            var baseline = render.Pixels(default);
            var pixels = (render with { Highlight=net }).Pixels(default);
            uint Color(int x, int y)
            {
                var p = view.Screen(new(x,y));
                return BitConverter.ToUInt32(pixels, ((int)p.Y*320 + (int)p.X)*4);
            }
            Assert.Equal(back ? 0xff53dcff : 0xffffe650, Color(12,10));
            Assert.Equal(back ? 0xffffe650 : 0xff53dcff, Color(25,10));
            Assert.NotEqual(0xffffe650, Color(15,4));
            if (!back)
            {
                // Hide the base artwork to isolate the net overlay for the saved pour.
                pixels = (render with { Highlight=net, Surface=SurfaceLayers.None }).Pixels(default);
                Assert.NotEqual(Color(24,16), Color(14,16));
            }
            Assert.Equal(baseline, render.Pixels(default));
        }
    }

    [Fact]
    public async Task CopperPickingRespectsHolesRotationsSweepAndVisibleLayers()
    {
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0), At(40,30)));
        var plane = board.GetOrAddNet("PLANE");
        var signal = board.GetOrAddNet("SIGNAL");
        var points = new[] { At(2,2), At(18,2), At(18,18), At(2,18) };
        var polygon = new PcbPolygon { Layer=1, Net="PLANE", Name="Copper" };
        foreach (var p in points) polygon.AddVertex(p);
        board.AddPolygon(polygon);
        var region = new PcbRegion { Layer=1, PolygonIndex=0 };
        region.SetOutline(points);
        region.Holes.Add([At(6,6), At(10,6), At(10,10), At(6,10)]);
        board.AddRegion(region);
        board.AddTrack(new PcbTrack { Start=At(3,12), End=At(16,12), Width=Coord.FromMm(.4), NetIndex=signal, Layer=1 });
        board.AddArc(new PcbArc { Layer=1, Center=At(25,10), Radius=Coord.FromMm(4), Width=Coord.FromMm(.5),
            StartAngle=315, EndAngle=45, NetIndex=signal });
        board.AddFill(new PcbFill { Layer=32, Corner1=At(20,22), Corner2=At(30,24), Rotation=90, NetIndex=plane });
        var file = FileIn("copper.PcbDoc");
        await new PcbDocWriter().WriteAsync(board,file);
        await using var drawing = await AltiumDrawing.OpenAsync(file);
        Assert.Null(drawing.NetAt(new(8,8), false, tolerance:.2));
        Assert.Equal("PLANE", drawing.NetAt(new(4,4), false)?.Name);
        Assert.Equal("SIGNAL", drawing.NetAt(new(9,12), false)?.Name);
        Assert.Equal("PLANE", drawing.NetAt(new(9,12), false, surface:SurfaceLayers.Pours)?.Name);
        Assert.Null(drawing.NetAt(new(4,4), false, [32]));
        Assert.Equal("SIGNAL", drawing.NetAt(new(29,10), false)?.Name);
        Assert.Null(drawing.NetAt(new(21,10), false));
        Assert.Null(drawing.NetAt(new(25,10), false));
        Assert.Null(drawing.NetAt(new(25,26), false));
        Assert.Equal("PLANE", drawing.NetAt(new(25,26), true)?.Name);
        Assert.Null(drawing.NetAt(new(28,23), true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SheetPickingUsesLabelsAndJunctionsWithoutShortingCrossovers(bool junction)
    {
        await using var sheet = new SchDocument();
        void Wire(int x, int y, int x2, int y2) => sheet.AddPrimitive(SchWire.Create()
            .From(Coord.FromMm(x), Coord.FromMm(y)).To(Coord.FromMm(x2), Coord.FromMm(y2)).Build());
        Wire(10,30,50,30);
        Wire(30,10,30,50);
        Wire(60,20,80,20);
        Wire(40,30,40,45);
        sheet.AddPrimitive(new SchNetLabel { Text="SIG", Location=At(10,30) });
        sheet.AddPrimitive(new SchNetLabel { Text="SIG", Location=At(60,20) });
        sheet.AddPrimitive(new SchNetLabel { Text="OTHER", Location=At(30,10) });
        if (junction) sheet.AddPrimitive(new SchJunction { Location=At(30,30) });
        string file = FileIn("wires.SchDoc");
        await new SchDocWriter().WriteAsync(sheet,file);
        await using var drawing = await AltiumDrawing.OpenAsync(file);
        var horizontal = Assert.IsType<DrawingNet>(drawing.NetAt(new(20,30),false,tolerance:.01));
        Assert.Same(horizontal,drawing.NetAt(new(74,20),false,tolerance:.01));
        Assert.Same(horizontal,drawing.NetAt(new(40,42),false,tolerance:.01));
        var vertical = Assert.IsType<DrawingNet>(drawing.NetAt(new(30,42),false,tolerance:.01));
        Assert.Equal(junction, horizontal == vertical);
        Assert.Equal(junction ? 4 : 3, horizontal.WireCount);
        Assert.Null(drawing.NetAt(new(55,40),false,tolerance:.2));
        var view = new GerberView(new(40,30),new(320,200),6,0,false) { Mirror = true };
        var render = new DrawingRender(drawing,view,640,400,1,true,[]);
        var before = render.Pixels(default);
        var highlighted = (render with { Highlight=horizontal }).Pixels(default);
        bool Marked(PcbPoint p)
        {
            var q = view.Screen(p);
            int i = ((int)q.Y*640 + (int)q.X)*4;
            return highlighted[i+2] > highlighted[i+1]+50 && highlighted[i+1] < 155;
        }
        Assert.True(Marked(new(74,20)));
        Assert.Equal(junction, Marked(new(30,42)));
        Assert.Equal(before,render.Pixels(default));
    }

    [Fact]
    public async Task PanReusesSchematicAtCorrectOffsetAndRebuildsAfterZoom()
    {
        await using var doc = new SchDocument();
        doc.AddPrimitive(new SchLabel { Text = "PFC电路", Location = At(60,60) });
        var file = FileIn("pan.SchDoc");
        await new SchDocWriter().WriteAsync(doc,file);
        await using var drawing = await AltiumDrawing.OpenAsync(file);
        var view = new GerberView(new(60,60),new(90,150),7,0,false);
        var render = new DrawingRender(drawing,view,620,320,1,true,[]);
        var a = render.Pixels(default);
        var b = (render with { View = view with { Origin = view.Origin + new PcbPoint(88,12) } }).Pixels(default);
        Assert.Contains(a, v => v < 120);
        for (int y=50; y<180; y++)
            Assert.True(a.AsSpan((y*620+60)*4,240*4).SequenceEqual(b.AsSpan(((y+12)*620+148)*4,240*4)));
        var zoomed = render with { View = view.Zoom(view.Origin, 1.6) };
        Assert.False(a.SequenceEqual(zoomed.Pixels(default)));
        Assert.Equal(a,render.Pixels(default));
    }
    private static CoordPoint At(double x, double y) => new(Coord.FromMm(x), Coord.FromMm(y));

    [Fact]
    public void IndependentDocumentsAndArchivesDoNotAbsorbLooseArtwork()
    {
        string[] paths = ["a/main.SchDoc", "a/main.gtl", "a/main.PcbDoc", "a/rev1.zip", "a/main.drl",
            "b/main.gtl", "a/rev2.ZIP", "a/MAIN.schdoc"];
        Assert.Collection(DrawingFiles.Group(paths),
            g => Assert.Equal([paths[0]],g),
            g => Assert.Equal([paths[1],paths[4]],g),
            g => Assert.Equal([paths[2]],g),
            g => Assert.Equal([paths[3]],g),
            g => Assert.Equal([paths[5]],g),
            g => Assert.Equal([paths[6]],g));
    }

    [Fact]
    public async Task DifferentChineseAnnotationsHaveDifferentGlyphsAndAreSearchable()
    {
        async Task<byte[]> Render(string text)
        {
            await using var doc = new SchDocument();
            doc.AddPrimitive(new SchLabel { Text = text, Location = At(60,60) });
            var file = FileIn(text + ".SchDoc");
            await new SchDocWriter().WriteAsync(doc, file);
            await using var drawing = await AltiumDrawing.OpenAsync(file);
            Assert.Contains(drawing.Items, item => item.Title == text && item.Detail == "图纸注释");
            var view = new GerberView(new(60,60), new(50,160), 8, 0, false);
            return new DrawingRender(drawing,view,480,240,1,true,[]).Pixels(default);
        }
        var source = await Render("PFC电路");
        var changed = await Render("PFC采样");
        Assert.False(source.SequenceEqual(changed));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 32)]
    public async Task SolidPreviewUsesRealPadWindowsDrillsAndMaskedTraces(bool back, int layer)
    {
        await using var board = new PcbDocument();
        board.SetBoardOutline(new CoordRect(At(0,0),At(40,20)));
        board.AddTrack(new PcbTrack { Layer=layer, Start=At(-6,8), End=At(25,8), Width=Coord.FromMm(1) });
        board.AddTrack(new PcbTrack { Layer=33-layer, Start=At(2,5), End=At(25,5), Width=Coord.FromMm(1) });
        board.AddPad(new PcbPad { Layer=layer, Location=At(22,8), HoleSize=Coord.Zero, SizeTop=At(3,3) });
        board.AddVia(new PcbVia { Location=At(10,8), HoleSize=Coord.FromMm(1), Diameter=Coord.FromMm(2) });
        string file = FileIn("surface.PcbDoc");
        await new PcbDocWriter().WriteAsync(board,file);
        await using var d = await AltiumDrawing.OpenAsync(file);
        var view = GerberView.Fit(d.Bounds,540,360,0,back);
        var render = new DrawingRender(d,view,540,360,1,true,[],Surface:SurfaceLayers.All);
        var original = render.Pixels(default);
        SKColor Sample(byte[] b, int x, int y)
        {
            var p = view.Screen(new(x,y));
            var k = ((int)p.Y*540 + (int)p.X)*4;
            return new SKColor(b[k+2], b[k+1], b[k], b[k+3]);
        }
        Assert.Equal(SKColors.White, Sample(original,-2,8));
        Assert.Equal(new SKColor(0xffffcf5a), Sample(original,22,8));
        Assert.Equal(new SKColor(0xff050d19), Sample(original,10,8));
        var palette = new PcbColors(TopMask:0xa43884,BottomMask:0xc44c32,Pads:0xddbb66,Holes:0x330011);
        var custom = render with { Colors = palette };
        var changed = custom.Pixels(default);
        Assert.NotEqual(Sample(original,7,12), Sample(changed,7,12));
        Assert.Equal(new SKColor(0xffddbb66), Sample(changed,22,8));
        Assert.Equal(new SKColor(0xff330011), Sample(changed,10,8));
        var other = back ? palette with { TopMask=0 } : palette with { BottomMask=0 };
        Assert.Equal(changed,(custom with { Colors=other }).Pixels(default));
        // The test includes an overhanging track. Reflect about the board centre,
        // which can differ from the centre of the document's framing bounds.
        var reflected = custom with { View = view.ToggleMirror(view.Screen(new(20,10))) };
        var reflectedPixels = reflected.Pixels(default);
        Assert.Equal(Sample(changed,22,8),Sample(reflectedPixels,18,8));
        Assert.Equal(Sample(changed,10,8),Sample(reflectedPixels,30,8));
        Assert.NotEqual(Sample(original,7,8), Sample(original,7,5));
        Assert.Equal(Sample(original,7,12), Sample(original,7,5));
        var bare = render with { Surface = SurfaceLayers.All & ~SurfaceLayers.Mask };
        Assert.NotEqual(Sample(original,7,8), Sample(bare.Pixels(default),7,8));
        using var image = render.Paint(default);
        var pad = view.Screen(new(22,8));
        Assert.Equal(Sample(original,22,8), image.GetPixel((int)pad.X,(int)pad.Y));
        Assert.Equal(original, render.Pixels(default));
    }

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
        using var image = render.Paint(default);
        Assert.Equal(SKColors.White,image.GetPixel(0,0));
        var pad = view.Screen(new(10,5));
        var red = image.GetPixel((int)pad.X,(int)pad.Y);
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
