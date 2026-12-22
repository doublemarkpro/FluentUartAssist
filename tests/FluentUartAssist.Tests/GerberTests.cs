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
    [InlineData("Gerber_BottomLayer.GBL", GerberKind.BottomCopper)]
    public void RecognizesCommonNames(string file, GerberKind kind) =>
        Assert.Equal(kind,GerberBoard.Identify(file,""));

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
