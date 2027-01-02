using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LyLinkTuneTests
{
    private static LyLinkTune Start()
    {
        var model = new LyLinkTune();
        model.Feed("@LY1,V,speed,572\n@LY1,V,setpoint,600,0,2000\n"u8, 20);
        return model;
    }

    [Fact]
    public void MixedStreamAndArbitraryFragmentsOnlyPublishCompleteParameterLines()
    {
        var model = new LyLinkTune();
        foreach (byte b in "log\r\n@LY1,B,7,2,0\n@LY1,W,speed,1\n@LY1,V,speed,-572\r\n@LY1,V,_var9,12,0,26"u8)
            model.Feed([b], 20);
        Assert.Equal(-572, Assert.Single(model.Values).Value);
        model.Feed("\n"u8, 21);
        Assert.Equal(2, model.Count);
        Assert.Equal(0, model.Rejected);
        Assert.Equal(new LyLinkTuneValue("_var9", 12, 0, 26, 21), model.Get("_var9"));
        Assert.Null(model.Get("_VAR9"));
    }

    [Theory]
    [InlineData("@LY1,V,")]
    [InlineData("@LY1,V,2key,1")]
    [InlineData("@LY1,V,bad-name,1")]
    [InlineData("@LY1,V,key,1.5")]
    [InlineData("@LY1,V,key,+1")]
    [InlineData("@LY1,V,key, 1")]
    [InlineData("@LY1,V,key,2147483648")]
    [InlineData("@LY1,V,key,-2147483649")]
    [InlineData("@LY1,V,key,1,0")]
    [InlineData("@LY1,V,key,1,0,2,3")]
    [InlineData("@LY1,V,key,1,0,wat")]
    [InlineData("@LY1,V,key,1\0")]
    [InlineData("@LY1,V,abcdefghijklmnopqrstuvwxyz123456,1")]
    public void MalformedValueLinesCannotPublish(string line)
    {
        var model = new LyLinkTune();
        model.Feed(Encoding.ASCII.GetBytes(line + "\n"), 42);
        Assert.Empty(model.Values);
        Assert.Equal(1, model.Rejected);
    }

    [Fact]
    public void OversizedLineAndMidLineGapResynchroniseOnLf()
    {
        var model = new LyLinkTune();
        model.Feed(Encoding.ASCII.GetBytes("@LY1,V,name,1," + new string('0', 512) + "@LY1,V,tail,1\n@LY1,V,split,"), 2);
        model.Discontinuity();
        model.Feed("1\n@LY1,V,fresh,1\r\n"u8, 5);
        Assert.Equal("fresh", Assert.Single(model.Values).Name);
    }

    [Fact]
    public void BoundsAreSignedInt32AndCommandsUseExactLf()
    {
        var model = new LyLinkTune();
        model.Feed("@LY1,V,_control9,2147483647,-2147483648,2147483647\n"u8, 11);
        model.Authorize(true);
        var write = model.Prepare("_control9", int.MinValue, 12);
        Assert.Equal("@LY1,W,_control9,-2147483648\n"u8.ToArray(), model.Validate(write, 13));
    }

    [Fact]
    public void RejectsReadOnlyStaleUnauthorisedAndOutOfRange()
    {
        var model = Start();
        Assert.Throws<InvalidOperationException>(() => model.Prepare("setpoint", 700, 20));
        model.Authorize(true);
        Assert.Throws<InvalidOperationException>(() => model.Prepare("speed", 10, 20));
        Assert.Throws<InvalidOperationException>(() => model.Prepare("unset", 0, 20));
        Assert.Throws<InvalidOperationException>(() => model.Prepare("setpoint", 600, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.Prepare("setpoint", -1, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.Prepare("setpoint", 2001, 20));
        Assert.Throws<InvalidOperationException>(() => model.Prepare("setpoint", 700, 3020));
        Assert.False(model.Armed);
    }

    [Fact]
    public void NoRangeEqualOrReversedBoundsAreReadOnly()
    {
        var model = new LyLinkTune();
        model.Feed("@LY1,V,a,1\n@LY1,V,b,2,2,2\n@LY1,V,c,3,4,1\n@LY1,V,d,8,0,2\n"u8, 0);
        Assert.Equal(4, model.Values.Count);
        Assert.All(model.Values, v => Assert.False(v.Writable));
    }

    [Fact]
    public void PreviewCannotCrossSessionsGrantsOrChangesInValueOrBounds()
    {
        var model = Start();
        model.Authorize(true);
        var first = model.Prepare("setpoint", 1000, 30);
        var other = Start();
        other.Authorize(true);
        Assert.Throws<InvalidOperationException>(() => other.Validate(first, 31));
        model.Authorize(false);
        model.Authorize(true);
        Assert.Throws<InvalidOperationException>(() => model.Validate(first, 31));
        var second = model.Prepare("setpoint", 1000, 32);
        model.Feed("@LY1,V,setpoint,601,0,2000\n"u8, 40);
        Assert.Throws<InvalidOperationException>(() => model.Validate(second, 41));
        var third = model.Prepare("setpoint", 1000, 42);
        model.Feed("@LY1,V,setpoint,601,0,1500\n"u8, 50);
        Assert.False(model.Armed);
        Assert.Throws<InvalidOperationException>(() => model.Validate(third, 51));
    }

    [Fact]
    public void SendingIsNotSuccessAndPartialOldLinesNeverConfirm()
    {
        var model = Start();
        model.Authorize(true);
        var write = model.Prepare("setpoint", 900, 32);
        model.Feed("@LY1,V,setpoint,600,0,2000\n@LY1,V,setpoint,900"u8, 34);
        model.Sent(write, model.Validate(write, 35).Length, 36);
        Assert.Equal(LyLinkTuneResult.Pending, model.Result);
        Assert.Throws<InvalidOperationException>(() => model.Prepare("setpoint", 700, 37));
        model.Feed(",0,2000\n@LY1,V,speed,900\n@LY1,V,setpoint,600,0,2000\n"u8, 40);
        Assert.Equal(LyLinkTuneResult.Pending, model.Result);
        model.Feed("@LY1,V,setpoint,900,0,2000\n"u8, 43);
        Assert.Equal(LyLinkTuneResult.Matched, model.Result);
        Assert.Equal(900, model.Get("setpoint")!.Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void UnknownOutcomesDisableFurtherWrites(int scenario)
    {
        var model = Start();
        model.Authorize(true);
        var write = model.Prepare("setpoint", 800, 30);
        model.Sent(write, scenario == 0 ? 1 : model.Validate(write, 31).Length, 32);
        if (scenario == 1) model.Discontinuity();
        if (scenario == 2) model.Feed("@LY1,V,setpoint,800,0,1000\n"u8, 40);
        if (scenario == 3) model.Feed("@LY1,V,setpoint,800,0,2000\n"u8, 3032);
        Assert.Equal(LyLinkTuneResult.Unknown, model.Result);
        Assert.False(model.Armed);
        Assert.Throws<InvalidOperationException>(() => model.Validate(write, 3100));
    }

    [Fact]
    public void MalformedUpdateRequiresFreshRangeAndNewGrant()
    {
        var model = Start();
        model.Authorize(true);
        var write = model.Prepare("setpoint", 900, 30);
        model.Feed("@LY1,V,setpoint,601,0,?\n"u8, 33);
        Assert.False(model.Armed);
        Assert.Null(model.Get("setpoint"));
        model.Authorize(true);
        Assert.Throws<InvalidOperationException>(() => model.Prepare("setpoint", 900, 35));
        model.Feed("@LY1,V,setpoint,600,0,2000\n"u8, 36);
        model.Authorize(true);
        Assert.Throws<InvalidOperationException>(() => model.Validate(write, 39));
        Assert.Equal(3, model.Count);
    }

    [Fact]
    public void ParameterAndHistoryCapsDoNotBlockUpdates()
    {
        var model = new LyLinkTune();
        for (int i = 0; i < 33; i++) model.Feed(Encoding.ASCII.GetBytes($"@LY1,V,p{i},2\n"), 0);
        Assert.Equal(32, model.Values.Count);
        Assert.Equal(1, model.Rejected);
        for (int i = 0; i < 4100; i++) model.Feed("@LY1,V,p0,3\n"u8, i);
        Assert.Equal(3, model.Get("p0")!.Value);
        Assert.Equal(4097, model.Csv().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }
}
