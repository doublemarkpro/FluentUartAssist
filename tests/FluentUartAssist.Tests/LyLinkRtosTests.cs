using FluentUartAssist.Core;
using System.Text;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class LyLinkRtosTests
{
    static void Send(LyLinkRtos capture, string text, long ms = 100) =>
        capture.Push(Encoding.ASCII.GetBytes(text), ms);

    [Fact]
    public void Fragmented_mixed_stream_commits_only_complete_batches_and_distinguishes_duplicate_names()
    {
        var stream = new LyLinkRtos(false);
        Send(stream, "Boot ok\r\n@LY1,V,pwm,9\n@LY1,B,4294967295,2,123\r\n@LY1,T,4294967295,1,0,5,640,");
        Assert.Null(stream.Snapshot);
        Send(stream, "Sensor\r\n@LY1,E,1,12,3,5,2\n");
        Assert.Equal(1, stream.Pending);
        Assert.Null(stream.Snapshot);
        foreach (byte b in "@LY1,T,4294967295,2,2,2,4294967295,Sensor\n"u8) stream.Push([b], 800);
        var snapshot = Assert.IsType<LyLinkRtosSnapshot>(stream.Snapshot);
        Assert.Equal(800, snapshot.ReceivedMs);
        Assert.Equal(uint.MaxValue, snapshot.Batch);
        Assert.Equal(123u, snapshot.TargetDropped);
        Assert.Equal(2, snapshot.Tasks.Count);
        Assert.Equal(new LyLinkRtosTask(1, "Sensor", LyLinkRtosState.Running, 5, 640), snapshot.Tasks[0]);
        Assert.Equal(new LyLinkRtosTask(2, "Sensor", LyLinkRtosState.Blocked, 2, uint.MaxValue), snapshot.Tasks[1]);
        Assert.Empty(stream.Intervals());
        Send(stream, "@LY1,B,0,1,124\n@LY1,T,0,5,1,1,100,Control\n");
        Assert.Equal(0u, stream.Snapshot!.Batch);
        Assert.Single(stream.Snapshot.Tasks);
        Assert.Equal(2, stream.SnapshotCount);
    }

    [Theory]
    [InlineData("@LY1,T,2,1,5,3,48,Duplicate\n")]
    [InlineData("@LY1,T,1,2,1,3,48,WrongBatch\n")]
    [InlineData("@LY1,T,2,2,6,0,48,BadState\n")]
    [InlineData("@LY1,T,2,2,0,-1,48,BadPriority\n")]
    [InlineData("@LY1,T,2,2,0,2,4294967296,BadSize\n")]
    [InlineData("@LY1,T,2,2,0,2,48,Bad,Name\n")]
    [InlineData("@LY1,T,2,2,0,2,48,01234567890123456789012345678901\n")]
    [InlineData("@LY1,T,2,2,0,2,48,Zero\0byte\n")]
    [InlineData("@LY1,B,3,2,1\n")]
    public void Incomplete_or_invalid_batch_does_not_replace_good_data(string broken)
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,B,1,1,0\n@LY1,T,1,1,1,1,64,Good\n");
        var good = stream.Snapshot;
        Send(stream, "@LY1,B,2,2,0\n@LY1,T,2,1,1,1,48,Half\n" + broken + "@LY1,T,2,2,2,2,56,Later\n");
        Assert.Same(good, stream.Snapshot);
        Assert.True(stream.Incomplete > 0);
    }

    [Fact]
    public void Capacity_warning_keeps_previous_snapshot_and_recovers_after_a_new_batch()
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,B,1,1,0\n@LY1,T,1,1,1,1,64,Good\n@LY1,B,2,0,1\n");
        Assert.True(stream.CapacityExceeded);
        Assert.Equal(1u, stream.Snapshot!.Batch);
        Send(stream, "@LY1,B,3,257,2\n@LY1,B,4,1,2\n@LY1,T,4,2,1,1,100,New\n");
        Assert.Equal(2, stream.CapacityWarnings);
        Assert.False(stream.CapacityExceeded);
        Assert.Equal(4u, stream.Snapshot!.Batch);
    }

    [Fact]
    public void Long_rows_and_transport_loss_discard_partial_records()
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,B,1,1,0\n@LY1,T,1,2,1,1,32," + new string('A', 300) + "\n");
        Assert.Null(stream.Snapshot);
        Send(stream, "@LY1,E,5,10,2\n@LY1,B,2,2,0\n@LY1,T,2,1,1,1,32,A\n@LY1,T,2,2,");
        stream.Discontinuity(9);
        Send(stream, "2,2,32,B\n@LY1,E,6,20,3,8,1\n");
        Assert.Null(stream.Snapshot);
        Assert.Equal(9, stream.DroppedBytes);
        Assert.Equal(LyLinkRtosGap.Transport, stream.Intervals()[0].Gap);
        Assert.Equal(3u, stream.Intervals()[1].TaskId);
        Assert.Equal(2, stream.Incomplete);
    }

    [Fact]
    public void Published_example_and_window_clipping_match_scheduler_durations()
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,B,7,2,0\n@LY1,T,7,1,0,2,600,Control\n@LY1,T,7,2,1,0,480,IDLE\n" +
            "@LY1,E,30,1000,1,300,2,700,1,300,2\n");
        var rows = stream.Intervals();
        Assert.Equal(3, rows.Length);
        Assert.Equal(new long[] { 300, 700, 300 }, rows.Select(r => r.DurationUs));
        Assert.Equal(new uint[] { 30, 31, 32 }, rows.Select(r => r.Sequence));
        var view = LyLinkRtosWindow.Create(rows, widthUs: 900, positionUs: 250);
        Assert.Equal(250, view.StartUs);
        Assert.Equal(1150, view.EndUs);
        Assert.Equal(200, view.Tasks[0].TimeUs);
        Assert.Equal("Control", view.Tasks[0].Name);
        Assert.Equal(700, view.Tasks[1].TimeUs);
        Assert.Equal(0, view.UnknownUs);
        Assert.Equal((900L, 0L), view.Measure(2000, 0));
    }

    [Fact]
    public void Both_counters_wrap_inside_and_between_packed_lines()
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,E,4294967294,4294967290,1,4,2,8,3,5,4\n@LY1,E,2,17,5\n");
        Assert.Equal(new long[] { 4, 8, 5, 6 }, stream.Intervals().Select(x => x.DurationUs));
        Assert.Equal(new uint[] { uint.MaxValue - 1, uint.MaxValue, 0, 1 }, stream.Intervals().Select(x => x.Sequence));
        Assert.Equal(0, stream.Gaps);
        Assert.Equal(1, stream.Segment);
    }

    [Fact]
    public void Sequence_loss_not_charged_to_any_task_and_clock_jump_creates_a_new_time_axis()
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,E,8,10,1,50,2\n@LY1,E,13,180,1,30,3\n@LY1,E,15,100,3,20,1\n");
        var rows = stream.Intervals();
        Assert.Equal(2, stream.Gaps);
        Assert.Equal(3u, rows[1].Missing);
        Assert.Equal(LyLinkRtosGap.Sequence, rows[1].Gap);
        Assert.Equal(LyLinkRtosGap.Restart, rows[3].Gap);
        Assert.Equal(0, rows[3].DurationUs);
        var view = LyLinkRtosWindow.Create(rows, 1);
        Assert.Equal(120, view.UnknownUs);
        Assert.Equal(80, Assert.Single(view.Tasks).TimeUs);
        Assert.Equal((125L, 115L), view.Measure(180, 55));
        Assert.Equal(2, LyLinkRtosWindow.Create(rows).Segment);
        Assert.Equal(20, LyLinkRtosWindow.Create(rows).WidthUs);
        Assert.Equal(rows, LyLinkRtos.FromCsv(LyLinkRtos.Csv(rows)).Intervals());
    }

    [Theory]
    [InlineData("@LY1,E,1,123,2,1\n")]
    [InlineData("@LY1,E,1,123,2,1,3,5,4,1,5,45,6\n")]
    [InlineData("@LY1,E,1,123,2,1,3,5,-4\n")]
    [InlineData("@LY1,E,1,123,2,1,4294967296\n")]
    public void Packed_events_are_atomic_and_rejected_packet_leaves_a_gap(string line)
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,E,0,120,1\n" + line);
        Assert.Empty(stream.Intervals());
        Send(stream, "@LY1,E,3,160,5\n");
        var gap = Assert.Single(stream.Intervals());
        Assert.Equal(LyLinkRtosGap.Invalid, gap.Gap);
        Assert.Equal(40, gap.DurationUs);
        Assert.Equal(1, stream.Invalid);
    }

    [Fact]
    public void Archive_roundtrips_quoted_names_and_has_no_executable_csv_fields()
    {
        var stream = new LyLinkRtos();
        Send(stream, "@LY1,E,0,120,11,10,1\n@LY1,B,1,1,0\n@LY1,T,1,11,2,3,500,=A\"B\n");
        var csv = LyLinkRtos.Csv(stream.Intervals());
        Assert.Contains("\"Task:=A\"\"B\"", csv);
        var archive = LyLinkRtos.FromCsv("\uFEFF" + csv);
        Assert.True(archive.IsArchive);
        Assert.Equal("=A\"B", Assert.Single(archive.Intervals()).Name);
        Assert.Throws<InvalidOperationException>(() => Send(archive, "@LY1,E,2,125,1\n"));
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.FromCsv(csv.Replace("Task:", "")));
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.FromCsv(csv + "1,1,11,15,Run,11,\"Task:A\",0\n"));
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.FromCsv(csv + "1,2,10,15,Run,11,\"Task:A\",0\n"));
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.FromCsv(csv + "1,1,10,9,Run,11,\"Task:A\",0\n"));
        Assert.Throws<InvalidDataException>(() => LyLinkRtos.FromCsv(csv + "1,1,10,12,Sequence,,,0\n"));
    }

    [Fact]
    public void Synthetic_target_uses_protocol_and_history_is_bounded()
    {
        var stream = new LyLinkRtos();
        var demo = new LyLinkRtosExample();
        for (int i = 0; i < 510; i++) demo.Step(stream, i * 100, true);
        Assert.Equal(LyLinkRtos.Capacity, stream.Count);
        Assert.Equal(20399, stream.Total);
        Assert.True(stream.Gaps > 0);
        Assert.Equal(6, stream.Snapshot!.Tasks.Count);
        Assert.Equal(0, stream.Invalid);
        var archive = LyLinkRtos.FromCsv(LyLinkRtos.Csv(stream.Intervals()));
        Assert.Equal(stream.Intervals(), archive.Intervals());
        var view = LyLinkRtosWindow.Create(archive.Intervals(), widthUs: 200000);
        Assert.Equal(view.WidthUs, view.UnknownUs + view.Tasks.Sum(x => x.TimeUs));
    }
}
