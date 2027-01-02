using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel : UserControl, IDisposable
{
    private sealed class Connection : IDisposable
    {
        public LyLinkHid Hid { get; }
        public LyLinkClient Client { get; }
        public LyLinkCapture Capture { get; }
        public string Product { get; }
        public string Version { get; }
        public LyLinkDevice Device { get; }
        public LyLinkFrame First { get; }
        public bool HasMeter { get; } = true;
        public Connection(LyLinkDevice device, bool readQueue)
        {
            Hid = LyLinkHid.Open(device);
            try
            {
                Device = device with { Serial = Hid.Serial };
                Client = new(packet => Hid.Exchange(packet));
                Product = Client.Product;
                Version = Client.Firmware;
                Capture = new(Client, readQueue);
                try { First = Capture.Poll(); }
                catch (NotSupportedException)
                {
                    HasMeter = false;
                    First = new(new(false, false, false, 0, 0, 0, null, null, null, null), [], 0, "不支持功耗查询");
                }
            }
            catch { Hid.Dispose(); throw; }
        }
        public void Dispose() => Hid.Dispose();
    }

    public Func<string, bool>? IsClaimed { get; set; }
    public Action? StateChanged { get; set; }
    public Action<string>? OpenTerminal { get; set; }
    public string? ActiveSerial { get; private set; }
    private bool PortBusy => session?.Device.Port is string port && IsPortInUse?.Invoke(port) == true;
    internal bool UsesSharedPins(string port) =>
        session?.Device.Port is string current && string.Equals(current, port, StringComparison.OrdinalIgnoreCase)
        && (PinsInUse || NorRunning && (norReal || fatScanning) || LogicRunning || BusRunning && busPage == 14 && spiState.Real ||
            busy && page is 15 or 16);
    public bool RequiresWait => Maintaining || TuneRunning || MemoryRunning || FaultBusy ||
        BusRunning || PinsInUse || NorRunning || LogicRunning || modal || McuFlashRunning || OfflineDeviceBusy || FlashRunning;
    public bool HasContent => faultSnapshot != null || beforeUpgrade != null || RtosHasData || TuneHasData || MemoryHasData ||
        fatPath.Length > 0 || BusHasData || norData != null || norImage != null ||
        ScopeHasData || LogicHasData || offlineRecords.Count > 0 || offlinePackage != null || McuFlashHasData || job != null || ActiveSerial != null || Tracing || samples > 0 || Points.Count > 0 || tapDraft.Length > 0 ||
        (!flashExample && flashFiles.Count > 0);

    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    readonly List<(DateTime At, string Kind, string Text)> events = [];
    readonly List<Action> refresh = [];
    LyLinkDevice[] devices = [];
    Connection? session;
    LyLinkHistory history = new(300);
    LyLinkFrame? last;
    LyLinkMeter? Meter => last?.Meter;
    Task polling = Task.CompletedTask;
    bool disposed, busy, modal, loadedOnce, narrow, tight, tall;
    bool readQueue = true;
    bool visible => IsLoaded && Parent is not FrameworkElement { Visibility: Visibility.Collapsed };
    bool dark => ActualTheme == ElementTheme.Dark;
    int selected = -1, page, channel, seconds = 10, scanTicks;
    string target = "", error = "", hint = "";
    bool online => session != null;
    long lost;
    IReadOnlyList<LyLinkSample> Points => history.Points;

    public LyLinkPanel()
    {
        ReadDisplayChoices();
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        ActualThemeChanged += (_, _) => Render();
        SizeChanged += (_, e) =>
        {
            var size = (e.NewSize.Width < 960, e.NewSize.Width < 805, e.NewSize.Height >= 696);
            if ((narrow, tight, tall) == size) return;
            (narrow, tight, tall) = size;
            Render();
        };
        Loaded += (_, _) =>
        {
            if (disposed) return;
            Render();
            if (loadedOnce) return;
            loadedOnce = true;
            timer.Start();
            Scan();
        };
        timer.Tick += OnTimer;
    }

    void Log(string kind, string text)
    {
        events.Insert(0, (DateTime.Now, kind, text));
        if (events.Count > 250) events.RemoveAt(events.Count - 1);
    }

    void Warn(string message)
    {
        error = message;
        Log("提示", message);
        Render();
    }

    async void Scan(bool automatic = false)
    {
        if (disposed || busy || online || modal) return;
        busy = true;
        if (!automatic) { hint = "正在查找控制接口…"; error = ""; Render(); }
        try
        {
            var list = await Task.Run(LyLinkHid.Scan);
            if (disposed || (automatic && list.SequenceEqual(devices))) return;
            string? prev = devices.ElementAtOrDefault(selected)?.Path;
            devices = list;
            selected = Array.FindIndex(list, d => d.Path == prev);
            if (selected < 0 && list.Length == 1) selected = 0;
            if (!automatic) Log("设备", $"发现 {list.Length} 台 LY-Link");
        }
        catch (Exception e) { error = "设备扫描失败 · " + e.Message; }
        finally
        {
            busy = false;
            hint = "";
            if (!automatic || devices != shownDevices || error.Length > 0) Render();
        }
    }
    LyLinkDevice[]? shownDevices;

    async void Connect()
    {
        if (PinsInUse) { Warn("请先恢复引脚。"); return; }
        if (busy || disposed || modal) return;
        if (online)
        {
            busy = true;
            await polling;
            if (!disposed) End("已断开 USB 监听，调试器供电保持不变。");
            busy = false;
            Render();
            return;
        }
        if (devices.ElementAtOrDefault(selected) is not { } device) { Warn("请先选择一台调试器。"); return; }
        if (IsClaimed?.Invoke(device.Serial) == true) { Warn("此调试器已在另一个会话连接。"); return; }
        busy = true;
        ActiveSerial = device.Serial;
        StateChanged?.Invoke();
        error = "";
        hint = "正在连接并读取采样…";
        Render();
        try
        {
            var queue = readQueue;
            var c = await Task.Run(() => new Connection(device, queue));
            if (disposed) { c.Dispose(); return; }
            if (IsClaimed?.Invoke(c.Hid.Serial) == true)
            {
                c.Dispose();
                throw new IOException("此调试器已在另一个会话连接。");
            }
            session = c;
            ResetChannels();
            ActiveSerial = c.Hid.Serial;
            knownIds.Add(c.Hid.Serial);
            history = new(300);
            target = "";
            lost = 0;
            last = c.First;
            history.Append(last.Samples);
            Log("连接", $"{ActiveSerial}  ·  固件 {c.Version}  ·  {last.Source}");
            if (last.Meter.Tripped) Log("保护", "过流保护已触发。");
        }
        catch (Exception e) { End("连接失败 · " + e.Message, true); }
        finally
        {
            busy = false;
            hint = "";
            if (!disposed) { StateChanged?.Invoke(); Render(); }
        }
    }

    void End(string why, bool failed = false)
    {
        ResetOfflineDevice();
        if (flashReal) { flashStop?.Cancel(); flashReal = false; ResetFlashStatus(); }
        InvalidateDebug("USB 连接已结束");
        if (ActiveSerial != null) Log("断开", ActiveSerial + "  ·  " + why);
        ReleasePinsAtEnd(session);
        session?.Dispose();
        session = null;
        ResetChannels();
        ActiveSerial = null;
        last = null;
        error = failed ? why : "";
        StateChanged?.Invoke();
    }

    void OnTimer(object? sender, object e)
    {
        if (NorRunning && page is 17 or 18 && !disposed)
            foreach (var update in refresh) update();
        if (disposed || busy || !polling.IsCompleted) return;
        if (session == null)
        {
            if (++scanTicks >= 12 && visible && !modal) { scanTicks = 0; Scan(true); }
        }
        else polling = ReadFrame(session);
    }

    async Task ReadFrame(Connection current)
    {
        try
        {
            bool redraw = await ReadChannels(current);
            if (disposed || session != current) return;
            long now = Environment.TickCount64;
            if (now < nextMeter || !current.HasMeter)
            {
                if (!current.HasMeter && now >= nextMeter)
                {
                    nextMeter = now + 2200;
                    await Task.Run(() => current.Client.Product);
                }
                if (disposed || session != current) return;
                if (redraw) Render();
                else if (visible && page is 2 or 3) foreach (var update in refresh) update();
                return;
            }
            nextMeter = now + 190;
            var frame = await Task.Run(current.Capture.Poll);
            if (disposed || session != current) return;
            var m = frame.Meter;
            var prev = last!.Meter;
            redraw |= m.Tripped != prev.Tripped || page is 0 or 1 &&
                        (m.Powered != prev.Powered || m.Present != prev.Present ||
                         m.LimitMa != prev.LimitMa || m.RateHz != prev.RateHz || frame.Source != last.Source);
            if (m.Powered != prev.Powered || (m.Tripped && !prev.Tripped))
            {
                InvalidateDebug("目标供电状态变化，请重新检测");
                redraw = true;
            }
            if (m.Tripped && !prev.Tripped) Log("保护", "过流保护已触发，请检查负载。");
            if (m.Powered != prev.Powered) { target = ""; Log("供电", m.Powered ? "目标供电已开启" : "目标供电已关闭"); }
            if (frame.Lost != 0)
            {
                lost += frame.Lost;
                Log("缺采", $"调试器报告丢失 {frame.Lost} 点。");
                redraw |= page == 4;
            }
            last = frame;
            history.Append(frame.Samples);
            if (redraw) Render();
            else if (visible && page != 6) foreach (var update in refresh) update();
        }
        catch (Exception e)
        {
            if (!disposed && session == current)
            {
                End("读取中断，已释放调试器 · " + e.Message, true);
                Render();
            }
        }
    }

    async Task Run(Connection captured, Action<Connection> work, string description, bool writes = false)
    {
        if (disposed || busy || captured != session) return;
        busy = true;
        error = "";
        hint = description + "…";
        Render();
        try
        {
            await polling;
            if (disposed || captured != session) return;
            await Task.Run(() => work(captured));
            if (!disposed) Log("操作", description + "完成");
        }
        catch (Exception e)
        {
            if (disposed) return;
            string message = e.Message + (writes ? " 请以设备回读为准，未自动重试。" : "");
            if (e is IOException or TimeoutException) End(message, true);
            else Warn(message);
        }
        finally { busy = false; hint = ""; Render(); }
    }

    async void Identify()
    {
        if (HardwareBusy) { Warn("请先停止变量追踪以释放 SWD。"); return; }
        if (busy || session is not { } c) return;
        LyLinkTargetInfo? result = null;
        bool completed = false;
        if (flashReal) ResetFlashStatus();
        mcu = null;
        target = debugNote = "";
        await Run(c, x => { result = x.Client.ReadTargetInfo(); completed = true; }, "识别目标芯片");
        if (!completed || c != session || disposed) return;
        mcu = result;
        target = result?.Model ?? "未识别到目标";
        Log("目标", target);
        Render();
    }

    async Task<bool> Dialog(string title, FrameworkElement body, string? ok = null)
    {
        if (disposed || modal || XamlRoot == null) return false;
        modal = true;
        try
        {
            var d = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = body,
                PrimaryButtonText = ok ?? "",
                CloseButtonText = ok == null ? "关闭" : "取消",
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = ActualTheme
            };
            return await d.ShowAsync() == ContentDialogResult.Primary && !disposed;
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); return false; }
        finally { modal = false; if (page == 24) Render(); }
    }

    async void Control(LyLinkControl kind)
    {
        if (HardwareBusy) { Warn("请先停止变量追踪再调整供电或采样设置。"); return; }
        if (busy || session is not { } c || Meter is not { Present: true } m) return;
        var (title, help) = kind switch
        {
            LyLinkControl.Limit => ("调整过流阈值", "请确认目标允许的最大电流。提高阈值会降低保护灵敏度。"),
            LyLinkControl.Rate => ("设置采样率", "更改调试器采样率会影响同时使用它的其他程序。"),
            LyLinkControl.Off => ("关闭目标供电", "目标板可能立即断电，运行中的调试和写入会中断。"),
            LyLinkControl.On => ("开启目标供电", "将开启 3.3 V 输出。请先核对接线并确认没有其他电源同时供电。"),
            LyLinkControl.Restore => ("解除过流保护", "该操作可能恢复 3.3 V 输出。请先排除短路或过载，并确认目标没有其他供电。"),
            _ => ("清零累计电量", "将清除调试器中的累计电量，操作无法撤销。")
        };
        var body = V(12, T("LY-Link  ·  " + c.Hid.Serial, 14, true), Wrap(help, 14, Ink));
        if (kind is LyLinkControl.On or LyLinkControl.Restore && m.LimitMa is null or 0)
            body.Children.Add(Wrap(m.LimitMa == 0 ? "过流保护已关闭。建议先设置保护阈值，再开启输出。" :
                "当前无法确认过流保护阈值，请先核对供电条件。", 14, Red));
        body.MaxWidth = 400;
        NumberBox? edit = null;
        if (kind is LyLinkControl.Limit or LyLinkControl.Rate)
        {
            bool limit = kind == LyLinkControl.Limit;
            edit = new NumberBox
            {
                Header = limit ? "阈值 / mA（1–800）" : "采样率 / Hz（20–1000）",
                Minimum = limit ? 1 : 20,
                Maximum = limit ? 800 : 1000,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                SmallChange = 10,
                ValidationMode = NumberBoxValidationMode.Disabled,
                Value = (limit ? m.LimitMa : m.RateHz) ?? double.NaN
            };
            body.Children.Add(edit);
        }
        if (!await Dialog(title, body, edit == null ? title : "应用到调试器") || c != session || disposed) return;
        int number = 0;
        if (edit != null)
        {
            if (!int.TryParse(edit.Text, out number) || number != edit.Value || number < edit.Minimum || number > edit.Maximum)
            { Warn("请输入指定范围内的整数。未写入设备。"); return; }
            if (number == (kind == LyLinkControl.Limit ? m.LimitMa : m.RateHz)) return;
        }
        LyLinkMeter? actual = null;
        await Run(c, x => actual = x.Client.Apply(kind, number, m), title + (edit == null ? "" : " · " + number), true);
        if (actual == null || session != c || disposed) return;
        if (m.Powered != actual.Powered) InvalidateDebug("目标供电状态变化，请重新检测");
        last = last! with { Meter = actual };
        Render();
    }

    async void Export()
    {
        if (disposed || modal || XamlRoot == null) return;
        var snapshot = history.Window(seconds);
        if (snapshot.Length == 0) { Warn("当前还没有可导出的采样。"); return; }
        modal = true;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            { SuggestedFileName = $"LY-Link-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".csv" };
            picker.FileTypeChoices.Add("CSV 表格", new[] { ".csv" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 .csv 文件。");
            await File.WriteAllTextAsync(path, await Task.Run(() => LyLinkHistory.Export(snapshot)), new UTF8Encoding(true));
            Log("导出", $"已保存 {snapshot.Length:N0} 点 · {System.IO.Path.GetFileName(path)}");
            if (!disposed) Render();
        }
        catch (Exception e) { if (!disposed) Warn(e.Message); }
        finally { modal = false; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        faultStop?.Cancel();
        maintenanceStop?.Cancel();
        IsPortInUse = null;
        CancelTune();
        SaveDisplayChoices();
        DisposeRtos();
        CancelMemory();
        CancelBus();
        norStop?.Cancel();
        CancelLogic();
        DisposeScope();
        CancelMcuFlash();
        ResetOfflineDevice();
        flashStop?.Cancel();
        flashDisplay.Stop();
        flashDisplay.Tick -= DisplayFlash;
        traceStop?.Cancel();
        traceDisplay.Stop();
        traceDisplay.Tick -= DisplayTrace;
        timer.Stop();
        timer.Tick -= OnTimer;
        var previous = session;
        session = null;
        ActiveSerial = null;
        if (previous != null) _ = Task.Run(() => { ReleasePinsAtEnd(previous); previous.Dispose(); });
        refresh.Clear();
        StateChanged = null;
        IsClaimed = null;
        OpenTerminal = null;
    }
}
