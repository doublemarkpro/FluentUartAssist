using System.Globalization;
using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private static readonly double[] NIntervals = [.001024, .00512, .02048, .1024];
    private static readonly int[] NSeconds = [0, 5, 30, 60, 300, 1800];
    private static readonly double[] NSpans = [.5, 2, 6, 12];
    private static string NPreferences => LocalFiles.PathFor("n6705.json");
    private sealed record NOptions(string Host, string Folder, int Bus, int Period, int Duration);
    private N6705? _nDevice;
    private N6705Module? _nModule;
    private N6705Output? _nOutput;
    private N6705Record? _nRecord;
    private ElogQuantity[] _nQuantities = [];
    private ElogRange[] _nRanges = [];
    private bool _nBusy, _nBinding;
    private string _nFileFooter = "";
    private CancellationTokenSource? _nStop;
    private Task _nDrain = Task.CompletedTask;
    private readonly DispatcherTimer _nRefresh = new() { Interval = TimeSpan.FromMilliseconds(125) };

    private void InitN6705()
    {
        NOptions? saved = null;
        try
        {
            if (File.Exists(NPreferences)) saved = JsonSerializer.Deserialize<NOptions>(File.ReadAllBytes(NPreferences));
        }
        catch (Exception ex) { Notify("读取电源采集配置失败。" + ex.Message); }
        NHost.Text = saved?.Host ?? "";
        NFolder.Text = string.IsNullOrWhiteSpace(saved?.Folder) ? LocalFiles.PathFor(@"Captures\Power") : saved.Folder;
        NBus.ItemsSource = new[] { "网口", "USB" };
        NBus.SelectedIndex = saved?.Bus == 1 ? 1 : 0;
        NPeriod.ItemsSource = new[] { "1.024 ms", "5.12 ms", "20.48 ms", "102.4 ms" };
        NPeriod.SelectedIndex = Math.Clamp(saved?.Period ?? 1, 0, NIntervals.Length - 1);
        NDuration.ItemsSource = new[] { "连续", "5 秒", "30 秒", "1 分钟", "5 分钟", "30 分钟" };
        NDuration.SelectedIndex = Math.Clamp(saved?.Duration ?? 0, 0, NSeconds.Length - 1);
        NSpan.ItemsSource = new[] { "500 ms", "2 s", "6 s", "12 s" };
        NSpan.SelectedIndex = 2;
        NBus.SelectionChanged += (_, _) => { NBusChanged(); if (NBus.SelectedIndex == 1) NFind(this, new()); };
        NChannel.SelectionChanged += (_, _) =>
        {
            if (!_nBinding && NChannel.SelectedItem is N6705Module module && module != _nModule && !_nBusy)
                NSelect(module);
        };
        NQuantity.SelectionChanged += (_, _) => NRangeChanged();
        NRange.SelectionChanged += (_, _) => NRangeChanged();
        NVolts.TextChanged += (_, _) => NOutputButtons();
        NAmps.TextChanged += (_, _) => NOutputButtons();
        NSpan.SelectionChanged += (_, _) => { NCursor.IsChecked = false; NDraw(); };
        NSeek.ValueChanged += (_, _) => { if (!_nBinding && _nFrame != null) { NCursor.IsChecked = true; NDraw(); } };
        foreach (var box in new[] { NShowV, NShowI, NShowW })
            box.Click += (_, _) =>
            {
                if (!new[] { NShowV, NShowI, NShowW }.Any(b => b.IsEnabled && b.IsChecked == true))
                    box.IsChecked = true;
                NDraw();
            };
        _nRefresh.Tick += (_, _) =>
        {
            if (PowerLayout.Visibility == Visibility.Visible && NLive.Visibility == Visibility.Visible) NDraw();
        };
        NBusChanged();
    }

    private void NSave()
    {
        try { LocalFiles.Save(NPreferences, new NOptions(NHost.Text.Trim(), NFolder.Text, NBus.SelectedIndex, NPeriod.SelectedIndex, NDuration.SelectedIndex)); }
        catch (Exception ex) { Notify("保存电源采集配置失败。" + ex.Message); }
    }

    private void NModeClick(object sender, RoutedEventArgs e) => NView(NMode.IsChecked == true);

    private void NView(bool live, bool loading = false)
    {
        if (!loading && (_nStop != null || _nBusy || _projectBusy || _powerJob != null))
        {
            NMode.IsChecked = NLive.Visibility == Visibility.Visible;
            return;
        }
        if (live && NLive.Visibility == Visibility.Collapsed) _nFileFooter = PowerFooter.Text;
        NMode.IsChecked = live;
        NModeLabel.Text = live ? "返回 DLOG" : "实时采集";
        NModeIcon.Glyph = live ? "\uE72B" : "\uE945";
        NLive.Visibility = NToolbar.Visibility = ShowFlash(live);
        PowerFileBar.Visibility = ShowFlash(!live);
        PowerEmpty.Visibility = ShowFlash(!live && _power == null);
        PowerBody.Visibility = ShowFlash(!live && _power != null);
        if (live)
        {
            NDraw();
            if (NBus.SelectedIndex == 1 && _nDevice == null && NUsb.Items.Count == 0) NFind(this, new());
        }
        else
        {
            PowerFooter.Text = _nFileFooter;
            QueuePowerDraw();
        }
    }

    private void NBusChanged()
    {
        bool usb = NBus.SelectedIndex == 1;
        NHost.Visibility = ShowFlash(!usb);
        NUsb.Visibility = NScan.Visibility = ShowFlash(usb);
        NMessage.Text = usb ? "使用 64 位 VISA，刷新后选择 USB 设备。" : "通过 TCP 5025 连接，仅查询仪器与模块。";
        NControls();
    }

    private async Task NWork(Func<Task> action)
    {
        if (_nBusy || _closed || _exiting) return;
        _nBusy = true;
        NControls();
        try { await action(); }
        catch (Exception ex)
        {
            if (_closed) return;
            if (_nDevice != null && ex is IOException or InvalidDataException or ObjectDisposedException)
                NDrop();
            NMessage.Text = ex.Message;
            Notify("N6705 · " + ex.Message);
        }
        finally
        {
            _nBusy = false;
            if (!_closed) { NControls(); NDraw(); }
        }
    }

    private async void NFind(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        NMessage.Text = "正在查找 USB 仪器…";
        NUsb.ItemsSource = null;
        var resources = await Task.Run(N6705.FindUsb);
        NUsb.ItemsSource = resources;
        NUsb.SelectedIndex = resources.Length == 0 ? -1 : 0;
        NMessage.Text = resources.Length == 0 ? "未发现设备，请检查 USB 数据线、64 位 VISA 和 USBTMC 驱动后刷新。" : "请选择 6705 对应的 VISA 地址。";
    });

    private void NDrop()
    {
        _nDevice?.Dispose();
        _nDevice = null;
        _nOutput = null;
        _nModule = null;
        NChannel.ItemsSource = null;
        NVolts.Text = NAmps.Text = "";
        NQuantity.ItemsSource = NRange.ItemsSource = null;
        NRangeHint.Text = "";
    }

    private async void NConnectClick(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        if (_nDevice != null)
        {
            NDrop();
            NMessage.Text = "已断开，仪器输出保持原状态。";
            return;
        }
        bool usb = NBus.SelectedIndex == 1;
        string address = usb ? (string?)NUsb.SelectedItem ?? "" : NHost.Text.Trim();
        if (address.Length == 0) throw new ArgumentException(usb ? "请先刷新并选择 USB 仪器。" : "请填写 IP 或主机名。");
        NMessage.Text = "正在读取仪器和模块…";
        var device = await Task.Run(() => usb ? N6705.Usb(address) : N6705.Lan(address));
        if (_closed || _exiting) { device.Dispose(); return; }
        _nDevice = device;
        _nBinding = true;
        NChannel.ItemsSource = device.Channels.ToArray();
        NChannel.SelectedIndex = 0;
        _nBinding = false;
        NSave();
        await NLoadModule(device, device.Channels[0]);
    });

    private async void NSelect(N6705Module module)
    {
        if (_nDevice is { } device) await NWork(() => NLoadModule(device, module));
    }

    private async Task NLoadModule(N6705 device, N6705Module module)
    {
        _nModule = module;
        _nOutput = null;
        _nRecord = null;
        _nFrame = null;
        NCursor.IsChecked = false;
        NInfo.Visibility = Visibility.Collapsed;
        _nQuantities = module.Simultaneous ? [ElogQuantity.Both, ElogQuantity.Current, ElogQuantity.Voltage]
            : [ElogQuantity.Current, ElogQuantity.Voltage];
        NQuantity.ItemsSource = _nQuantities.Select(q => q switch
        {
            ElogQuantity.Both => "电压 + 电流 · 同步", ElogQuantity.Current => "仅电流", _ => "仅电压"
        }).ToArray();
        NQuantity.SelectedIndex = 0;
        _nRanges = Enum.GetValues<ElogRange>().Where(r => r switch
        {
            ElogRange.Auto => module.AutoRange, ElogRange.Micro10 => module.TenMicroamps,
            ElogRange.Maximum => true, _ => module.Smu
        }).ToArray();
        NRange.ItemsSource = _nRanges.Select(r => r switch
        {
            ElogRange.Auto => "Auto · 自动切档", ElogRange.Micro10 => "10 µA · 固定",
            ElogRange.Milli1 => "1 mA · 固定", ElogRange.Milli100 => "100 mA · 固定", _ => "最大量程"
        }).ToArray();
        NRange.SelectedIndex = 0;
        NRangeChanged();
        NDraw();
        NSetOutput(await Task.Run(() => device.Output(module)));
        NMessage.Text = !device.LoggerAvailable ? "选件 055 未提供外部记录。" :
            $"已识别 {device.Channels.Count} 个通道 · " + (module.Simultaneous ? "支持同步测量" : "电流或电压单选");
    }

    private void NRangeChanged()
    {
        if (NQuantity.SelectedIndex < 0 || NRange.SelectedIndex < 0) return;
        bool current = _nQuantities[NQuantity.SelectedIndex] != ElogQuantity.Voltage;
        NRange.IsEnabled = NQuantity.IsEnabled && current && _nRanges.Length > 1;
        NRangeHint.Text = !current ? "仅记录电压。" : _nRanges[NRange.SelectedIndex] switch
        {
            ElogRange.Auto => "适合休眠与唤醒切换，自动量程不含 10 µA 档。",
            ElogRange.Maximum => _nModule?.AutoRange == true ? "固定最大量程，微小电流建议选 Auto。" : "此模块不提供无缝 Auto，低电流分辨率受限。",
            _ => "固定测量档，唤醒电流可能超量程。此设置不会限制输出电流。"
        };
    }

    private void NSetOutput(N6705Output state)
    {
        _nOutput = state;
        NVolts.Text = state.Voltage?.ToString("G12") ?? "";
        NAmps.Text = state.Limit?.ToString("G12") ?? "";
    }

    private void NControls()
    {
        bool connected = _nDevice != null, running = _nStop != null;
        NMode.IsEnabled = !running && !_nBusy;
        if (NLive.Visibility == Visibility.Visible)
        {
            NModeLabel.Text = running ? "实时采集" : "返回 DLOG";
            NModeIcon.Glyph = running ? "\uE945" : "\uE72B";
        }
        NBus.IsEnabled = NUsb.IsEnabled = NHost.IsEnabled = NScan.IsEnabled = !connected && !_nBusy;
        NUsbDownload.Visibility = ShowFlash(NBus.SelectedIndex == 1 && !connected);
        NChannel.IsEnabled = connected && !running && !_nBusy;
        NIdentity.Text = _nDevice is { } device ? $"{device.Model} · {device.Serial}" : "未连接";
        ToolTipService.SetToolTip(NIdentity, NIdentity.Text);
        NConnect.Content = connected ? "断开连接" : "连接仪器";
        NConnect.IsEnabled = !running && !_nBusy;
        NPeriod.IsEnabled = NDuration.IsEnabled = NChooseFolder.IsEnabled = !running && !_nBusy;
        NQuantity.IsEnabled = connected && NPeriod.IsEnabled;
        NRange.IsEnabled = false;
        NRangeChanged();
        NRead.IsEnabled = connected && !_nBusy;
        NOn.Text = _nOutput is null ? "—" : _nOutput.Enabled ? "输出已开" : "输出已关";
        NEnable.Content = _nOutput?.Enabled == true ? "关闭输出" : "开启输出";
        SetConnectionStyle(NEnable, _nOutput?.Enabled == true);
        NVolts.IsEnabled = NAmps.IsEnabled = !_nBusy && _nOutput is { Enabled: false, Editable: true };
        NOutputButtons();
        NSourceHint.Text = !connected ? "连接后读取仪器设定。" :
            _nOutput is not { Editable: true } ? "仅测量。电源模块请在仪器上选择电压优先模式。" :
            _nOutput.Enabled ? "停止采集或断开连接都不会关断输出。" :
            "应用设定后，需单独确认开启输出。";
        NRun.Content = running ? "停止采集" : "开始采集";
        SetConnectionStyle(NRun, running);
        NRun.IsEnabled = running ? !_nStop!.IsCancellationRequested :
            !_nBusy && _nDevice?.LoggerAvailable == true && _nModule != null && NRange.SelectedIndex >= 0 && NQuantity.SelectedIndex >= 0;
        NReview.IsEnabled = !running && !_nBusy && _nRecord?.Path != null;
        NReview.Visibility = ShowFlash(_nRecord?.Path != null && !running);
        ToolTipService.SetToolTip(NReview, _nRecord?.Path ?? "");
        ToolTipService.SetToolTip(NFolder, NFolder.Text);
    }

    private static double NInput(TextBox box) => double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var n)
        || double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? n : double.NaN;

    private void NOutputButtons()
    {
        NApply.IsEnabled = NVolts.IsEnabled;
        NEnable.IsEnabled = !_nBusy && _nModule?.CanSource == true && _nOutput is { } o &&
            (o.Enabled || o is { Voltage: >= 0, Limit: > 0 } && NInput(NVolts) == o.Voltage && NInput(NAmps) == o.Limit);
    }

    private async void NReadClick(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        if (_nDevice is not { } d || _nModule is not { } m) return;
        NSetOutput(await Task.Run(() => d.Output(m)));
        NMessage.Text = $"{m} · 已刷新设定和输出状态。";
    });

    private async void NApplyClick(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        if (_nDevice is not { } d || _nModule is not { } m) return;
        double volts = NInput(NVolts), amps = NInput(NAmps);
        await NChange(d, m, () => d.Apply(m, volts, amps));
        NMessage.Text = $"回读设定  {_nOutput!.Voltage:G7} V · {_nOutput.Limit:G7} A";
    });

    private async Task NChange(N6705 device, N6705Module module, Func<N6705Output> operation)
    {
        try { NSetOutput(await Task.Run(operation)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            NSetOutput(await Task.Run(() => device.Output(module)));
            throw;
        }
    }

    private async void NEnableClick(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        if (_nDevice is not { } d || _nModule is not { } m || _nOutput is not { } o) return;
        if (!o.Enabled)
        {
            var dialog = Dialog($"开启 CH{m.Channel} 输出？",
                $"{d.Model} · {d.Serial} · {m.Model}\n设定电压 {o.Voltage:G9} V，正限流 {o.Limit:G9} A。\n请确认接线、极性、保护设置和负载额定值。停止采集不会关闭输出。",
                "确认开启", NLive);
            dialog.DefaultButton = ContentDialogButton.Close;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || _exiting || d != _nDevice) return;
        }
        await NChange(d, m, () => d.Switch(m, !o.Enabled, o));
        NMessage.Text = $"{m} · 输出已{(o.Enabled ? "关" : "开")}。";
    });

    private async void NFolderClick(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        if (await DataFolderPath() is { } path) { NFolder.Text = path; NSave(); }
    });

    private async void NReviewClick(object sender, RoutedEventArgs e)
    {
        if (_nRecord?.Path is not { } path || _nStop != null || _nBusy) return;
        NView(false);
        await LoadPowerAsync(path);
    }

    private void NRunClick(object sender, RoutedEventArgs e)
    {
        if (_nStop != null) { _nStop.Cancel(); NRun.IsEnabled = false; return; }
        if (_nDevice is not { } device || _nModule == null || _nBusy || _closed || _exiting || _projectBusy ||
            NQuantity.SelectedIndex < 0 || NRange.SelectedIndex < 0 || NPeriod.SelectedIndex < 0 || NDuration.SelectedIndex < 0) return;
        var settings = new ElogSettings(_nModule, _nQuantities[NQuantity.SelectedIndex], _nRanges[NRange.SelectedIndex],
            NIntervals[NPeriod.SelectedIndex], NSeconds[NDuration.SelectedIndex], NFolder.Text);
        NSave();
        _nDrain = NRecordAsync(device, new N6705Record(settings));
    }

    private async Task NRecordAsync(N6705 device, N6705Record record)
    {
        using var stop = _nStop = new();
        _nRecord = record;
        _nFrame = null;
        NCursor.IsChecked = false;
        NInfo.Visibility = Visibility.Collapsed;
        NControls();
        NDraw();
        _nRefresh.Start();
        try
        {
            await Task.Run(() => device.Capture(record, stop.Token));
            NMessage.Text = record.Path == null ? "停止时还没有完整的采样点。" :
                (record.Window(0).Limited ? "已达单文件大小上限。" : "采集结束。") + "已保存，可分析完整记录。";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { NMessage.Text = "采集已取消。"; }
        catch (Exception ex)
        {
            if (ex is IOException or InvalidDataException or ObjectDisposedException)
            {
                NDrop();
                NMessage.Text = "采集异常，请在仪器上确认输出与记录状态。";
            }
            NInfo.Text = ex.Message + (record.Path != null ? " 已保留收到的数据。" : "");
            NInfo.Visibility = Visibility.Visible;
            Notify("N6705 · " + NInfo.Text);
        }
        finally
        {
            _nRefresh.Stop();
            _nStop = null;
            if (!_closed && !_exiting) { NControls(); NDraw(); }
        }
    }
}
