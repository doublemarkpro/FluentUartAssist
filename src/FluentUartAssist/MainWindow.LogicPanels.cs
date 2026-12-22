using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private double _listShare = .6, _drawerWidth = 320;
    private int _resultsMode;
    private ToggleButton? _restorePane;
    private (int Pin, long Time)? _edgeTarget;

    private void InitLogicPanels()
    {
        TableGrip.DragDelta += (_, e) =>
        {
            _listShare = Math.Clamp(_listShare + e.HorizontalChange / Math.Max(1, LogicResults.ActualWidth - 8), .25, .8);
            ArrangeLogicPanels();
        };
        DrawerGrip.DragDelta += (_, e) =>
        {
            _drawerWidth = Math.Clamp(LogicDrawer.ActualWidth - e.HorizontalChange, 300, 500);
            SizeLogicToolbar();
        };
    }

    private void ArrangeLogicPanels()
    {
        double width = LogicBody.ActualWidth;
        WaveFit.Visibility = ShowFlash(width >= 535);
        WaveLeft.Visibility = WaveRight.Visibility = ShowFlash(width >= 460);
        bool both = width >= 550 && _resultsMode == 0;
        bool table = _resultsMode != 2;
        WaveTable.Visibility = ShowFlash(table);
        TableGrip.Visibility = ShowFlash(both);
        WaveDetail.Visibility = ShowFlash(both || !table);
        double available = Math.Max(550, width) - 8;
        double share = Math.Clamp(_listShare, 325 / available, 1 - 190 / available);
        LogicResults.ColumnDefinitions[0].Width = table ? new GridLength(share, GridUnitType.Star) : new GridLength(0);
        LogicResults.ColumnDefinitions[2].Width = !both && table ? new GridLength(0) : new GridLength(1 - share, GridUnitType.Star);
    }

    private void SetWaveExpanded(bool expand)
    {
        WaveExpand.IsChecked = expand;
        ((FontIcon)WaveExpand.Content).Glyph = expand ? "\uE73F" : "\uE740";
        if (expand)
        {
            _restorePane = new[] { LogicAcquire, LogicTrigger, LogicDecode, LogicMeasure }.FirstOrDefault(b => b.IsChecked == true);
            ToggleLogicPane(this, new());
        }
        else if (_restorePane is { } pane)
        {
            _restorePane = null;
            pane.IsChecked = true;
            ToggleLogicPane(pane, new());
        }
        LayoutLinked();
    }

    private MenuFlyoutItem WaveItem(string title, Action run, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = title, IsEnabled = enabled };
        var source = _capture;
        item.Click += (_, _) =>
        {
            if (!_closed && !AnalysisBusy && source == _capture) run();
        };
        return item;
    }

    private void WaveOptions(object sender, RoutedEventArgs args)
    {
        if (_capture is not { } cap) return;
        var menu = ButtonMenu.Create();
        void Show(int mode)
        {
            if (WaveExpand.IsChecked == true) SetWaveExpanded(false);
            _resultsMode = mode;
            ArrangeLogicPanels();
        }
        if (_logic is { Pending: false })
        {
            menu.Items.Add(WaveItem("报文与详情", () => Show(0), LogicBody.ActualWidth >= 550));
            menu.Items.Add(WaveItem("只看报文列表", () => Show(1)));
            menu.Items.Add(WaveItem("只看报文详情", () => Show(2)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        menu.Items.Add(WaveItem("仅显示有跳变的通道", () =>
        {
            _visiblePins.Clear();
            _visiblePins.UnionWith(cap.Channels.Where(HasTransitions).Select(c => c.Id));
            ScheduleLogicDraw();
        }, cap.Channels.Any(HasTransitions)));
        menu.Items.Add(WaveItem("显示全部通道", () =>
        {
            _visiblePins.UnionWith(cap.Channels.Select(c => c.Id));
            ScheduleLogicDraw();
        }));
        menu.Items.Add(WaveItem(PulseEnabled.IsOn ? "关闭悬停测量" : "开启悬停测量", () => PulseEnabled.IsOn = !PulseEnabled.IsOn));
        menu.Items.Add(WaveItem("适配高度", () => FitLogicHeight(this, new())));
        menu.Items.Add(WaveItem("恢复默认布局", () =>
        {
            _listShare = .6;
            _drawerWidth = 320;
            _waveSplit = null;
            Show(0);
            SizeLogicToolbar();
            LayoutLinked();
        }));
        menu.ShowAt((FrameworkElement)sender);
    }

    private void ShowChannelMenu(int pin, Point at)
    {
        if (_capture is not { } cap || _logic == null || AnalysisBusy) return;
        var ch = cap.Channel(pin);
        var menu = new MenuFlyout();
        long origin = _edgeTarget is { } edge && edge.Pin == pin && edge.Time >= _left && edge.Time <= _right
            ? edge.Time : (_left + _right) / 2;
        void Jump(string label, long? target)
        {
            menu.Items.Add(WaveItem(label, () =>
            {
                long time = target!.Value;
                _edgeTarget = (pin, time);
                SetView(time, Math.Min(_right - _left, Math.Max(64, cap.Count / 50)));
                FollowLogicCursor(time);
                Notify($"CH{pin}  ·  {cap.Ms(time):0.#########} ms  ·  采样点 {time:N0}", InfoBarSeverity.Informational);
            }, target.HasValue));
        }
        if (_series is { } series)
        {
            menu.Items.Add(WaveItem("首次跳变", () => JumpSeriesEdge(series, pin, 0, true), series.Active(pin)));
            menu.Items.Add(WaveItem("上一边沿", () => JumpSeriesEdge(series, pin, origin, false), series.Active(pin)));
            menu.Items.Add(WaveItem("下一边沿", () => JumpSeriesEdge(series, pin, origin, true), series.Active(pin)));
        }
        else
        {
            Jump($"首次跳变  ·  共 {ch.Edges.Length:N0} 次", ch.Edges.Length == 0 ? null : ch.Edges[0]);
            Jump("上一边沿", ch.AdjacentEdge(origin, false));
            Jump("下一边沿", ch.AdjacentEdge(origin, true));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var decoder = new MenuFlyoutSubItem { Text = $"解码 CH{pin}" };
        foreach (var (kind, name) in new[] { (LogicKind.Uart, "UART"), (LogicKind.Modbus, "Modbus RTU"),
            (LogicKind.Spi, "SPI · CLK"), (LogicKind.I2c, "I²C · SCL") })
        {
            decoder.Items.Add(WaveItem(name, () =>
            {
                var draft = LogicBus.Draft(kind, cap, _logic.Plan.Buses, ChannelName);
                // Swap pins so the selected clock never doubles as a data line.
                int Swap(int id) => id == pin ? draft.A : id;
                ConfigureLogic(draft with { A = pin, B = Swap(draft.B), C = Swap(draft.C), Select = Swap(draft.Select) }, new());
            }, cap.Channels.Length >= 2 || kind is LogicKind.Uart or LogicKind.Modbus));
        }
        menu.Items.Add(decoder);
        menu.Items.Add(WaveItem("名称、颜色和高度…", () => EditLogicChannel(pin)));
        menu.Items.Add(WaveItem(StyleOf(pin).Flip ? "恢复原始电平显示" : "仅反相显示 · 解码保持原始电平", () =>
        {
            _channelStyles[pin] = StyleOf(pin) with { Flip = !StyleOf(pin).Flip };
            ScheduleLogicDraw();
        }));
        menu.Items.Add(WaveItem("隐藏此通道", () => { _visiblePins.Remove(pin); ScheduleLogicDraw(); }, _visiblePins.Count > 1));
        menu.ShowAt(LogicPlot, at);
    }

    private void RunCurrentDecoder(object sender, RoutedEventArgs args) => DecodeRange(null);

    private async void DecodeRange(LogicViewport? selection)
    {
        if (_logic is not { } report) return;
        if (report.Plan.Buses.Length == 0)
        {
            LogicDecode.IsChecked = true;
            ToggleLogicPane(LogicDecode, new());
            return;
        }
        await LogicWork("解码", async token =>
        {
            var result = await DecodeWave(report, token, selection);
            token.ThrowIfCancellationRequested();
            SetLogicReport(result);
            if (result.Failure != null) Notify(result.EmptyReason!, InfoBarSeverity.Warning);
        });
    }
}
