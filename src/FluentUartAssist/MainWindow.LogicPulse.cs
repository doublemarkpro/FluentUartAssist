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
    private readonly DispatcherTimer _pulseDelay = new() { Interval = TimeSpan.FromMilliseconds(230) };
    private Point _pulsePoint;
    private string? _fixedPulse;

    private void InitPulse()
    {
        LogicPlot.PointerExited += (_, _) => HidePulse();
        LogicPlot.Unloaded += (_, _) => HidePulse();
        PulseEnabled.Toggled += (_, _) => HidePulse();
        _pulseDelay.Tick += (_, _) =>
        {
            _pulseDelay.Stop();
            if (_closed || _capture == null || AnalysisBusy || _dragLogic != LogicDrag.None ||
                LogicLayout.Visibility != Visibility.Visible || PulseOverlay.ActualWidth < 100) return;
            var rows = LogicRows();
            int index = rows.IndexAt(_pulsePoint.Y);
            if (index < 0) return;
            int pin = rows.Pins[index];
            var pulse = ReadPulse(pin, PulseSample(_pulsePoint.X));
            if (pulse == null) return;
            PulseHeading.Text = PulseLabel(pulse.Value);
            PulseBody.Text = pulse.Value.Describe(_capture.Rate);
            PulseCard.Visibility = Visibility.Visible;
            PulseCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = PulseCard.DesiredSize;
            if (size.Height > PulseOverlay.ActualHeight || size.Width > PulseOverlay.ActualWidth)
            {
                HidePulse();
                return;
            }
            double x = _pulsePoint.X + 16, y = _pulsePoint.Y - LogicScroll.VerticalOffset;
            if (x + size.Width > PulseOverlay.ActualWidth) x -= size.Width + 32;
            Canvas.SetLeft(PulseCard, Math.Max(0, x));
            Canvas.SetTop(PulseCard, Math.Clamp(y + 15 + size.Height <= PulseOverlay.ActualHeight ?
                y + 15 : y - size.Height - 15, 0, PulseOverlay.ActualHeight - size.Height));
        };
    }

    private void HidePulse()
    {
        _pulseDelay.Stop();
        PulseCard.Visibility = Visibility.Collapsed;
    }

    private void QueuePulse(Point point)
    {
        if (!PulseEnabled.IsOn || point.X < Axis || point.X > Axis + WaveWidth || _capture == null)
        {
            HidePulse();
            return;
        }
        if ((_pulseDelay.IsEnabled || PulseCard.Visibility == Visibility.Visible) && point == _pulsePoint) return;
        HidePulse();
        _pulsePoint = point;
        _pulseDelay.Start();
    }

    // Inspect the sample under the pointer without marker snapping.
    private long PulseSample(double x) => _left + (long)Math.Floor((_right - _left) * Math.Clamp((x - Axis) / WaveWidth, 0, 1));
    private LogicPulse? ReadPulse(int pin, long sample) => _capture is { } cap
        ? LogicPulse.At(cap.Channel(pin), sample, StyleOf(pin).Flip) : null;

    private string PulseLabel(LogicPulse pulse) =>
        $"CH{pulse.Pin}{(StyleOf(pulse.Pin).Flip ? " 反相显示" : "")}  ·  {(pulse.High ? "高" : "低")}脉宽 {LogicPulse.Duration(pulse.Width, _capture!.Rate)}";

    private void PinPulse(int pin, long sample)
    {
        if (_capture is not { } cap) return;
        if (ReadPulse(pin, sample) is not { } pulse)
        {
            Notify("此处没有完整脉冲，请选择两个跳变之间的信号。", InfoBarSeverity.Informational);
            return;
        }
        _fixedPulse = $"{PulseLabel(pulse)}\n{pulse.Describe(cap.Rate)}\n起点 {cap.Ms(pulse.Start):0.#########} ms  ·  宽 {pulse.Width:N0} 点";
        PulseInfo.Text = _fixedPulse;
        PulseCommands.Visibility = Visibility.Visible;
        LogicMeasure.IsChecked = true;
        ToggleLogicPane(LogicMeasure, new());
    }

    private void UnpinPulse(object sender, RoutedEventArgs args)
    {
        _fixedPulse = null;
        PulseInfo.Text = "指向完整脉冲，右键单击固定读数。右拖仍可放大。";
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
