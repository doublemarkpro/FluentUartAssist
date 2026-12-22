using System.Globalization;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private BenchTimeline? _timeline;
    private bool _updatingTrace;
    private string _logicPath = "", _powerPath = "";
    private string? _protocolPath;
    private bool AnalysisBusy => _sampleStop != null || _logicJob != null || _powerJob != null || _projectBusy;

    private async void ConfigureLink(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy) return;
        try
        {
            if (_capture == null)
            {
                OpenLogic(this, new());
                await PickLogic();
                if (_closed || _capture == null) return;
            }
            if (_power == null)
            {
                var file = await PickOpen(".dlog");
                if (file == null || _closed) return;
                OpenPower(this, new());
                await LoadPowerAsync(file);
                if (_closed || _power == null) return;
            }
            if (AnalysisBusy) return;
            var cap = _capture;
            var power = _power;
            if (cap == null || power == null) return;
            var prev = _timeline?.Reference;
            var logic = InputBox("逻辑分析仪 (ms)", prev?.LogicMs ?? cap.Ms(_a), 26);
            var meter = InputBox("N6705 (s)", prev?.PowerSeconds ?? ((_m1 ?? 0) * power.Interval), 26);
            var hint = new TextBlock { Text = "填写两份记录中同一事件的时间。可使用逻辑选区边界和电源游标对齐。",
                TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            Button Use(string title, TextBox input, double? value)
            {
                var button = new Button { Content = title, IsEnabled = value.HasValue, Padding = new Thickness(6, 4, 6, 4),
                    HorizontalAlignment = HorizontalAlignment.Stretch };
                button.Click += (_, _) => input.Text = value?.ToString("R") ?? "";
                return button;
            }
            var zero = new Button { Content = "两侧归零", HorizontalAlignment = HorizontalAlignment.Stretch };
            zero.Click += (_, _) => logic.Text = meter.Text = "0";
            var message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            var options = new StackPanel { Spacing = 10, Children = { hint,
                new TextBlock { Text = $"逻辑   {LogicFile.Text}  ·  0 – {cap.Ms(cap.Count):G10} ms\n电源   {_powerFile}  ·  0 – {(power.Count - 1) * power.Interval:G10} s",
                    FontSize = 12, TextWrapping = TextWrapping.Wrap },
                FormLine(logic, meter),
                FormLine(new StackPanel { Spacing = 5, Children = {
                    FormLine(Use("选区起点", logic, cap.Ms(_a)), Use("选区终点", logic, cap.Ms(_b))),
                    Use("报文起点", logic, SelectedLogic is { } f ? cap.Ms(f.Start) : null) } },
                    new StackPanel { Spacing = 5, Children = {
                    FormLine(Use("取 M1", meter, _m1 * power.Interval), Use("取 M2", meter, _m2 * power.Interval)), zero } }),
                message } };
            BenchTimeline? candidate = null;
            void Validate()
            {
                candidate = null;
                if (!double.TryParse(logic.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var ms) ||
                    !double.TryParse(meter.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var sec))
                { message.Text = "请输入有效的参考时间。"; return; }
                try
                {
                    candidate = new(cap.Rate, cap.Count, power.Interval, power.Count, new(ms, sec));
                    var overlap = candidate.PowerRange(0, cap.Count);
                    double offset = sec - ms / 1000;
                    message.Text = $"电源时间 = 逻辑时间 {(offset < 0 ? "−" : "+")} {Math.Abs(offset):G10} s（按秒换算）\n" +
                        (overlap is { } r ? $"重叠区间内有 {r.Last - r.First + 1:N0} 个电源采样点。" : "两份记录没有重叠的采样点。");
                    if (overlap == null) candidate = null;
                }
                catch (ArgumentException ex) { message.Text = ex.Message; }
            }
            logic.TextChanged += (_, _) => Validate();
            meter.TextChanged += (_, _) => Validate();
            Validate();
            var dialog = Dialog("同步参考点", new ScrollViewer { Content = options, MaxHeight = Math.Max(210, Root.ActualHeight - 230) }, "应用并联动");
            if (_timeline != null) dialog.SecondaryButtonText = "解除联动";
            dialog.PrimaryButtonClick += (_, e) => { Validate(); e.Cancel = candidate == null; };
            var result = await dialog.ShowAsync();
            if (_closed || cap != _capture || power != _power) return;
            if (result == ContentDialogResult.Secondary) { SetTimeline(null); return; }
            if (result != ContentDialogResult.Primary || candidate == null) return;
            OpenLogic(this, new());
            SetTimeline(candidate);
            JumpReference(this, new());
        }
        catch (Exception ex) { Notify("无法设置时间联动。" + ex.Message); }
    }

    private void Unlink(object sender, RoutedEventArgs args) => SetTimeline(null);

    private void SetTimeline(BenchTimeline? axis)
    {
        _timeline = axis;
        if (_jointReady && !_projectBusy)
        {
            JointLink.IsChecked = axis != null;
            if (axis != null)
            {
                _alignment = _alignment with { LogicMs = axis.Reference.LogicMs, PowerSeconds = axis.Reference.PowerSeconds };
                ResetJointRange();
            }
            DrawJoint();
        }
        LogicLink.Content = axis == null ? "联动" : "对时";
        PowerLink.Content = axis == null ? "联动" : "已联动";
        LinkedPanel.Visibility = axis == null ? Visibility.Collapsed : Visibility.Visible;
        if (axis == null)
        {
            LinkedExpand.IsChecked = false;
            LinkedChart.Children.Clear();
        }
        else
        {
            UpdateLinkedTrace();
            ToolTipService.SetToolTip(LinkedZero, $"逻辑 {axis.Reference.LogicMs:G10} ms ↔ 电源 {axis.Reference.PowerSeconds:G10} s");
            ViewToPower();
            MarkersToPower();
        }
        LayoutLinked();
        ScheduleLogicDraw();
        QueuePowerDraw();
    }

    private void UpdateLinkedTrace()
    {
        if (_timeline == null || _power == null) return;
        _updatingTrace = true;
        LinkedTrace.ItemsSource = _power.Traces.Select(t => $"槽 {t.Slot} · {t.Unit}" + (t.FixedVoltage != null ? " 估算" : "")).ToArray();
        LinkedTrace.SelectedIndex = PowerTarget.SelectedIndex;
        _updatingTrace = false;
        ScheduleLogicDraw();
    }

    private void ChooseLinkedTrace(object sender, SelectionChangedEventArgs args)
    {
        if (_updatingTrace || _timeline == null || LinkedTrace.SelectedIndex < 0) return;
        PowerTarget.SelectedIndex = LinkedTrace.SelectedIndex;
        ScheduleLogicDraw();
    }

    private void ExpandLinked(object sender, RoutedEventArgs args) =>
        SetWaveExpanded(((Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)sender).IsChecked == true);

    private void LayoutLinked()
    {
        double h = LogicBody.ActualHeight;
        bool linked = _timeline != null;
        bool expand = WaveExpand.IsChecked == true;
        LinkedExpand.IsChecked = expand;
        bool waveOnly = expand || _logic is not { Pending: false };
        LogicResults.Visibility = LogicDivider.Visibility = ShowFlash(!waveOnly);
        LogicMap.Visibility = linked && !waveOnly && h < 570 ? Visibility.Collapsed : Visibility.Visible;
        if (linked) LinkedPanel.Height = Math.Clamp(h * (expand ? .36 : .235), 106, expand ? 360 : 235);
        double available = Math.Max(1, h - LogicDivider.Height);
        double minimum = 150 + (linked ? LinkedPanel.Height : 0) + (_timeMarks.Items.Length > 0 ? 23 : 0)
            - (LogicMap.Visibility == Visibility.Visible ? 0 : 25);
        double split = _waveSplit ?? (linked ? 5d / 7 : .6);
        double maxTop = Math.Max(1, available - 124);
        double top = Math.Clamp(available * split, Math.Min(minimum, maxTop), maxTop);
        LogicBody.RowDefinitions[0].Height = waveOnly ? new GridLength(1, GridUnitType.Star) : new GridLength(top);
        LogicBody.RowDefinitions[2].Height = waveOnly ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        LogicColumns.Visibility = available - top < 160 ? Visibility.Collapsed : Visibility.Visible;
        ScheduleLogicDraw();
    }

    private void JumpReference(object sender, RoutedEventArgs args)
    {
        if (_timeline is not { } sync) return;
        double coverage = Math.Max(1, sync.Count - 1) * sync.Interval * sync.Rate;
        SetView(sync.LogicSample(sync.Reference.PowerSeconds), Math.Min(_right - _left, 1.2 * coverage));
    }

    private void ViewToPower()
    {
        FollowLogicView();
        if (_timeline is not { } axis) return;
        if (axis.PowerRange(_left, _right) is { } range)
            (_powerFirst, _powerLast) = range;
        else
        {
            // The detail page can still zoom out from the closest available sample.
            int near = _power!.Nearest(axis.PowerSeconds((_left + _right) / 2d));
            _powerFirst = Math.Max(0, near - 1);
            _powerLast = Math.Min(axis.Count - 1, near + 1);
        }
        if (_powerFirst == _powerLast && axis.Count > 1)
        {
            if (_powerLast < axis.Count - 1) _powerLast++;
            else _powerFirst--;
        }
        QueuePowerDraw();
    }

    private void MarkersToPower()
    {
        if (_timeline is not { } axis) return;
        _m1 = axis.Marker(_a);
        _m2 = axis.Marker(_b);
        QueuePowerDraw(false);
    }

    private void ViewFromPower()
    {
        FollowPowerView();
        if (_timeline?.LogicRange(_powerFirst, _powerLast) is not { } range) return;
        (_left, _right) = range;
        ScheduleLogicDraw();
    }

    private void MarkersFromPower()
    {
        if (_timeline is not { } axis) return;
        if (!HasMarkers)
        {
            _a = 0;
            _b = axis.Samples;
            ShowBounds(false);
            return;
        }
        long? first = _m1 is int a ? axis.Cursor(a) : null;
        long? last = _m2 is int b ? axis.Cursor(b) : null;
        _a = first ?? 0;
        _b = last ?? axis.Samples;
        if (_a > _b) (_a, _b) = (_b, _a);
        if (_a == _b)
        {
            _a = Math.Min(_a, axis.Samples - 1);
            _b = _a + 1;
        }
        ShowBounds(false);
    }
}
