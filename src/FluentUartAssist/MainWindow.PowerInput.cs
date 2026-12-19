using System.Globalization;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private enum PowerDrag { None, Marker1, Marker2, Pan, Box, Overview }
    private PowerDrag _powerDrag;
    private uint _powerPointer;
    private double _pressPowerX, _markerOffset;
    private int _pressPowerFirst, _pressPowerLast, _pressPowerIndex;
    private bool _powerRight, _powerMoved;

    private void PowerView(double center, double span)
    {
        if (_power == null) return;
        int last = _power.Count - 1;
        int width = (int)Math.Clamp(Math.Round(span), Math.Min(1, last), last);
        _powerFirst = (int)Math.Clamp(Math.Round(center - width / 2d), 0, last - width);
        _powerLast = _powerFirst + width;
        ViewFromPower();
        QueuePowerDraw();
    }

    private void PowerZoom(double ratio, double fraction = .5)
    {
        if (_power == null) return;
        int span = _powerLast - _powerFirst;
        double width = Math.Clamp(span * ratio, Math.Min(1, _power.Count - 1), _power.Count - 1);
        PowerView(_powerFirst + span * fraction + width * (.5 - fraction), width);
    }

    private void PowerZoomIn(object sender, RoutedEventArgs e) => PowerZoom(.5);
    private void PowerZoomOut(object sender, RoutedEventArgs e) => PowerZoom(2);
    private void PowerFit(object sender, RoutedEventArgs e) { _powerY = 1; QueuePowerDraw(); }
    private void PowerReset(object sender, RoutedEventArgs e)
    {
        if (_power == null) return;
        _powerY = 1;
        PowerView(0, _power.Count - 1);
    }

    private void PowerSelection(object sender, RoutedEventArgs e)
    {
        if (!HasMarkers) return;
        var (a, b) = PowerScope;
        _powerY = 1;
        PowerView((a + b) / 2.0, b - a);
    }

    private void ClearPowerMarkers(object sender, RoutedEventArgs e)
    {
        _m1 = _m2 = null;
        MarkersFromPower();
        PowerM1.Text = PowerM2.Text = "";
        QueuePowerDraw(false);
    }

    private void SetPowerMarkers(object sender, RoutedEventArgs args)
    {
        if (_power is not { } log) return;
        int Index(TextBox field) => double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double time)
            && time >= 0 && time <= log.Duration ? log.Nearest(time) : -1;
        int a = Index(PowerM1), b = Index(PowerM2);
        if (a < 0 || b < 0) { Notify($"M1、M2 请输入 0 至 {log.Duration:G10} 秒之间的时间。"); return; }
        Notice.IsOpen = false;
        _m1 = a; _m2 = b;
        FollowPowerCursor(a);
        MarkersFromPower();
        PowerM1.Text = (a * log.Interval).ToString("G13");
        PowerM2.Text = (b * log.Interval).ToString("G13");
        if (Math.Min(a, b) < _powerFirst || Math.Max(a, b) > _powerLast)
            PowerView((a + b) / 2.0, Math.Max(_powerLast - _powerFirst, Math.Abs(a - b) * 1.1));
        else QueuePowerDraw(false);
    }

    private int IndexAt(double x) => _powerFirst + (int)Math.Round((_powerLast - _powerFirst) *
        Math.Clamp((x - _plotStart) / Math.Max(1, _plotWidth), 0, 1));

    private void BindPowerPointers()
    {
        PowerCursors.DoubleTapped += PowerReset;
        PowerCursors.PointerExited += (_, _) => QueuePowerDraw(false);
        PowerCursors.PointerWheelChanged += (_, e) =>
        {
            if (_power == null || _plotWidth <= 0) return;
            var p = e.GetCurrentPoint(PowerCursors);
            double ratio = p.Properties.MouseWheelDelta > 0 ? .68 : 1 / .68;
            if ((e.KeyModifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)) != 0)
            {
                _powerY = Math.Clamp(_powerY * ratio, .001, 1000);
                QueuePowerDraw();
            }
            else PowerZoom(ratio, Math.Clamp((p.Position.X - _plotStart) / _plotWidth, 0, 1));
            e.Handled = true;
        };
        foreach (var canvas in new[] { PowerCursors, PowerOverview })
        {
            canvas.PointerPressed += StartPowerDrag;
            canvas.PointerMoved += MovePowerDrag;
            canvas.PointerReleased += EndPowerDrag;
            canvas.PointerCaptureLost += (_, _) => _powerDrag = PowerDrag.None;
        }
    }

    private void StartPowerDrag(object sender, PointerRoutedEventArgs e)
    {
        if (_power == null || _powerDrag != PowerDrag.None || _plotWidth <= 0) return;
        var canvas = (Canvas)sender;
        var point = e.GetCurrentPoint(canvas);
        _powerRight = point.Properties.IsRightButtonPressed;
        if (!_powerRight && !point.Properties.IsLeftButtonPressed) return;
        if (!canvas.CapturePointer(e.Pointer)) return;
        PowerOpen.Focus(FocusState.Programmatic);
        _powerPointer = e.Pointer.PointerId;
        _pressPowerX = point.Position.X;
        _pressPowerFirst = _powerFirst; _pressPowerLast = _powerLast;
        _pressPowerIndex = IndexAt(_pressPowerX);
        _powerMoved = false;
        if (canvas == PowerOverview)
        {
            _powerDrag = PowerDrag.Overview;
            MovePowerDrag(sender, e);
        }
        else
        {
            bool labels = point.Position.Y < 25;
            double Distance(int? i, bool first) => i is int n && n >= _powerFirst && n <= _powerLast ?
                Math.Abs(_pressPowerX - (labels ? MarkerLabelX(n, first) + 14 : MarkerX(n))) : double.PositiveInfinity;
            double d1 = Distance(_m1, true), d2 = Distance(_m2, false);
            if (Math.Min(d1, d2) <= (labels ? 14 : 6))
            {
                _powerDrag = d1 < d2 || d1 == d2 && !_powerRight ? PowerDrag.Marker1 : PowerDrag.Marker2;
                _markerOffset = MarkerX(_powerDrag == PowerDrag.Marker1 ? _m1!.Value : _m2!.Value) - _pressPowerX;
            }
            else _powerDrag = !_powerRight && PowerMode.SelectedIndex == 1 ? PowerDrag.Box : PowerDrag.Pan;
        }
        e.Handled = true;
    }

    private void MovePowerDrag(object sender, PointerRoutedEventArgs e)
    {
        if (_power == null || _measuring == null || _plotWidth <= 0) return;
        double x = e.GetCurrentPoint((Canvas)sender).Position.X;
        if (_powerDrag == PowerDrag.None)
        {
            if (ReferenceEquals(sender, PowerCursors) && x >= _plotStart && x <= _plotStart + _plotWidth)
            {
                int i = IndexAt(x);
                PowerRange.Text = $"{i * _power.Interval:G9} s   ·   {Engineering(_measuring[i], _measuring.Unit)}";
            }
            return;
        }
        if (e.Pointer.PointerId != _powerPointer) return;
        double shift = x - _pressPowerX;
        if (Math.Abs(shift) > 3) _powerMoved = true;
        int span = _pressPowerLast - _pressPowerFirst;
        if (_powerDrag == PowerDrag.Overview)
            PowerView(x / Math.Max(1, PowerOverview.ActualWidth) * (_power.Count - 1), span);
        else if (_powerMoved)
        {
            if (_powerDrag == PowerDrag.Pan)
                PowerView(_pressPowerFirst + span * (.5 - shift / _plotWidth), span);
            else
            {
                int next = IndexAt(_powerDrag == PowerDrag.Box ? x : x + _markerOffset);
                if (_powerDrag == PowerDrag.Marker1) _m1 = next;
                if (_powerDrag == PowerDrag.Marker2) _m2 = next;
                if (_powerDrag == PowerDrag.Box) { _m1 = _pressPowerIndex; _m2 = next; }
                MarkersFromPower();
                FollowPowerCursor(next);
                QueuePowerDraw(false);
            }
        }
        e.Handled = true;
    }

    private void EndPowerDrag(object sender, PointerRoutedEventArgs e)
    {
        if (_powerDrag == PowerDrag.None || e.Pointer.PointerId != _powerPointer) return;
        if (!_powerMoved && _powerDrag != PowerDrag.Overview)
        {
            if (PowerMode.SelectedIndex == 0)
            {
                if (_powerRight) _m2 = _pressPowerIndex; else _m1 = _pressPowerIndex;
            }
            else if (!_powerRight) _m1 = _m2 = null;
            MarkersFromPower();
            if (PowerMode.SelectedIndex == 0) FollowPowerCursor(_pressPowerIndex);
            QueuePowerDraw(false);
        }
        _powerDrag = PowerDrag.None;
        ((Canvas)sender).ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }
}
