using System.Globalization;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void ToggleJointLink(object sender, RoutedEventArgs args)
    {
        if (Linked)
        {
            JointLink.IsChecked = false;
            AlignJoint(sender, args);
        }
        else { UpdateInstrumentCursor(); DrawJoint(); }
    }

    private async void AlignJoint(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy || _benchRecording || _changingReplay) { Notify("请等待载入完成，并先停止联合记录。"); return; }
        var replay = _replay;
        var cap = ReplayCapture;
        var power = _power;
        var serial = InputBox("串口参考 (ms)", _alignment.SerialMs, 24);
        var net = InputBox("网络参考 (ms)", _alignment.NetworkMs, 24);
        var logic = InputBox("逻辑参考 (ms)", _alignment.LogicMs, 24);
        var meter = InputBox("电源参考 (s)", _alignment.PowerSeconds, 24);
        bool hasSerial = serial.IsEnabled = replay.Events.Any(e => e.Source == BenchSource.Serial);
        bool hasNetwork = net.IsEnabled = replay.Events.Any(e => e.Source == BenchSource.Network);
        logic.IsEnabled = cap != null;
        meter.IsEnabled = power != null;
        if (!hasSerial && !hasNetwork && cap == null && power == null)
        { Notify("请先载入记录或采集文件。", InfoBarSeverity.Informational); return; }
        var entry = (JointEvents.SelectedItem as ReplayRow)?.Point.Entry;
        string F(double value) => value.ToString("0.#########");
        var logPoint = new Button { Content = "取所选报文时间", IsEnabled = entry != null };
        logPoint.Click += (_, _) =>
        {
            if (entry == null) return;
            string value = F(replay.Elapsed(entry));
            if (hasSerial) serial.Text = value;
            if (hasNetwork) net.Text = value;
        };
        var measure = new Button { Content = "取仪器标记", IsEnabled = cap != null || power != null };
        measure.Click += (_, _) =>
        {
            if (cap != null) logic.Text = F(cap.Ms(_timeMarks.Items.Length > 0 ? _timeMarks.Sample(_timeMarks.Items[^1].Id) : _a));
            if (power != null) meter.Text = F((_m1 ?? 0) * power.Interval);
        };
        var zero = new Button { Content = "起点归零" };
        zero.Click += (_, _) => serial.Text = net.Text = logic.Text = meter.Text = "0";
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var options = new StackPanel { Spacing = 10, Children =
        {
            new TextBlock { Text = "将同一事件在各路的时间设为 0。串口与网络共用首条日志的起点，两个值相同可保留电脑记录的时差。",
                TextWrapping = TextWrapping.Wrap, FontSize = 13 },
            FormLine(serial, net), FormLine(logic, meter),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { logPoint, measure, zero } },
            new TextBlock { Text = $"日志 0 – {F(replay.Duration)} ms\n逻辑 0 – {F(cap?.Ms(cap.Count) ?? 0)} ms，取末个标记或选区起点\n电源 0 – {F(power == null ? 0 : (power.Count - 1) * power.Interval)} s，取 M1",
                FontSize = 12, TextWrapping = TextWrapping.Wrap }, message
        } };
        var dialog = Dialog("同步参考点", options, "应用并定位");
        BenchAlignment? chosen = null;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            double Read(TextBox box, double max) => !box.IsEnabled ? 0 :
                double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double n) && n >= 0 && n <= max + 1e-9 ?
                    Math.Min(n, max) : throw new ArgumentException(box.Header + " 超出范围。");
            try
            {
                chosen = new(Read(serial, replay.Duration), Read(net, replay.Duration), Read(logic, cap?.Ms(cap.Count) ?? 0),
                    Read(meter, power == null ? 0 : (power.Count - 1) * power.Interval));
                chosen.Validate();
            }
            catch (Exception ex) { message.Text = ex.Message; e.Cancel = true; }
        };
        StopPlayback();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || chosen == null || cap != ReplayCapture ||
            power != _power || replay != _replay || AnalysisBusy || _benchRecording) return;
        _alignment = chosen;
        if (cap != null && power != null)
            SetTimeline(new(cap.Rate, cap.Count, power.Interval, power.Count, new(chosen.LogicMs, chosen.PowerSeconds)));
        JointLink.IsChecked = cap != null || power != null;
        _pointsAll = replay.Map(chosen);
        ResetJointRange();
        FilterReplay();
        MoveJoint(0);
        if (Linked) PushJointView();
    }

    private void PushJointView()
    {
        if (ReplayCapture is { } cap)
        {
            double start = Math.Max(0, _jointStart + _alignment.LogicMs);
            double end = Math.Min(cap.Ms(cap.Count), _jointEnd + _alignment.LogicMs);
            if (end > start)
                (_left, _right) = LogicViewport.Fit(cap.Count, (start + end) * cap.Rate / 2000, (end - start) * cap.Rate / 1000);
            ScheduleLogicDraw();
        }
        if (_power is { } power)
        {
            double start = _jointStart / 1000 + _alignment.PowerSeconds;
            double end = _jointEnd / 1000 + _alignment.PowerSeconds;
            if (start <= (power.Count - 1) * power.Interval && end >= 0)
            {
                _powerFirst = power.Nearest(start);
                _powerLast = power.Nearest(end);
                if (_powerFirst == _powerLast && power.Count > 1)
                {
                    if (_powerFirst != 0) _powerFirst--;
                    else _powerLast++;
                }
            }
            QueuePowerDraw();
        }
    }

    private void FollowLogicView()
    {
        if (Linked && ReplayCapture is { } cap && !_projectBusy)
            JointView(cap.Ms(_left) - _alignment.LogicMs, cap.Ms(_right - _left), false);
    }

    private void FollowPowerView()
    {
        if (Linked && _power is { } p && !_projectBusy)
            JointView((_powerFirst * p.Interval - _alignment.PowerSeconds) * 1000,
                Math.Max(1, _powerLast - _powerFirst) * p.Interval * 1000, false);
    }

    private void FollowLogicCursor(long sample)
    {
        if (!Linked || ReplayCapture is not { } cap || _projectBusy) return;
        StopPlayback();
        MoveJoint(cap.Ms(sample) - _alignment.LogicMs);
    }

    private void FollowPowerCursor(int? index)
    {
        if (!Linked || _power is not { } p || index == null || _projectBusy) return;
        StopPlayback();
        MoveJoint((index.Value * p.Interval - _alignment.PowerSeconds) * 1000);
    }

    // Keep the moving playhead separate from the user's measurement pairs.
    private Border? _logicHead;
    private void UpdateInstrumentCursor()
    {
        if (_logicHead != null && _logicHead.Parent == LogicPlot)
        {
            var sample = ReplayCapture == null ? null : _alignment.Sample(_cursorMs, ReplayCapture.Rate, ReplayCapture.Count);
            bool visible = Linked && sample.HasValue && sample >= _left && sample < _right;
            _logicHead.Visibility = ShowFlash(visible);
            if (visible) Canvas.SetLeft(_logicHead, LogicX(sample!.Value));
        }
        QueuePowerDraw(false);
    }
}
