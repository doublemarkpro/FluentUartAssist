using System.IO.Compression;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class GerberTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("fb-gerber-");
    private const string Header = "%FSLAX24Y24*%%MOMM*%%ADD10C,0.4*%D10*";
    private static string Sample => Path.Combine(AppContext.BaseDirectory, "USB-UART_RevB.zip");
    private string FileWith(string name, string text)
    {
        string path = Path.Combine(_temp.FullName, name);
        File.WriteAllText(path,text);
        return path;
    }

    public void Dispose() => _temp.Delete(true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MirrorReflectsTheScreenWithoutChangingSideOrMeasurement(bool back)
    {
        var board = GerberBoard.Open([Sample]);
        var layers = GerberStyle.Preset(board, back ? BoardSide.Back : BoardSide.Front);
        var pivot = new PcbPoint(385,307);
        for (int turns = 0; turns < 4; turns++)
        {
            var view = GerberView.Fit(board.Bounds, 810,630,turns,back).Zoom(new(220,302),1.4);
            var mirrored = view.ToggleMirror(pivot);
            Assert.Equal(back,mirrored.Back);
            Assert.True(mirrored.Mirror);
            foreach (var hole in new[] { new PcbPoint(3,3), new PcbPoint(57,37) })
            {
                var before = view.Screen(hole);
                var after = mirrored.Screen(hole);
                Assert.Equal(2*pivot.X-before.X,after.X,7);
                Assert.Equal(before.Y,after.Y,7);
                Assert.Equal(0,(mirrored.Board(after)-hole).Length,7);
                Assert.Equal(0,(mirrored.Snap(after+new PcbPoint(2,-1),layers,9)-hole).Length,7);
                Assert.Equal(0,(mirrored.ToggleMirror(pivot).Screen(hole)-before).Length,7);
            }
        }
    }

    [Fact]
    public void ShippedArchiveIsARealTwoSidedBoard()
    {
        var board = GerberBoard.Open([Sample]);
        Assert.Empty(board.Warnings);
        Assert.Equal(8, board.Layers.Length);
        var profile = board.Profile!.Value;
        Assert.Equal(60,profile.Width,5);
        Assert.Equal(40,profile.Height,5);
        var front = GerberStyle.Preset(board,BoardSide.Front);
        Assert.Equal(5,front.Count(l => l.Visible));
        Assert.False(front.Single(l => l.Layer.Kind == GerberKind.BottomCopper).Visible);
        var stack = GerberStyle.Preset(board,BoardSide.Stack);
        Assert.True(stack.Single(l => l.Layer.Kind == GerberKind.BottomCopper).Visible);
        Assert.False(stack.Single(l => l.Layer.Kind == GerberKind.TopMask).Visible);
        var layers = GerberStyle.Preset(board,BoardSide.Back);
        foreach (int turn in Enumerable.Range(0,4))
        {
            var view = GerberView.Fit(board.Bounds,920,720,turn,true);
            var p = view.Screen(new(3,37));
            var zoomed = view.Zoom(p,3.5);
            Assert.True((p-zoomed.Screen(new(3,37))).Length < .00001);
            var a = zoomed.Snap(p+new PcbPoint(1,-2),layers,9);
            var b = zoomed.Snap(zoomed.Screen(new(57,37)),layers,9);
            Assert.Equal(54,(b-a).Length,5);
            Assert.Equal(0,(b-a).Y,5);
        }
    }

    [Theory]
    [InlineData("foo.gtl", GerberKind.TopCopper)]
    [InlineData("foo.GBS", GerberKind.BottomMask)]
    [InlineData("foo.GTP", GerberKind.TopPaste)]
    [InlineData("test-B_Silkscreen.gbr", GerberKind.BottomSilk)]
    [InlineData("test-F_Cu.gbr", GerberKind.TopCopper)]
    [InlineData("test-In3_Cu.gbr", GerberKind.Inner)]
    [InlineData("test-Edge_Cuts.gbr", GerberKind.Outline)]
    [InlineData("Board.GM1", GerberKind.Outline)]
    [InlineData("Board.GKO", GerberKind.Outline)]
    [InlineData("Board-Mechanical 1.gbr", GerberKind.Outline)]
    [InlineData("Board_Keep-Out_Layer.gbr", GerberKind.Outline)]
    [InlineData("Board-Mechanical 10.gbr", GerberKind.Other)]
    [InlineData("Gerber_BottomLayer.GBL", GerberKind.BottomCopper)]
    [InlineData("ok/tl", GerberKind.TopCopper)]
    [InlineData("L3", GerberKind.Inner)]
    [InlineData("board.TS", GerberKind.TopMask)]
    [InlineData("bo.gbr", GerberKind.BottomSilk)]
    public void RecognizesCommonNames(string file, GerberKind kind) =>
        Assert.Equal(kind,GerberBoard.Identify(file,""));

    [Fact]
    public void CamArchiveSeparatesFacesAndExcludesMachiningNotesFromFit()
    {
        string path = Path.Combine(_temp.FullName, "cam.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (string name in "tl bl l2 l3 ts bs to bo drl ko vcut qrt".Split(' '))
            {
                using var writer = new StreamWriter(zip.CreateEntry("fab/ok/" + name).Open());
                writer.Write("G04 -- layer:" + name + "*" + Header);
                writer.Write(name == "vcut" ? "X900000Y30000D03*M02*" : "X20000Y30000D03*M02*");
            }
            foreach (string name in new[] { "data.ddw", "extras.tgz", "binary" })
            {
                using var file = zip.CreateEntry(name).Open();
                file.Write("\0%FS\0"u8);
            }
        }
        var board = GerberBoard.Open([path]);
        Assert.Empty(board.Warnings);
        Assert.Equal(12, board.Layers.Length);
        Assert.DoesNotContain(board.Layers, l => l.Kind == GerberKind.Other);
        Assert.Equal("VCUT", board.Layers.Single(l => l.Kind == GerberKind.VCut).Code);
        Assert.Equal("QRT", board.Layers.Single(l => l.Kind == GerberKind.TopMark).Code);
        string Visible(BoardSide side) => string.Join(' ', GerberStyle.Preset(board, side)
            .Where(l => l.Visible).Select(l => l.Layer.Code).Order(StringComparer.Ordinal));
        Assert.Equal("DRL KO TL TO TS", Visible(BoardSide.Front));
        Assert.Equal("BL BO BS DRL KO", Visible(BoardSide.Back));
        Assert.Equal("BL DRL KO L2 L3 TL", Visible(BoardSide.Stack));
        var stack = GerberStyle.Preset(board, BoardSide.Stack);
        Assert.Equal(2, stack.Where(l => l.Layer.Kind == GerberKind.Inner).Select(l => l.Shade).Distinct().Count());
        Assert.True(board.Bounds.Width > 80);
        Assert.Equal(.4, GerberStyle.VisibleBounds(board, stack).Width, 5);
    }

    [Fact]
    public void CamHeaderSurvivesRenamingAndX2HasPriority()
    {
        const string comment = "G04 -- layer:TL*";
        Assert.Equal(GerberKind.BottomCopper, GerberBoard.Identify("tl", comment + "%TF.FileFunction,Copper,L4,Bot*%"));
        var top = FileWith("first.gbr", comment + Header + "X0Y0D03*M02*");
        var holes = FileWith("board.drl", Header + "X10000Y30000D03*M02*");
        var board = GerberBoard.Open([top, holes]);
        Assert.Empty(board.Warnings);
        Assert.Equal(GerberKind.TopCopper, board.Layers[0].Kind);
        Assert.Equal("TL", board.Layers[0].Code);
        Assert.Equal(GerberKind.Drill, board.Layers[1].Kind);
        Assert.Equal(new PcbPoint(1,3), board.Layers[1].Anchors[0]);
    }

    [Fact]
    public void UnknownLayersStartIsolatedWithDistinctShades()
    {
        var paths = new[] { "a.gbr", "b.gbr" }.Select(n => FileWith(n, Header + "X0Y0D03*M02*")).ToArray();
        var board = GerberBoard.Open(paths);
        var styles = GerberStyle.Preset(board, BoardSide.Front);
        Assert.Single(styles, l => l.Visible);
        Assert.NotEqual(styles[0].Shade, styles[1].Shade);
    }

    [Theory]
    [InlineData(500, 1)]
    [InlineData(700, 0)]
    public void PreviewClosesOnlyTinyProfileGapsWithoutChangingCoordinates(int gap, int count)
    {
        var path = FileWith("ko", Header + "X0Y0D02*X100000Y0D01*X100000Y100000D01*X0Y100000D01*X0Y" + gap + "D01*M02*");
        var layer = GerberBoard.Open([path]).Layers.Single();
        Assert.Equal(count, layer.Contours.Length);
        Assert.Equal(gap / 10000d, layer.Marks.Last().Shapes[0].Points.Last().Y, 6);
        Assert.Equal(4, layer.Marks.Count);
    }

    [Fact]
    public void ProfileHandlesPanelJunctionsReversedDuplicatesAndOpenLeads()
    {
        var path = FileWith("ko", Header + "X0Y0D02*X100000Y0D01*X100000Y100000D01*X0Y100000D01*X0Y0D01*" +
            "X50000Y0D02*X50000Y100000D01*X50000Y0D01*X0Y0D02*X-10000Y0D01*M02*");
        var loops = GerberBoard.Open([path]).Layers.Single().Contours;
        Assert.Equal(2, loops.Length);
        Assert.All(loops, points => Assert.Equal(5, points.Max(p => p.X) - points.Min(p => p.X), 6));
    }

    [Fact]
    public void UnitsZerosAndModalOperationsAreIndependentPerFile()
    {
        var top = FileWith("one.gtl","%FSTAX24Y24*%%MOIN*%%ADD10C,0.1*%G54D10*X01Y005D03*Y01*M02*");
        var bottom = FileWith("two.gbr","G04 #@! TF.FileFunction,Copper,L2,Bot*"+Header+"X10000Y-5000D02*X20000D01*G91X10000*M02*");
        var board = GerberBoard.Open([top,bottom]);
        Assert.Equal(2,board.Layers.Length);
        var a = board.Layers[0];
        Assert.Equal(25.4,a.Anchors.First().X,5);
        Assert.Equal(12.7,a.Anchors.First().Y,5);
        Assert.Equal(25.4,a.Anchors.Last().Y,5);
        Assert.Equal(2.54,a.Marks.First().Shapes[0].Width,5);
        var b = board.Layers[1];
        Assert.Equal(GerberKind.BottomCopper,b.Kind);
        Assert.Equal(new PcbPoint(3,-.5),b.Marks.Last().Shapes[0].Points.Last());
    }

    [Fact]
    public void RegionArcsAndStepRepeatKeepClearOrder()
    {
        var board = GerberBoard.Open([FileWith("arc.gbr",Header+
            "%SRX2Y1I10J0*%G75*G36*X10000Y0D02*G03X0Y10000I-10000J0D01*G01X0Y0D01*X10000D01*G37*"+
            "%LPC*%X5000Y2000D03*%SR*%M02*")]);
        var marks = board.Layers[0].Marks;
        Assert.Equal(4,marks.Count);
        Assert.True(marks[0].Shapes[0].Points.Length>10);
        Assert.True(marks[1].Clear);
        Assert.Equal(10,marks[2].Origin.X,6);
        Assert.Equal(10.5,marks[3].Origin.X,6);
        Assert.True(marks[3].Clear);
    }

    [Fact]
    public void ApertureMacroUsesArithmeticRotationAndLocalHoles()
    {
        var layer=GerberBoard.Open([FileWith("macro.gbr",Header+
            "%AMTEST*$3=($1+$2)x0.5*21,1,$1,$2,0,0,0*1,0,$3/2,0,0,0*%"+
            "%ADD20TEST,4X2*%%LR90*%D20*X10000Y10000D03*M02*")]).Layers[0];
        Assert.Equal(2,layer.Bounds.Width,5);
        Assert.Equal(4,layer.Bounds.Height,5);
        Assert.Equal(1.5,layer.Marks.Single().Shapes[1].Width,5);
        Assert.True(layer.Marks[0].Shapes[1].Clear);
        Assert.False(layer.Marks[0].Clear);
    }

    [Fact]
    public void ExcellonReadsPthAndSlots()
    {
        var layer=GerberBoard.Open([FileWith("slots.drl",
            "M48\n;FILE_FORMAT=3:3\nMETRIC,TZ\nT01C0.800\n%\nT01\nX5000Y10000\nX6.25Y3.25G85X8.25Y3.25\nM30\n")]).Layers.Single();
        Assert.Equal(new PcbPoint(5,10),layer.Anchors[0]);
        Assert.Equal(new PcbPoint(8.25,3.25),layer.Anchors.Last());
        Assert.Equal(.8,layer.Marks[1].Shapes[0].Width,5);
    }

    [Fact]
    public void ArchiveSkipsUnrelatedEntriesAndReportsDamagedLayersWithoutExtraction()
    {
        string path=Path.Combine(_temp.FullName,"中文.zip");
        using (var zip=ZipFile.Open(path,ZipArchiveMode.Create))
        {
            void Add(string name, string contents)
            {
                using var writer=new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(contents);
            }
            Add("notes.txt","assembly notes");
            Add("bad.gbr",Header+"D91*X1Y2D03*M02*");
            Add("pcb/../top.gtl",Header+"X2000Y3500D03*M02*");
        }
        var board=GerberBoard.Open([path]);
        Assert.Single(board.Layers);
        Assert.Contains("bad.gbr",Assert.Single(board.Warnings));
        Assert.Single(_temp.GetFiles());
    }

    [Theory]
    [InlineData("not a gerber")]
    [InlineData("%SRX100000Y100000I1J1*%X0Y0D03*M02*")]
    [InlineData("%AMLOOP*1,1,1/0,0,0*%%ADD20LOOP*%D20*X0Y0D03*M02*")]
    [InlineData("G36*X10000Y0D02*X0Y10000D01*M02*")]
    public void MalformedOrUnboundedInputFails(string body) =>
        Assert.Throws<InvalidDataException>(()=>GerberBoard.Open([FileWith("invalid.gbr",Header+body)]));

    [Fact]
    public void CancellationAndCorruptZipDoNotReturnEmptyBoards()
    {
        Assert.Throws<OperationCanceledException>(() => GerberBoard.Open([Sample],new(true)));
        Assert.Throws<InvalidDataException>(() => GerberBoard.Open([FileWith("bad.zip","oops")]));
    }
}
