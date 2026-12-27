using System.Globalization;
using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private static readonly double[] NIntervals = [.001024, .00512, .02048, .1024];
    private static readonly int[] NSeconds = [0, 5, 30, 60, 300, 1800];
    private static readonly double[] NSpans = [.5, 2, 6, 12];
    private static string NPreferences => LocalFiles.PathFor("n6705.json");
    private sealed record NOptions(string Host, string Folder, int Bus, int Period, int Duration, int DelayMs = ElogSettings.DefaultDelayMs);
    private int _nSavedDelay;
    private N6705? _nDevice;
    private N6705Module? _nModule;
    private N6705Output? _nOutput;
    private N6705Record? _nRecord;
    private ElogQuantity[] _nQuantities = [];
    private ElogRange[] _nRanges = [];
    private bool _nBusy, _nBinding, _nArmed;
    private string _nFileFooter = "";
    private CancellationTokenSource? _nStop;
    private Task _nDrain = Task.CompletedTask;
    private readonly DispatcherTimer _nRefresh = new() { Interval = TimeSpan.FromMilliseconds(125) };

    private static NOptions? ReadNOptions() =>
        File.Exists(NPreferences) ? JsonSerializer.Deserialize<NOptions>(File.ReadAllBytes(NPreferences)) : null;

    private static string NRecordFolder(NOptions? options) =>
        string.IsNullOrWhiteSpace(options?.Folder) ? LocalFiles.PathFor(@"Captures\Power") : options.Folder;

    private void InitN6705()
    {
        SetActionColors(NStartOutput, 0xAE4C08, 0x983F04, 0x7B3400);
        NStartOutput.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
        NOptions? saved = null;
        try { saved = ReadNOptions(); }
        catch (Exception ex) { Notify("读取电源采集配置失败。" + ex.Message); }
        NHost.Text = saved?.Host ?? "";
        NFolder.Text = NRecordFolder(saved);
        NBus.ItemsSource = new[] { "网口", "USB" };
        NBus.SelectedIndex = saved?.Bus == 1 ? 1 : 0;
        NPeriod.ItemsSource = new[] { "1.024 ms", "5.12 ms", "20.48 ms", "102.4 ms" };
        NPeriod.SelectedIndex = Math.Clamp(saved?.Period ?? 1, 0, NIntervals.Length - 1);
        NDuration.ItemsSource = new[] { "连续", "5 秒", "30 秒", "1 分钟", "5 分钟", "30 分钟" };
        NDuration.SelectedIndex = Math.Clamp(saved?.Duration ?? 0, 0, NSeconds.Length - 1);
        _nSavedDelay = saved is { DelayMs: >= 1 and <= ElogSettings.MaxDelayMs } ? saved.DelayMs : ElogSettings.DefaultDelayMs;
        NDelay.Text = _nSavedDelay.ToString(CultureInfo.InvariantCulture);
        NDelay.TextChanged += (_, _) => NOutputButtons();
        NDelay.LostFocus += (_, _) => { if (NDelayMs is int ms && ms != _nSavedDelay) NSave(); };
        NSpan.ItemsSource = new[] { "500 ms", "2 s", "6 s", "12 s" };
        NSpan.SelectedIndex = 2;
        NBus.SelectionChanged += (_, _) => { NBusChanged(); if (NBus.SelectedIndex == 1) NFind(this, new()); };
        NChannel.SelectionChanged += (_, _) =>
        {
            if (!_nBinding && NChannel.SelectedItem is N6705Module module && module != _nModule && !_nBusy)
                NSelect(module);
        };
        NQuantity.SelectionChanged += (_, _) => { NRangeChanged(); NStorageChanged(); NOutputButtons(); };
        NPeriod.SelectionChanged += (_, _) => { NStorageChanged(); NOutputButtons(); };
        NDuration.SelectionChanged += (_, _) => { NStorageChanged(); NOutputButtons(); };
        NRange.SelectionChanged += (_, _) => NRangeChanged();
        foreach (var box in new[] { NVolts, NAmps })
        {
            box.SizeChanged += (_, _) => NFitSetpoint(box);
            box.TextChanged += (_, _) => { NFitSetpoint(box); NOutputButtons(); };
            box.GotFocus += (_, _) => box.SelectAll();
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape && _nOutput is { } output)
                {
                    box.Text = N6705Output.FormatSetpoint(box == NVolts ? output.Voltage : output.Limit);
                    box.SelectAll();
                    e.Handled = true;
                }
                else if (e.Key == Windows.System.VirtualKey.Enter)
                {
                    e.Handled = true;
                    if (box == NVolts) NAmps.Focus(FocusState.Keyboard);
                    else if (NApply.IsEnabled) NApply.Focus(FocusState.Keyboard);
                }
            };
        }
        NSpan.SelectionChanged += (_, _) =>
        {
            if (NSpan.SelectedIndex < 0) return;
            _nPreset = NSpan.SelectedIndex;
            _nFollowPoints = null;
            NFollowClick(this, new());
        };
        NSeek.ValueChanged += (_, _) =>
        {
            if (!_nBinding && _nFrame is { Count: > 0 }) NMoveMarker(_nActive, (int)Math.Round(NSeek.Value));
        };
        NBuildTable();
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
        try
        {
            int delay = NDelayMs ?? _nSavedDelay;
            LocalFiles.Save(NPreferences, new NOptions(NHost.Text.Trim(), NFolder.Text, NBus.SelectedIndex, NPeriod.SelectedIndex, NDuration.SelectedIndex, delay));
            _nSavedDelay = delay;
        }
        catch (Exception ex) { Notify("保存电源采集配置失败。" + ex.Message); }
    }

    private int? NDelayMs => int.TryParse(NDelay.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int ms)
        && ms is >= 1 and <= ElogSettings.MaxDelayMs ? ms : null;

    private void NModeClick(object sender, RoutedEventArgs e) => NView(NLive.Visibility != Visibility.Visible);

    private void NView(bool live, bool loading = false)
    {
        if (!loading && (_nStop != null || _nBusy || _projectBusy || _powerJob != null)) return;
        if (!live && _power == null) return;
        if (live && NLive.Visibility == Visibility.Collapsed) _nFileFooter = PowerFooter.Text;
        NMode.Visibility = ShowFlash(_power != null);
        NModeLabel.Text = live ? "返回 DLOG" : "实时采集";
        NModeIcon.Glyph = live ? "\uE72B" : "\uE945";
        NLive.Visibility = NToolbar.Visibility = ShowFlash(live);
        PowerFileBar.Visibility = ShowFlash(!live);
        PowerBody.Visibility = ShowFlash(!live);
        if (live)
        {
            NDraw();
            // A file drop or project may open the page and start loading a DLOG in the same turn.
            if (NBus.SelectedIndex == 1) DispatcherQueue.TryEnqueue(() =>
            {
                if (PowerLayout.Visibility == Visibility.Visible && NLive.Visibility == Visibility.Visible &&
                    _powerJob == null && !_projectBusy && NBus.SelectedIndex == 1 && _nDevice == null && NUsb.Items.Count == 0)
                    NFind(this, new());
            });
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
        if (_nBusy || _closed || _exiting || _projectBusy || _powerJob != null) return;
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
        NResetPlot();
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
        NVolts.Text = N6705Output.FormatSetpoint(state.Voltage);
        NAmps.Text = N6705Output.FormatSetpoint(state.Limit);
    }

    private static void NFitSetpoint(TextBox box)
    {
        if (box.ActualWidth <= 0) return;
        var sample = new TextBlock { Text = box.Text, FontFamily = box.FontFamily, FontWeight = box.FontWeight, FontSize = 27 };
        sample.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        // Reserve the template padding, unit and caret. Longer edits still scroll horizontally.
        double available = box.ActualWidth - 39;
        box.FontSize = Math.Clamp(Math.Floor(27 * available / Math.Max(1, sample.DesiredSize.Width)), 14, 27);
        ToolTipService.SetToolTip(box, box.Text.Length == 0 ? null : $"{box.Text} {box.Tag}");
    }

    private void NControls()
    {
        bool connected = _nDevice != null, running = _nStop != null;
        PowerOpen.IsEnabled = NMode.IsEnabled = !running && !_nBusy && !_projectBusy && _powerJob == null;
        NMode.Visibility = ShowFlash(_power != null && !running);
        PowerProject.IsEnabled = !running && !_nBusy;
        NBus.IsEnabled = NUsb.IsEnabled = NHost.IsEnabled = NScan.IsEnabled = !connected && !_nBusy;
        NUsbDownload.Visibility = ShowFlash(NBus.SelectedIndex == 1 && !connected);
        NChannel.IsEnabled = connected && !running && !_nBusy;
        NDisconnected.Visibility = NAddress.Visibility = ShowFlash(!connected);
        NConnected.Visibility = ShowFlash(connected);
        NIdentity.Text = _nDevice?.Model ?? "";
        NModuleName.Text = _nModule?.ToString() ?? "";
        ToolTipService.SetToolTip(NConnected, _nDevice is { } device
            ? $"{device.Model} · {device.Serial}\n{(NBus.SelectedIndex == 1 ? NUsb.SelectedItem : NHost.Text)}" : null);
        Grid.SetColumn(NConnect, connected ? 1 : 0);
        Grid.SetColumnSpan(NConnect, connected ? 1 : 2);
        NConnect.Content = connected ? "断开连接" : "连接仪器";
        SetConnectionStyle(NConnect, connected);
        NConnect.IsEnabled = !running && !_nBusy;
        NPeriod.IsEnabled = NDuration.IsEnabled = NChooseFolder.IsEnabled = !running && !_nBusy;
        NQuantity.IsEnabled = connected && NPeriod.IsEnabled;
        NRange.IsEnabled = false;
        NRangeChanged();
        NRead.IsEnabled = connected && !_nBusy && !_nArmed;
        bool on = _nOutput?.Enabled == true;
        NOn.Text = _nOutput is null ? "—" : on ? "输出已开" : _nArmed ? "等待上电" : "输出已关";
        NEnableLabel.Text = on ? "关闭输出" : "开启输出";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(NEnable, NEnableLabel.Text);
        if (on) SetConnectionStyle(NEnable, true);
        else NEnable.Style = (Style)NSide.Resources["NOpenStyle"];
        NVolts.IsEnabled = NAmps.IsEnabled = !_nBusy && !_nArmed && _nOutput is { Enabled: false, Editable: true };
        NDelay.IsEnabled = !running && !_nBusy && _nOutput is not { Enabled: true };
        NRun.Content = running ? "停止采集" : "开始采集";
        SetConnectionStyle(NRun, running);
        NRun.IsEnabled = running ? !_nStop!.IsCancellationRequested :
            !_nBusy && _nDevice?.LoggerAvailable == true && _nModule != null && NRange.SelectedIndex >= 0 && NQuantity.SelectedIndex >= 0;
        NOutputButtons();
        NReview.IsEnabled = !running && !_nBusy && _nRecord?.Path != null;
        NReview.Visibility = ShowFlash(_nRecord?.Path != null && !running);
        ToolTipService.SetToolTip(NReview, _nRecord?.Path ?? "");
        ToolTipService.SetToolTip(NFolder, NFolder.Text);
    }

    private static double NInput(TextBox box) => double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var n)
        || double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? n : double.NaN;

    private void NOutputButtons()
    {
        double volts = NInput(NVolts), amps = NInput(NAmps);
        bool validSetpoints = N6705Output.ValidSetpoints(volts, amps);
        bool changed = _nOutput is { Editable: true } state && (volts != state.Voltage || amps != state.Limit);
        bool invalid = _nOutput is { Editable: true, Enabled: false } && !validSetpoints;
        NApply.IsEnabled = NVolts.IsEnabled && validSetpoints;
        NEnable.IsEnabled = !_nBusy && !_nArmed && _nModule?.CanSource == true && _nOutput is { } o &&
            (o.Enabled || o.Editable && validSetpoints && !changed &&
            (_nStop == null || !_nStop.IsCancellationRequested && _nRecord?.History.Count > 0));
        NReadbackRow.Visibility = ShowFlash(_nOutput is { Editable: true });
        NEditState.Text = invalid ? "请检查" : changed ? "待应用" : "已应用";
        NEditState.Style = changed || invalid ? (Style)NSide.Resources["NPending"] : (Style)Root.Resources["Caption"];
        NReadback.Text = _nOutput is { Voltage: double v, Limit: double a }
            ? (changed ? "当前  " : "") + $"{v:G} V  ·  {Engineering(a, "A")}" : "";
        int max = NSettings() is { } s ? s.DelayLimitMs(s.Period) : ElogSettings.MaxDelayMs;
        bool valid = NDelayMs is int ms && ms <= max;
        NStartOutput.IsEnabled = valid && _nStop == null && NRun.IsEnabled && NEnable.IsEnabled && _nOutput?.Enabled == false;
        NSourceHint.Text = _nOutput?.Enabled == true ? "停止采集或断开连接都不会关断输出。" :
            _nArmed ? "正在采集，停止采集可取消上电。" :
            invalid ? "电压须为非负数，正向限流须大于零。" :
            _nStop != null ? "采集期间可单独确认开启输出。" :
            !valid ? $"上电延时请填 1 至 {max} 之间的整数（ms）。" :
            _nDevice == null ? "连接后读取仪器设定。" :
            _nOutput is not { Editable: true } ? "仅测量。电源模块请在仪器上选择电压优先模式。" :
            "";
        NSourceHint.Visibility = ShowFlash(NSourceHint.Text.Length > 0);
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
        NMessage.Text = $"{m} · 已回读仪器设定。";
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

    private ContentDialog NOutputDialog(N6705 d, N6705Module m, N6705Output o, int? delayMs)
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        Border Card(string name, double? value, string unit, uint color)
        {
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(new TextBlock { Text = name, FontSize = 13 });
            stack.Children.Add(new Viewbox
            {
                Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = $"{value:G12} {unit}", FontSize = 30, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(ColorOf(color)) }
            });
            return new Border
            {
                CornerRadius = new CornerRadius(9), Padding = new Thickness(14, 10, 14, 12), Child = stack,
                BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(ColorOf(color, 65)),
                Background = new SolidColorBrush(ColorOf(color, dark ? (byte)32 : (byte)17))
            };
        }
        var cards = new Grid { ColumnSpacing = 10 };
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.Children.Add(Card("设定电压", o.Voltage, "V", dark ? 0x85C3FFu : 0x125DC1u));
        var limit = Card("正向限流", o.Limit, "A", dark ? 0x66E5C6u : 0x00735Cu);
        Grid.SetColumn(limit, 1);
        cards.Children.Add(limit);
        var body = new StackPanel { Spacing = 12, Width = 386 };
        body.Children.Add(new TextBlock { Text = $"{d.Model} · {d.Serial} · {m.Model}", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(cards);
        if (delayMs != null) body.Children.Add(new TextBlock
        {
            Text = $"先启动采集，保存至少 {delayMs} ms 有效数据后自动开启输出。等待期间可停止采集来取消上电。", TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        body.Children.Add(new TextBlock { Text = "请确认接线、极性、保护设置和负载额定值。停止采集不会关闭输出。", TextWrapping = TextWrapping.Wrap });
        var dialog = Dialog(delayMs != null ? $"CH{m.Channel} 延时上电？" : $"开启 CH{m.Channel} 输出？",
            body, delayMs != null ? "确认采集并上电" : "确认开启", NLive);
        dialog.DefaultButton = ContentDialogButton.Close;
        return dialog;
    }

    private async void NEnableClick(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        if (_nArmed || _nDevice is not { } d || _nModule is not { } m || _nOutput is not { } o) return;
        var current = _nStop;
        bool capture = ReferenceEquals(sender, NStartOutput);
        if (!o.Enabled)
        {
            int? delay = capture ? NDelayMs ?? throw new ArgumentException("请检查上电延时。") : null;
            if (await NOutputDialog(d, m, o, delay).ShowAsync() != ContentDialogResult.Primary ||
                _closed || _exiting || d != _nDevice || m != _nModule || o != _nOutput) return;
            if (current != _nStop || current?.IsCancellationRequested == true)
                throw new InvalidOperationException("采集已结束，未开启输出。");
            if (capture) { NStart(o, delay); return; }
        }
        if (capture) return;
        var token = !o.Enabled && current != null ? current.Token : default;
        await NChange(d, m, () => d.Switch(m, !o.Enabled, o, token));
        NMessage.Text = $"{m} · 输出已{(o.Enabled ? "关" : "开")}。";
    });

    private async void NFolderClick(object sender, RoutedEventArgs e) => await NWork(async () =>
    {
        if (await DataFolderPath() is { } path) { NFolder.Text = path; NSave(); }
    });

    private async void NReviewClick(object sender, RoutedEventArgs e)
    {
        if (_nRecord?.Path is not { } path || _nStop != null || _nBusy) return;
        await LoadPowerAsync(path);
        if (!_closed && _powerPath == path && _power is { } log && log.Count == _nFrame?.Count && _nMarkers != default)
            ChangePowerMarkers(_nMarkers);
    }

    private void NRunClick(object sender, RoutedEventArgs e)
    {
        if (_nStop != null) { _nStop.Cancel(); NRun.IsEnabled = false; return; }
        if (!_nBusy) NStart(null);
    }

    private void NStart(N6705Output? confirmed, int? delayMs = null)
    {
        if (_nStop != null || _nDevice is not { } device || _closed || _exiting || _projectBusy || _powerJob != null ||
            NSettings() is not { } settings) return;
        if (confirmed != null)
            settings = settings with { OutputDelayMs = delayMs ?? throw new ArgumentException("请确认上电延时。") };
        NSave();
        _nDrain = NRecordAsync(device, new N6705Record(settings), confirmed);
    }

    private ElogSettings? NSettings()
    {
        if (_nModule == null || NQuantity.SelectedIndex < 0 || NRange.SelectedIndex < 0 ||
            NPeriod.SelectedIndex < 0 || NDuration.SelectedIndex < 0) return null;
        return new(_nModule, _nQuantities[NQuantity.SelectedIndex], _nRanges[NRange.SelectedIndex],
            NIntervals[NPeriod.SelectedIndex], NSeconds[NDuration.SelectedIndex], NFolder.Text);
    }

    private void NStorageChanged()
    {
        bool running = _nStop != null;
        var frame = _nFrame;
        var plan = running ? frame?.Settings : NSettings();
        bool saved = frame is { Count: > 0 };
        string Size(long n) => RecordingPlan.Size(n);
        if (plan == null)
        {
            NStorage.Text = saved ? "已保存 " + Size(frame!.FileBytes) : "DLOG";
            NProjection.Text = "连接后显示 DLOG 文件大小预估。";
            return;
        }
        double dt = running && frame is { Period: > 0 } ? frame.Period : plan.Period;
        long total = running && saved ? frame!.ExpectedBytes : N6705Record.EstimateBytes(plan);
        NStorage.Text = saved ? (running ? "已写入 " : "已保存 ") + Size(frame!.FileBytes) :
            plan.Seconds > 0 ? "预计 " + Size(total) : "连续记录";
        if (!saved && plan.Seconds > 0)
        {
            NProjection.Text = $"DLOG  ·  {plan.SampleLimit(dt):N0} 点  ·  每点 {plan.BytesPerSample} 字节";
            return;
        }
        string prefix = saved && !running ? "下次" : "";
        NProjection.Text = plan.Seconds > 0
            ? $"{prefix}预计 {Size(total)}  ·  {plan.Seconds} 秒"
            : $"{prefix}约 {Size((long)Math.Round(60 * plan.BytesPerSample / dt))}/分钟  ·  上限 {Size(total)}";
    }

    private async Task NRecordAsync(N6705 device, N6705Record record, N6705Output? confirmed)
    {
        using var stop = _nStop = new();
        _nRecord = record;
        NResetPlot();
        _nArmed = confirmed != null;
        NMessage.Text = _nArmed ? "正在启动 ELOG，等待基线…" : "正在启动 ELOG…";
        NInfo.Visibility = Visibility.Collapsed;
        NControls();
        NDraw();
        _nRefresh.Start();
        N6705Output? enabled = null;
        try
        {
            if (confirmed == null) await Task.Run(() => device.Capture(record, stop.Token));
            else
            {
                var queue = DispatcherQueue;
                await Task.Run(() => device.CaptureWithOutput(record, confirmed, state =>
                {
                    enabled = state;
                    queue.TryEnqueue(() =>
                    {
                        if (_closed || device != _nDevice || _nStop != stop) return;
                        _nArmed = false;
                        NSetOutput(state);
                        NControls();
                        NMessage.Text = "已保存上电前基线，输出已开启。";
                    });
                }, stop.Token));
                if (_nArmed && enabled != null && !_closed && device == _nDevice) NSetOutput(enabled);
            }
            NMessage.Text = confirmed != null && enabled == null ? "采集已停止，未执行上电。" :
                record.Path == null ? "停止时还没有完整的采样点。" :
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
            else if (_nArmed && _nDevice == device && !_closed)
            {
                try { NSetOutput(await Task.Run(() => device.Output(record.Settings.Module))); }
                catch { NDrop(); }
                NMessage.Text = "采集或上电未完成，请核对仪器输出状态。";
            }
            NInfo.Text = ex.Message + (record.Path != null ? " 已保留收到的数据。" : "");
            NInfo.Visibility = Visibility.Visible;
            Notify("N6705 · " + NInfo.Text);
        }
        finally
        {
            _nRefresh.Stop();
            _nArmed = false;
            _nStop = null;
            if (confirmed != null && _nFollowing)
            {
                // Keep the start-up transient in view unless the operator has navigated elsewhere.
                _nFollowing = false;
                _nAll = true;
            }
            if (!_closed && !_exiting) { NControls(); NDraw(); }
        }
    }
}
