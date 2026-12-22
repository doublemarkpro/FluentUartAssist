using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class LogicPresentationTests
{
    [Fact]
    public void VariableHeightsUseTheSameBoundariesForPickingAndSorting()
    {
        int[] order = [7, 0, 4, 6];
        HashSet<int> pins = [7, 4, 6];
        static double Size(int pin) => pin switch { 4 => 160, 6 => 60, _ => 40 };
        var rows = new LogicLaneLayout(order.Where(pins.Contains), Size);
        Assert.Equal(260, rows.Total);
        Assert.Equal(-1, rows.IndexAt(-1));
        Assert.Equal(0, rows.IndexAt(39.99));
        Assert.Equal(1, rows.IndexAt(40));
        Assert.Equal(2, rows.IndexAt(200));
        Assert.Equal(2, rows.IndexAt(259.99));
        Assert.Equal(-1, rows.IndexAt(260));
        var move = new LogicChannelMove(order, pins, 1, Size);
        move.Update(-24);
        Assert.Equal(new[] { 4, 0, 7, 6 }, move.Result());
        Assert.Equal(160, move.Position(0));
        Assert.Equal(200, move.Position(2));
        move.Update(29);
        Assert.Equal(order, move.Result());
        move.Update(31);
        Assert.Equal(new[] { 7, 0, 6, 4 }, move.Result());
        Assert.Equal(40, move.Position(2));
        move.Update(9999);
        Assert.Equal(100, move.Top);
    }

    [Fact]
    public void AnyLaneCanBeInsertedAtAnyVisibleSlotWithUnequalHeights()
    {
        int[] order = [4, 1, 9, 0, 7, 3];
        var pins = order.ToHashSet();
        static double Size(int id) => 40 + id * 16;
        var rows = new LogicLaneLayout(order, Size);
        for (int i = 0; i < order.Length; i++)
        for (int j = 0; j < order.Length; j++)
        {
            var expected = order.ToList();
            expected.RemoveAt(i);
            expected.Insert(j, order[i]);
            var final = new LogicLaneLayout(expected, Size);
            var move = new LogicChannelMove(order, pins, i, Size);
            move.Update(final.Top(j) - rows.Top(i));
            Assert.Equal(expected, move.Result());
            for (int k = 0; k < order.Length; k++)
                Assert.Equal(final.Top(expected.IndexOf(order[k])), move.Position(k));
        }
    }

    [Fact]
    public void MarkersMeasureSignedSampleDistancesAndKeepIdsAfterDeletingOrMoving()
    {
        var m = TimeMarkers.Empty.Add(10).Add(20).Add(90).Add(130).Add(250);
        Assert.Equal(10, (m with { Start = 1, End = 2 }).Delta);
        m = m with { Start = 3, End = 5 };
        Assert.Equal(160, m.Delta);
        Assert.Equal(-160, (m with { Start = 5, End = 3 }).Delta);
        m = m.Remove(2).Move(5, 70);
        Assert.Equal(-20, m.Delta);
        Assert.Equal(new[] { 1, 3, 4, 5 }, m.Items.Select(t => t.Id));
        Assert.Equal(6, m.Add(0).End);
        m = m.Remove(5);
        m.Validate(500);
        Assert.Equal(4, m.End);
        Assert.Equal(40, m.Delta);
        m = m.Remove(3).Remove(4);
        Assert.Equal(0, m.Delta);
        Assert.Equal(TimeMarkers.Empty, m.Remove(1));
    }

    [Fact]
    public void AdjacentFlagsStayOrderedWhenDraggedAcrossOneAnotherAndAtViewportEdges()
    {
        var m = TimeMarkers.Empty.Add(525670).Add(511851).Add(0).Add(1).Add(1048576).Add(1048574);
        foreach (int drag in new[] { 0, 1, 2, 5 })
        {
            var flags = LogicFlag.Arrange(m, 0, 1048576, 1000, drag);
            Assert.Equal(new[] { 3, 4, 2, 1, 6, 5 }, flags.Select(f => f.Id));
            Assert.All(flags, f => Assert.InRange(f.Left, 0, 1000 - f.Width));
            Assert.All(flags, f => Assert.Equal(m.Sample(f.Id) * 1000d / 1048576, f.X));
            for (int i = 1; i < flags.Length; i++)
                Assert.True(flags[i].Left >= flags[i-1].Left + flags[i-1].Width + 2);
        }
        var crossed = LogicFlag.Arrange(m.Move(1,511850), 500000, 550000, 500, 1);
        Assert.Equal(new[] { 1, 2 }, crossed.Select(f => f.Id));
        Assert.True(crossed[0].Left < crossed[1].Left);
        var samePixel = LogicFlag.Arrange(m, 0, 1048576, 1000, 0, s => new LogicViewport(0, 1048576).MarkerCenter(s, 1000, 1));
        Assert.Equal(new[] { 3, 4, 2, 1, 6, 5 }, samePixel.Select(f => f.Id));
        var tiny = LogicFlag.Arrange(m, 0, 1048576, 30, 2);
        Assert.Equal(2, Assert.Single(tiny, f => f.Width > 0).Id);
        Assert.Empty(LogicFlag.Arrange(m, 0, 0, 500, 0));
    }

    [Fact]
    public void ChoosingEitherMeasurementEndpointAllowsSwapAndPreventsDuplicates()
    {
        var m = TimeMarkers.Empty.Add(525670).Add(511851).Add(720000);
        var pair = m.Groups[0];
        Assert.Equal(-13819, m.Difference(pair));
        Assert.Equal(pair, m.ReplaceEndpoint(pair, true, 2));
        Assert.Equal(13819, m.Difference(m.ReplaceEndpoint(pair, true, 1)));
        Assert.Equal(new MarkerDistance(2,1), m.ReplaceEndpoint(pair, false, 2));
        var updated = m.SetDistance(m.ReplaceEndpoint(pair, false, 3), 0);
        Assert.Equal(new MarkerDistance(3,2), updated.Groups[0]);
        Assert.Equal(m.Groups[1], updated.Groups[1]);
        Assert.Throws<ArgumentException>(() => updated.SetDistance(updated.ReplaceEndpoint(updated.Groups[0], true, 3), 0));
    }

    [Fact]
    public void SeveralDistancesCanShareLiveMarkersWithoutChangingIds()
    {
        var m = TimeMarkers.Empty.Add(130).Add(220).Add(330).SetDistance(new(1, 3));
        Assert.Equal(new MarkerDistance[] { new(1, 2), new(2, 3), new(1, 3) }, m.Groups);
        Assert.Equal(new long[] { 90, 110, 200 }, m.Groups.Select(m.Difference));
        var moved = m.Move(2, 450);
        Assert.Equal(new long[] { 320, -120, 200 }, moved.Groups.Select(moved.Difference));
        var edited = moved.SetDistance(new(3, 2), 1);
        Assert.Equal(new long[] { 320, 120, 200 }, edited.Groups.Select(edited.Difference));
        Assert.Throws<ArgumentException>(() => edited.SetDistance(new(1, 3)));
        Assert.Throws<ArgumentException>(() => edited.SetDistance(new(1, 1)));
        Assert.Throws<ArgumentException>(() => edited.SetDistance(new(1, 9), 0));
        var withoutRow = m.RemoveDistance(new(1, 3));
        Assert.Equal(m.Items, withoutRow.Items);
        Assert.Equal(2, withoutRow.Groups.Length);
        var withoutMark = m.Remove(2);
        Assert.Equal(new MarkerDistance(1, 3), Assert.Single(withoutMark.Groups));
        Assert.Empty(withoutRow.Remove(2).Groups);
        withoutMark.Validate(500);
    }

    [Fact]
    public void LegacyPairIsRestoredOnceAndAnEmptyListStaysEmpty()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<TimeMarkers>(
            """{"Items":[{"Id":1,"Sample":90},{"Id":2,"Sample":230},{"Id":3,"Sample":400}],"Start":3,"End":1,"NextId":4}""")!;
        old.Validate(500);
        Assert.Equal(-310, old.Difference(Assert.Single(old.Groups)));
        var cleared = old.RemoveDistance(new(3, 1));
        var copy = System.Text.Json.JsonSerializer.Deserialize<TimeMarkers>(System.Text.Json.JsonSerializer.Serialize(cleared))!;
        Assert.Empty(copy.Groups);
        Assert.Equal(3, copy.Items.Length);
        Assert.Equal(new MarkerDistance(3, 4), Assert.Single(copy.Add(490).Groups));
        Assert.Throws<InvalidDataException>(() => (old with { Distances = [new(1, 4)] }).Validate(500));
        Assert.Throws<InvalidDataException>(() => (old with { Distances = [new(1, 2), new(1, 2)] }).Validate(500));
        Assert.Throws<InvalidDataException>(() => (old with { Distances = [new(3, 3)] }).Validate(500));
    }

    [Fact]
    public void OverviewUsesEqualBarHeightForOneEdgeAndDenseActivity()
    {
        LogicChannel[] channels = [new(0, "", true, [12, 81, 82, 83, 84, 85, 86]), new(1, "", true, [54])];
        foreach (int stroke in new[] { 1, 2, 3 })
        {
            int width = 20 * stroke, height = 18 * stroke;
            var pixels = new uint[width * height];
            LogicViewport.DrawOverview(channels, 100, pixels, width, stroke, 1);
            for (int x = 0; x < width; x++)
            {
                bool active = x / stroke is 2 or 10 or 16;
                for (int y = 0; y < height; y++)
                    Assert.Equal(active || y >= height - stroke, pixels[y * width + x] == 1);
            }
        }
    }

    [Fact]
    public void RejectMalformedDisplayStateBeforeOpeningProject()
    {
        var capture = new LogicCapture(10000, 1000, [new(1, "", true, [])], []);
        var m = TimeMarkers.Empty.Add(0).Add(1000);
        var view = new LogicPresentation([new(1)], .67, m);
        view.Validate(capture);
        foreach (var invalid in new LogicPresentation[] {
            view with { Split = 1 }, view with { Split = double.NaN },
            view with { Channels = [new(1), new(1)] }, view with { Channels = [new(8)] },
            view with { Channels = [new(1, "a\nb")] }, view with { Channels = [new(1, Rgb: 0xff000000)] },
            view with { Channels = [new(1, Height: 10)] }, view with { Markers = m.Move(1, -1) },
            view with { Markers = m.Move(2, 1001) }, view with { Markers = m with { End = 4 } },
            view with { Markers = m with { Items = [new(1, 10), new(1, 11)] } }
        })
            Assert.Throws<InvalidDataException>(() => invalid.Validate(capture));
    }
}
