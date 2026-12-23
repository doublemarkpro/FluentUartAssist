using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly MarkerHistory _markerHistory = new();
    private TimeMarkers? _beforeDrag;
    private readonly DispatcherTimer _pulseTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private Point _pulsePoint;
    private LogicPulse? _hoverPulse;
    private bool _deferredPulse;
    private CancellationTokenSource? _pulseRead;
    private string? _fixedPulse;
    private string PulseHint => PulseEnabled.IsOn
        ? "移到波形上自动测量，右键单击固定读数。右拖可放大。"
        : "已关闭悬停测量。仍可右键单击波形固定读数。";

    private void InitPulse()
    {
        PulseInfo.Text = PulseHint;
        LogicPlot.PointerExited += (_, _) => HidePulse();
        LogicPlot.Unloaded += (_, _) => HidePulse();
        PulseEnabled.Toggled += (_, _) =>
        {
            HidePulse();
            if (_fixedPulse == null) PulseInfo.Text = PulseHint;
        };
        _pulseTimer.Tick += (_, _) =>
        {
            _pulseTimer.Stop();
            ShowPulse(_pulsePoint);
        };
    }

    private void HidePulse()
    {
        _deferredPulse = false;
        _pulseTimer.Stop();
        _pulseRead?.Cancel();
        if (_hoverPulse != null && _fixedPulse == null) PulseInfo.Text = PulseHint;
        _hoverPulse = null;
        PulseCard.Visibility = PulseGuide.Visibility = Visibility.Collapsed;
    }

    private void QueuePulse(Point point)
    {
        if (!PulseEnabled.IsOn || point.X < Axis || point.X >= Axis + WaveWidth || _capture == null)
        {
            HidePulse();
            return;
        }
        // Coalesce pointer events without postponing the next refresh while the mouse moves.
        _pulsePoint = point;
        if (!_pulseTimer.IsEnabled) _pulseTimer.Start();
    }

    private async void ShowPulse(Point point)
    {
        if (_closed || _capture == null || AnalysisBusy || !PulseEnabled.IsOn ||
            _dragLogic != LogicDrag.None || LogicLayout.Visibility != Visibility.Visible ||
            PulseOverlay.ActualWidth < 100 || point.X < Axis || point.X >= Axis + WaveWidth)
        {
            HidePulse();
            return;
        }
        if (SeriesViewPending)
        {
            _deferredPulse = true;
            return;
        }
        var rows = LogicRows();
        int row = rows.IndexAt(point.Y);
        if (row < 0)
        {
            HidePulse();
            return;
        }
        int pin = rows.Pins[row];
        long sample = PulseSample(point.X);
        LogicPulse? value;
        _pulseRead?.Cancel();
        using var read = _pulseRead = new();
        try
        {
            value = await ReadPulse(pin, sample, read.Token);
            if (read.IsCancellationRequested || _closed || _capture == null || SeriesViewPending || _pulsePoint != point) return;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!read.IsCancellationRequested && !_closed)
            {
                HidePulse();
                if (_fixedPulse == null) PulseInfo.Text = "无法读取脉冲。" + ex.Message;
            }
            return;
        }
        finally { if (_pulseRead == read) _pulseRead = null; }
        if (value is not { } pulse)
        {
            HidePulse();
            return;
        }
        if (_hoverPulse != pulse)
        {
            _hoverPulse = pulse;
            PulseHeading.Text = PulseLabel(pulse);
            PulseBody.Text = pulse.Describe(_capture.Rate);
            if (_fixedPulse == null) PulseInfo.Text = PulseHeading.Text + "\n" + PulseBody.Text;
            PulseCard.Visibility = Visibility.Visible;
            PulseCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        // Clamp only the drawn guide. The readout uses the two actual edges, even beyond the viewport.
        double height = rows.Height(row);
        var (top, bottom) = SignalInsets(height);
        double center = rows.Top(row) - LogicScroll.VerticalOffset + (height + top - bottom) / 2;
        double start = Math.Max(Axis, LogicX(pulse.Start)), end = Math.Min(Axis + WaveWidth, LogicX(pulse.End));
        Canvas.SetTop(PulseGuide, Math.Clamp(center, 5, Math.Max(5, PulseOverlay.ActualHeight - 5)));
        PulseSpan.X1 = PulseFrom.X1 = PulseFrom.X2 = start;
        PulseSpan.X2 = PulseTo.X1 = PulseTo.X2 = end;
        PulseFrom.Visibility = ShowFlash(pulse.Start >= _left);
        PulseTo.Visibility = ShowFlash(pulse.End <= _right);
        PulseGuide.Visibility = Visibility.Visible;

        var size = PulseCard.DesiredSize;
        double room = PulseOverlay.ActualHeight - size.Height;
        if (room < 0 || size.Width > PulseOverlay.ActualWidth)
        {
            PulseCard.Visibility = Visibility.Collapsed;
            return;
        }
        double x = point.X + 16;
        if (x + size.Width > PulseOverlay.ActualWidth) x = point.X - size.Width - 16;
        double y = point.Y - LogicScroll.VerticalOffset;
        double below = Math.Max(y, center) + 12, above = Math.Min(y, center) - size.Height - 12;
        Canvas.SetLeft(PulseCard, Math.Max(0, x));
        Canvas.SetTop(PulseCard, Math.Clamp(below <= room ? below : above, 0, room));
    }

    // Inspect the sample under the pointer without marker snapping.
    private long PulseSample(double x) => _left + (long)Math.Floor((_right - _left) * Math.Clamp((x - Axis) / WaveWidth, 0, 1));
    private async ValueTask<LogicPulse?> ReadPulse(int pin, long sample, CancellationToken token)
    {
        bool flip = StyleOf(pin).Flip;
        if (_hoverPulse is { } last && last.Pin == pin && sample >= last.Start && sample < last.End) return last;
        if (VisibleDetail is { } cap)
        {
            var ch = cap.Channel(pin);
            var pulse = LogicPulse.At(ch, sample, flip);
            if (_series == null || _seriesPage?.Range == new LogicViewport(0, _series.Count) ||
                pulse is { } p && ch.Edges[^1] > p.End) return pulse;
        }
        if (_series is not { } series || !series.Active(pin)) return null;
        // A summary bin isn't a pulse. Find the real transitions, even if both are off screen.
        await Task.Delay(32, token);
        return await Task.Run(() => series.Pulse(pin, sample, flip, token), token);
    }

    private string PulseLabel(LogicPulse pulse) =>
        $"CH{pulse.Pin}{(StyleOf(pulse.Pin).Flip ? " 反相显示" : "")}  ·  {(pulse.High ? "高" : "低")}" +
        (pulse.Period.HasValue ? $"脉宽 {LogicPulse.Duration(pulse.Width, _capture!.Rate)}" : "电平");

    private async void PinPulse(int pin, long sample)
    {
        if (_capture is not { } cap) return;
        var view = CurrentView;
        LogicPulse? value;
        try { value = await ReadPulse(pin, sample, CancellationToken.None); }
        catch (Exception ex) { if (!_closed && _capture == cap) Notify("无法读取脉冲。" + ex.Message); return; }
        if (_closed || _capture != cap || view != CurrentView || AnalysisBusy) return;
        if (value is not { } pulse)
        {
            Notify("此处没有完整脉冲，请选择两个跳变之间的信号。", InfoBarSeverity.Informational);
            return;
        }
        _fixedPulse = $"{PulseLabel(pulse)}\n{pulse.Describe(cap.Rate)}\n起点 {cap.Ms(pulse.Start):0.#########} ms";
        PulseInfo.Text = _fixedPulse;
        PulseCommands.Visibility = Visibility.Visible;
        LogicMeasure.IsChecked = true;
        ToggleLogicPane(LogicMeasure, new());
    }

    private void UnpinPulse(object sender, RoutedEventArgs args)
    {
        _fixedPulse = null;
        PulseInfo.Text = PulseHint;
        PulseCommands.Visibility = Visibility.Collapsed;
    }

    private void CopyPulse(object sender, RoutedEventArgs args)
    {
        if (_fixedPulse != null) CopyValue(_fixedPulse);
    }

    private void ChangeMarkers(TimeMarkers value)
    {
        _markerHistory.Remember(_timeMarks, value);
        _timeMarks = value;
    }

    private void CancelMarkerDrag()
    {
        if (_beforeDrag != null) _timeMarks = _beforeDrag;
        _beforeDrag = null;
        _dragLogic = LogicDrag.None;
        _dragMark = 0;
        CancelLogicClick();
        UpdateLogicMeasure();
    }

    private void FinishMarkerDrag()
    {
        if (_beforeDrag == null) return;
        _markerHistory.Remember(_beforeDrag, _timeMarks);
        _beforeDrag = null;
        UndoMarks.IsEnabled = _markerHistory.CanUndo;
    }

    private void UndoLogicMarks(object sender, RoutedEventArgs args)
    {
        if (_dragLogic != LogicDrag.None || AnalysisBusy || !_markerHistory.CanUndo) return;
        _timeMarks = _markerHistory.Undo(_timeMarks);
        UpdateLogicMeasure();
    }

    private bool HandleMarkerUndo(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Z || !IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift) ||
            _capture == null || !_markerHistory.CanUndo || LogicLayout.Visibility != Visibility.Visible ||
            sender is not FrameworkElement root || root.XamlRoot != LogicLayout.XamlRoot ||
            FocusManager.GetFocusedElement(root.XamlRoot) is TextBox or RichEditBox or ComboBox ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Any(p => p.Child is not ToolTip)) return false;
        UndoLogicMarks(this, new());
        return true;
    }
}
