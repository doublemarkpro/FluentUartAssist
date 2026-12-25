using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public class N6705Tests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private sealed class Instrument : N6705Transport
    {
        public List<string> Commands { get; } = [];
        public Dictionary<string, string> Responses { get; } = new()
        {
            ["*IDN"] = "Keysight Technologies,N6705C,TEST,1.0", ["*OPT"] = "0",
            ["*RDT"] = "CHAN1,N6781A;CHAN3,N6731B;CHAN4,N6784A", ["SYST:CHAN:OPT"] = "\"SMR\"",
            ["SYST:ERR"] = "+0,\"No error\"", ["OUTP"] = "0", ["FUNC"] = "VOLT",
            ["CURR:LIM"] = "0.4", ["CURR"] = "1", ["VOLT"] = "3.3", ["VOLT:MODE"] = "FIX",
            ["CURR:MODE"] = "FIX", ["OUTP:COUP:CHAN"] = "0", ["FORM"] = "ASC", ["FORM:BORD"] = "SWAP"
        };
        public bool Eom, Closed, RejectAuto, Disconnect;
        public Action<string>? OnSend;
        public byte[] Bytes = [];
        private byte[] _response = [];
        public override void Dispose() => Closed = true;

        protected override void Send(byte[] data)
        {
            Assert.False(Closed);
            Assert.Equal((byte)10, data[^1]);
            var cmd = Encoding.ASCII.GetString(data).TrimEnd();
            Commands.Add(cmd);
            OnSend?.Invoke(cmd);
            string key = cmd.Split(' ')[0].TrimEnd('?');
            if (key == "FETC:ELOG")
            {
                if (Disconnect) throw new IOException("Disconnected");
                _response = [..Encoding.ASCII.GetBytes($"#{Bytes.Length.ToString().Length}{Bytes.Length}"), ..Bytes];
                if (!Eom) _response = [.._response, 13, 10];
            }
            else if (cmd.Contains('?'))
            {
                var text = cmd.Contains("? MIN,") ? "0" : cmd.Contains("? MAX,") ? "5" :
                    key == "SENS:ELOG:CURR:RANG:AUTO" && RejectAuto ? "0" :
                    key == "SENS:ELOG:PER" ? "1.024E-1" : Responses[key];
                _response = Encoding.ASCII.GetBytes(text + "\n");
            }
            else Responses[key] = cmd.Split(' ')[1].Split(',')[0];
        }

        protected override int Receive(byte[] data, out bool endOfMessage)
        {
            int count = Math.Min(_response.Length, Eom ? 37 : 1);
            Array.Copy(_response, data, count);
            _response = _response[count..];
            endOfMessage = Eom && _response.Length == 0;
            return count;
        }
    }

    private static byte[] Block(params float[] row)
    {
        var bytes = new byte[4 * row.Length * 12];
        for (int i = 0; i < bytes.Length / 4; i++)
            BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(i * 4), row[i % row.Length]);
        return bytes;
    }

    private N6705Record Recording(N6705Module module, ElogQuantity quantity = ElogQuantity.Both,
        ElogRange range = ElogRange.Auto) => new(new(module, quantity, range, .00512, 1, _folder));

    [Fact]
    public void ScansOnlyConnectedChannelsAndDoesNotChangeOutput()
    {
        var io = new Instrument();
        io.Responses["*RDT"] = "\"CHAN1:N6781A;CHAN2:;CHAN3:N6731B;CHAN4:N6784A\"";
        using var device = new N6705(io);
        Assert.Equal([1, 3, 4], device.Channels.Select(m => m.Channel));
        Assert.True(device.Channels[2].AutoRange);
        Assert.False(device.Channels[1].Simultaneous);
        Assert.Equal(.4, device.Output(device.Channels[0]).Limit);
        Assert.Equal(1, device.Output(device.Channels[1]).Limit);
        Assert.All(io.Commands, c => Assert.Contains('?', c));
    }

    [Theory]
    [InlineData("N6784A", "", false, true)]
    [InlineData("N6784A", "Opt SMR", true, true)]
    [InlineData("N6785A", "", true, false)]
    [InlineData("N6786A", "", true, false)]
    [InlineData("N6782A", "", true, true)]
    [InlineData("N6761A", "2UA", false, false)]
    public void RangesDependOnModuleAndOption(string model, string options, bool auto, bool ten)
    {
        var module = new N6705Module(1, model, options);
        Assert.Equal(auto, module.AutoRange);
        Assert.Equal(ten, module.TenMicroamps);
    }

    [Fact]
    public void RefusesOtherInstrumentsBeforeOtherCommands()
    {
        var io = new Instrument();
        io.Responses["*IDN"] = "Other,Model,SN,Fw";
        Assert.Throws<InvalidDataException>(() => new N6705(io));
        Assert.Equal(["*IDN?"], io.Commands);
        Assert.True(io.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturesBigEndianMinMaxAndReopensDlogInVoltageFirstOrder(bool eom)
    {
        var io = new Instrument { Eom = eom, Bytes = Block(.000002f, .000001f, .000006f, 3.3f, 3.2f, 3.4f) };
        using var device = new N6705(io);
        var record = Recording(device.Channels[0]);
        device.Capture(record, default);
        Assert.Contains("SENS:ELOG:CURR:RANG:AUTO ON,(@1)", io.Commands);
        Assert.Contains("SENS:ELOG:CURR:RANG:AUTO? (@1)", io.Commands);
        Assert.Contains("TRIG:ELOG:SOUR IMM,(@1)", io.Commands);
        Assert.Contains("ABOR:ELOG (@1)", io.Commands);
        Assert.DoesNotContain(io.Commands, c => c.StartsWith("OUTP") || c == "*RST" || c.StartsWith("CURR "));
        Assert.Equal("SWAP", io.Responses["FORM:BORD"]);
        Assert.Equal("ASC", io.Responses["FORM"]);
        var window = record.Window(.5);
        Assert.Equal(5, window.Points.Length);
        Assert.Equal(10, window.Count);
        Assert.Equal(.1024, window.Period);
        Assert.Equal(.512, window.Time(0), 6);
        Assert.Equal(.0000066, window.Points[0].Power, 10);
        var saved = PowerLog.Open(record.Path!);
        Assert.Equal(10, saved.Count);
        Assert.Equal(3, saved.Traces.Length);
        Assert.Equal(3.3f, saved.Traces[0][0]);
        Assert.Equal(3.2f, saved.Traces[0].Lower![0]);
        Assert.Equal(.000006f, saved.Traces[1].Upper![0]);
        Assert.Equal(window.Points[0].Power, saved.Traces[2][0]);
    }

    [Fact]
    public void FixedRangeIsExplicitAndOverloadDoesNotBecomeZero()
    {
        var io = new Instrument { Bytes = Block(9.91E37f, .000001f, 9.91E37f) };
        using var device = new N6705(io);
        var record = Recording(device.Channels[0], ElogQuantity.Current, ElogRange.Micro10);
        device.Capture(record, default);
        Assert.Contains("SENS:ELOG:CURR:RANG:AUTO OFF,(@1)", io.Commands);
        Assert.Contains("SENS:ELOG:CURR:RANG 1E-05,(@1)", io.Commands);
        Assert.Equal(10, record.Window(12).Invalid);
        Assert.Equal(.00001, record.Window(12).Amperes);
        var trace = Assert.Single(PowerLog.Open(record.Path!).Traces);
        Assert.True(double.IsNaN(trace[0]));
    }

    [Fact]
    public void FailedRangeReadbackStopsBeforeTriggerAndRestoresFormat()
    {
        var io = new Instrument { RejectAuto = true };
        using var device = new N6705(io);
        Assert.Throws<InvalidOperationException>(() => device.Capture(Recording(device.Channels[0]), default));
        Assert.DoesNotContain("INIT:ELOG (@1)", io.Commands);
        Assert.Equal("ASC", io.Responses["FORM"]);
        Assert.Equal("SWAP", io.Responses["FORM:BORD"]);
    }

    [Fact]
    public void DisconnectDoesNotRetryOrWriteToBrokenSession()
    {
        var io = new Instrument { Disconnect = true };
        using var device = new N6705(io);
        var record = Recording(device.Channels[0]);
        Assert.Throws<IOException>(() => device.Capture(record, default));
        Assert.True(io.Closed);
        Assert.Equal("FETC:ELOG? 1000,(@1)", io.Commands.Last());
        Assert.Throws<ObjectDisposedException>(() => device.Output(device.Channels[0]));
    }

    [Fact]
    public void VoltageOnlyOnNonconsecutiveChannelHasNoCurrentOrPower()
    {
        var io = new Instrument { Bytes = Block(3, 2, 4) };
        using var device = new N6705(io);
        var record = Recording(device.Channels[1], ElogQuantity.Voltage, ElogRange.Maximum);
        device.Capture(record, default);
        Assert.Contains("SENS:ELOG:FUNC:CURR OFF,(@3)", io.Commands);
        Assert.Contains("FETC:ELOG? 1000,(@3)", io.Commands);
        Assert.DoesNotContain(io.Commands, c => c.Contains("CURR:RANG"));
        Assert.True(float.IsNaN(record.Window(1).Points[0].Power));
        var volts = Assert.Single(PowerLog.Open(record.Path!).Traces);
        Assert.Equal(3, volts.Slot);
        Assert.Equal("V", volts.Unit);
        Assert.Equal(2f, volts.Lower![0]);
    }

    [Fact]
    public void CancelAfterFirstBatchKeepsMeasurementsAndClosesFile()
    {
        using var stop = new CancellationTokenSource();
        var record = Recording(new(1, "N6781A", ""), ElogQuantity.Current);
        Directory.CreateDirectory(_folder);
        record.Record(.001024, null, () => { stop.Cancel(); return Block(0, 0, 0); }, stop.Token);
        Assert.Equal(12, PowerLog.Open(record.Path!).Count);
        Assert.Equal(12, record.Window(6).Count);
        using var file = File.Open(record.Path!, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.True(file.Length > 0);
    }

    [Fact]
    public void StopsOnBrokenRecordAndAbortsLogger()
    {
        var io = new Instrument { Bytes = [10, 13, 10, 0] };
        using var device = new N6705(io);
        var record = Recording(device.Channels[0]);
        Assert.Throws<InvalidDataException>(() => device.Capture(record, default));
        Assert.Contains("ABOR:ELOG (@1)", io.Commands);
        Assert.Null(record.Path);
    }

    [Fact]
    public void PreventsUnsupportedMeasurementModes()
    {
        var io = new Instrument();
        using var device = new N6705(io);
        Assert.Throws<ArgumentException>(() => device.Capture(Recording(device.Channels[1]), default));
        Assert.Throws<ArgumentException>(() => device.Capture(Recording(device.Channels[1], ElogQuantity.Current), default));
        Assert.DoesNotContain(io.Commands, c => c.Contains("ELOG"));
        var noLogger = new Instrument();
        noLogger.Responses["*OPT"] = "\"055\"";
        using var disabled = new N6705(noLogger);
        Assert.Throws<InvalidOperationException>(() => disabled.Capture(Recording(disabled.Channels[0]), default));
    }

    [Fact]
    public void SetpointTextPadsCommonValuesAndPreservesInstrumentPrecision()
    {
        Assert.Equal(3.3.ToString("F3"), N6705Output.FormatSetpoint(3.3));
        Assert.Equal(1d.ToString("F3"), N6705Output.FormatSetpoint(1));
        Assert.Equal(0.0000125.ToString("F7"), N6705Output.FormatSetpoint(.0000125));
        Assert.Equal("", N6705Output.FormatSetpoint(null));
        Assert.Equal("", N6705Output.FormatSetpoint(double.NaN));
        foreach (double value in new[] { 0, 3.3, 1, .00001, .00012345678, 3.3000123456789 })
            Assert.Equal(value, double.Parse(N6705Output.FormatSetpoint(value)));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(3.3, 0)]
    [InlineData(3.3, -1)]
    [InlineData(double.NaN, 1)]
    [InlineData(3.3, double.PositiveInfinity)]
    public void InvalidSetpointsAreRejectedBeforeInstrumentIo(double volts, double amps)
    {
        var io = new Instrument();
        using var device = new N6705(io);
        int count = io.Commands.Count;
        Assert.False(N6705Output.ValidSetpoints(volts, amps));
        Assert.Throws<ArgumentException>(() => device.Apply(device.Channels[0], volts, amps));
        Assert.Equal(count, io.Commands.Count);
    }

    [Fact]
    public void ExplicitOutputCommandRechecksSettingsPriorityAndCoupling()
    {
        var io = new Instrument();
        using var device = new N6705(io);
        var m = device.Channels[0];
        Assert.Throws<ArgumentException>(() => device.Apply(m, 6, 1));
        var saved = device.Apply(m, 3.8, .2);
        Assert.Contains("CURR:LIM 0.2,(@1)", io.Commands);
        Assert.False(saved.Enabled);
        io.Responses["OUTP:COUP:CHAN"] = "1,2";
        Assert.Throws<InvalidOperationException>(() => device.Switch(m, true, saved));
        io.Responses["OUTP:COUP:CHAN"] = "0";
        io.Responses["FUNC"] = "CURR";
        Assert.Throws<InvalidOperationException>(() => device.Apply(m, 3, 1));
        io.Responses["FUNC"] = "VOLT";
        io.Responses["VOLT"] = "4";
        Assert.Throws<InvalidOperationException>(() => device.Switch(m, true, saved));
        Assert.DoesNotContain(io.Commands, c => c.StartsWith("OUTP "));
        var enabled = device.Switch(m, true, device.Output(m));
        Assert.True(enabled.Enabled);
        Assert.Throws<InvalidOperationException>(() => device.Apply(m, 2, 2));
        Assert.False(device.Switch(m, false, enabled).Enabled);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData(1, 1)]
    [InlineData(450, 5)]
    [InlineData(900, 9)]
    public void ConfirmedStartCommitsBaselineBeforeOutputAndKeepsLogging(int? delayMs, int expectedSamples)
    {
        var io = new Instrument { Bytes = Block(0, 0, 0, 0, 0, 0)[..24] };
        using var device = new N6705(io);
        var module = device.Channels[0];
        var settings = Recording(module).Settings;
        var record = new N6705Record(delayMs == null ? settings : settings with { OutputDelayMs = delayMs.Value });
        int changes = 0;
        io.OnSend = cmd =>
        {
            if (cmd != "OUTP ON,(@1)") return;
            Assert.True(File.Exists(record.Path));
            Assert.Equal(expectedSamples, record.History.Count);
            Assert.True(new FileInfo(record.Path!).Length > 48);
            io.Bytes = Block(.1f, .01f, .2f, 3.3f, 3.1f, 3.4f);
        };
        device.CaptureWithOutput(record, device.Output(module), state =>
        {
            changes++;
            Assert.True(state.Enabled);
        }, default);
        Assert.Equal(1, changes);
        Assert.Single(io.Commands, c => c.StartsWith("OUTP "));
        Assert.Equal("ON", io.Responses["OUTP"]);
        var log = PowerLog.Open(record.Path!);
        Assert.Equal(10, log.Count);
        Assert.Equal(0, log.Traces[0][expectedSamples - 1]);
        Assert.Equal(3.3f, log.Traces[0][expectedSamples]);
        Assert.Equal(.01f, record.History.Measure(1, 9, expectedSamples).Minimum);
        Assert.Equal(3.4f, record.History.Measure(0, 0, 9).Maximum);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(1000)]
    [InlineData(950)] // Fits the request, but not the coarser 102.4 ms interval read back.
    public void RejectsUnusableDelaysBeforeTrigger(int delayMs)
    {
        var io = new Instrument();
        using var device = new N6705(io);
        var module = device.Channels[0];
        var settings = Recording(module).Settings with { OutputDelayMs = delayMs };
        var record = new N6705Record(settings);
        Assert.Throws<ArgumentException>(() => device.CaptureWithOutput(record, device.Output(module), _ => Assert.Fail(), default));
        Assert.DoesNotContain(io.Commands, c => c.StartsWith("INIT:ELOG") || c.StartsWith("OUTP "));
        Assert.Null(record.Path);
    }

    [Fact]
    public void NoLateOutputWhenFinalBatchAlreadyFinishedTimedCapture()
    {
        var io = new Instrument { Bytes = Block(0, 0, 0, 0, 0, 0) };
        using var device = new N6705(io);
        var module = device.Channels[0];
        var record = Recording(module);
        Assert.Throws<InvalidOperationException>(() => device.CaptureWithOutput(record, device.Output(module), _ => Assert.Fail(), default));
        Assert.DoesNotContain(io.Commands, c => c.StartsWith("OUTP "));
        Assert.Equal(10, PowerLog.Open(record.Path!).Count);
    }

    [Fact]
    public void OrdinaryCaptureIgnoresDelayEvenWhenItExceedsDuration()
    {
        var io = new Instrument { Bytes = Block(0, 0, 0, 0, 0, 0) };
        using var device = new N6705(io);
        var record = new N6705Record(Recording(device.Channels[0]).Settings with { OutputDelayMs = 5000 });
        device.Capture(record, default);
        Assert.Equal(10, record.History.Count);
        Assert.DoesNotContain(io.Commands, c => c.StartsWith("OUTP "));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("coupled")]
    [InlineData("overload")]
    [InlineData("cancel")]
    [InlineData("disconnect")]
    public void InterruptedOrUnsafeStartupNeverSendsEnable(string reason)
    {
        var io = new Instrument { Bytes = Block(0, 0, 0, 0, 0, 0)[..48] };
        using var stop = new CancellationTokenSource();
        using var device = new N6705(io);
        var module = device.Channels[0];
        var record = Recording(module);
        io.OnSend = cmd =>
        {
            if (cmd != "FETC:ELOG? 1000,(@1)") return;
            switch (reason)
            {
                case "changed": io.Responses["VOLT"] = "4.2"; break;
                case "coupled": io.Responses["OUTP:COUP:CHAN"] = "1,2"; break;
                case "overload": io.Bytes = Block(9.91e37f, 0, 0, 0, 0, 0)[..48]; break;
                case "cancel": stop.Cancel(); break;
                case "disconnect": io.Disconnect = true; break;
            }
        };
        void Run() => device.CaptureWithOutput(record, device.Output(module), _ => Assert.Fail(), stop.Token);
        if (reason == "cancel") Run();
        else if (reason == "disconnect") Assert.Throws<IOException>(Run);
        else Assert.Throws<InvalidOperationException>(Run);
        Assert.DoesNotContain(io.Commands, c => c.StartsWith("OUTP "));
    }

    [Fact]
    public void MarkerRangesCrossPagesAndKeepBothExtremaAndSignedDifference()
    {
        var history = Recording(new(1, "N6781A", "")).History;
        for (int i = 0; i < 25000; i++)
            history.Append(new(i, i == 4097 ? float.NaN : -i, i - 1, i == 4111 ? 5000 : -i + 1, i + 2, -i - 2));
        var volts = history.Measure(0, 24000, 40);
        Assert.Equal(23961, volts.Stats.Valid);
        Assert.Equal(12020, volts.Stats.Mean, 7);
        Assert.Equal(39, volts.Minimum);
        Assert.Equal(24002, volts.Maximum);
        Assert.Equal(23963, volts.PeakToPeak);
        Assert.Equal(-23960, volts.Delta);
        var amps = history.Measure(1, 40, 24000);
        Assert.Equal(23960, amps.Stats.Valid);
        Assert.Equal(-24002, amps.Minimum);
        Assert.Equal(5000, amps.Maximum);
        Assert.Equal(-1600, history.Measure(2, 40, 40).Stats.Mean);
        Assert.True(double.IsNaN(history.Measure(2, 4097, 4097).Stats.Mean));
        Assert.Equal(24000, volts.Stats.MaxAt);
    }

    [Fact]
    public void ZoomAndPanKeepAnchorAndStayInRecordedTime()
    {
        var view = new ElogViewport(1000, 2000);
        var close = view.Zoom(.5, .3, 3000);
        Assert.Equal(view.At(.3), close.At(.3));
        Assert.Equal(new ElogViewport(0, 500), close.Move(-20, 3000));
        Assert.Equal(new ElogViewport(2499, 2999), close.Move(5000, 3000));
        Assert.Equal(new ElogViewport(0, 2999), close.Zoom(100, .5, 3000));
        Assert.Equal(new ElogViewport(0, 0), new ElogViewport(0, 0).Zoom(.5, .2, 1));
        Assert.Equal(2, new ElogViewport(1, 2).Zoom(1 / .7, .5, 10).Span);
        Assert.Equal(1, new ElogViewport(1, 3).Zoom(.7, .5, 10).Span);
        Assert.True(new ElogScale(1000, 1000.0000000000001).Zoom(.5, 0).Span > 0);
        Assert.Equal(new ElogScale(1, 3), new ElogScale(0, 4).Zoom(.5, .5));
        Assert.Equal(new ElogScale(-1, 1), new ElogScale(0, 2).Shift(-.5));
    }

    [Fact]
    public void LiveZoomContinuesSlidingAtTheNewWidth()
    {
        var view = ElogViewport.Latest(2400, 1200);
        int width = view.ZoomFollow(.7, 100000);
        Assert.True(width < 1200);
        Assert.Equal(new ElogViewport(3000 - width, 2999), ElogViewport.Latest(3000, width));
        int wider = ElogViewport.Latest(3000, width).ZoomFollow(1 / .7, 100000);
        Assert.Equal(1200, wider);
        Assert.Equal(new ElogViewport(0, 45), ElogViewport.Latest(46, wider));
        Assert.Equal(2400, ElogViewport.Latest(3600, wider).First);
    }

    [Theory]
    [InlineData(ElogQuantity.Both, 24)]
    [InlineData(ElogQuantity.Current, 12)]
    [InlineData(ElogQuantity.Voltage, 12)]
    public void DlogEstimateUsesMeasuredPeriodAndActualHeader(ElogQuantity quantity, int bytes)
    {
        Directory.CreateDirectory(_folder);
        var record = Recording(new(1, "N6781A", ""), quantity);
        var s = record.Settings;
        Assert.Equal(bytes, s.BytesPerSample);
        Assert.Equal(196, s.SampleLimit(.00512));
        long planned = N6705Record.EstimateBytes(s);
        Assert.InRange(planned - 196 * bytes, 250, 400);
        var continuous = s with { Seconds = 0 };
        Assert.Equal(continuous.Capacity, continuous.SampleLimit(.00512));
        Assert.Equal(planned + (continuous.Capacity - 196L) * bytes, N6705Record.EstimateBytes(continuous));
        record.Record(.1024, null, () => new byte[bytes * 12], default);
        var frame = record.Window(0);
        Assert.Equal(10, frame.Count);
        Assert.Equal(new FileInfo(record.Path!).Length, frame.FileBytes);
        Assert.Equal(frame.FileBytes, frame.ExpectedBytes);
        Assert.Equal(planned - 186 * bytes - 1, frame.FileBytes);
    }

    [Fact]
    public async Task ExportWhileWritingTakesOnlyCommittedRowsAndPreservesSource()
    {
        Directory.CreateDirectory(_folder);
        var record = Recording(new(1, "N6781A", ""));
        var arrived = new TaskCompletionSource<ElogWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finish = new ManualResetEventSlim();
        int batch = 0;
        var recording = Task.Run(() => record.Record(.1024, null, () =>
        {
            if (++batch == 1) return Block(.01f, 0, .1f, 3.3f, 3.2f, 3.4f)[..48];
            if (batch == 2) arrived.SetResult(record.Window(0));
            else if (!finish.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return Block(0, 0, 0, 4, 4, 4)[..96];
        }, default));
        string export = Path.Combine(_folder, "copy.dlog");
        try
        {
            var frame = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(SpinWait.SpinUntil(() => record.History.Count > frame.Count, 3000));
            await frame.ExportDlogAsync(export);
            var copy = PowerLog.Open(export);
            Assert.Equal(2, copy.Count);
            Assert.Equal(0, copy.TrailingBytes);
            Assert.Equal(3.3f, copy.Traces[0][1]);
            Assert.Equal(frame.FileBytes, new FileInfo(export).Length);
            await Assert.ThrowsAsync<IOException>(() => frame.ExportDlogAsync(frame.FilePath!));
        }
        finally { finish.Set(); await recording; }
        var all = record.Window(0);
        Assert.Equal(10, all.Count);
        await all.ExportDlogAsync(export);
        Assert.Equal(File.ReadAllBytes(record.Path!), File.ReadAllBytes(export));
    }

    [Fact]
    public async Task FailedOrCancelledExportLeavesExistingFileAlone()
    {
        Directory.CreateDirectory(_folder);
        string path = Path.Combine(_folder, "saved.png");
        await File.WriteAllTextAsync(path, "keep");
        using var stream = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => PowerFileExport.SaveAsync(stream, 4, path));
        stream.Position = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PowerFileExport.SaveAsync(stream, 3, path, new(true)));
        Assert.Equal("keep", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.EnumerateFiles(_folder));
    }

    [Fact]
    public async Task SocketPreservesNewlinesInsideFragmentedBinaryResponse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new N6705Socket("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        using var peer = await listener.AcceptTcpClientAsync();
        var request = Task.Run(() => client.Block("FETC:ELOG? 1000,(@1)"));
        var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        Assert.Equal("FETC:ELOG? 1000,(@1)", await reader.ReadLineAsync());
        foreach (byte b in new byte[] { 35, 49, 52, 0, 10, 13, 10, 10 }) await stream.WriteAsync(new byte[] { b });
        Assert.Equal(new byte[] { 0, 10, 13, 10 }, await request);
    }
}
