using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private sealed record NDrag(uint Id, Point Start, ElogViewport View, int Marker, int Lane, ElogScale Scale, bool Right);
    private NDrag? _nDrag;
    private bool _nMoved;
    private double NWidth => Math.Max(1, NPlot.ActualWidth - NLeft - 8);
    private double NRow => Math.Max(1, (NPlot.ActualHeight - NTop - NBottom) / _nVisible.Count);
    private double NX(double x) => Math.Clamp((x - NLeft) / NWidth, 0, 1);
    private int NLane(double y) => _nVisible[Math.Clamp((int)((y - NTop) / NRow), 0, _nVisible.Count - 1)];

    private void NFollowClick(object sender, RoutedEventArgs args)
    {
        _nFollowing = !ReferenceEquals(sender, NFollow) || NFollow.IsChecked == true;
        _nAll = false;
        NDraw();
    }

    private void NMoveMarker(int which, int index)
    {
        if (_nFrame is not { Count: > 0 } frame) return;
        _nActive = which;
        _nAll = _nFollowing = false;
        index = Math.Clamp(index, 0, frame.Count - 1);
        _nMarkers = which == 1 ? _nMarkers with { M1 = index } : _nMarkers with { M2 = index };
        if (index < _nView.First || index > _nView.Last)
            _nView = _nView.Move(index - _nView.Span / 2, frame.Count);
        NDraw();
    }

    private void NMarkClick(object sender, RoutedEventArgs args)
    {
        bool first = ReferenceEquals(sender, NMark1);
        int? index = first ? _nMarkers.M1 : _nMarkers.M2;
        NMoveMarker(first ? 1 : 2, index ?? _nView.At(first ? .25 : .75));
    }

    private void NClearClick(object sender, RoutedEventArgs args)
    {
        _nMarkers = default;
        _nActive = 1;
        NDraw();
    }

    private void NZoom(double factor, double anchor)
    {
        if (_nFrame is not { Count: > 0 } frame) return;
        if (_nStop != null && (_nFollowing || _nAll))
        {
            if (_nAll && factor > 1) return;
            var view = _nView;
            if (factor > 1 && !_nAll)
                view = new(0, (_nFollowPoints ?? (int)Math.Ceiling(NSpans[_nPreset] / frame.Period)) - 1);
            _nFollowPoints = view.ZoomFollow(factor, frame.Settings.Capacity);
            _nFollowing = true;
            _nAll = false;
            double seconds = (_nFollowPoints.Value - 1) * frame.Period;
            NSpan.PlaceholderText = seconds < 1 ? $"{seconds * 1000:0.#} ms" : seconds < 60
                ? $"{seconds:0.##} s" : $"{seconds / 60:0.#} min";
            NSpan.SelectedIndex = -1;
        }
        else
        {
            _nFollowing = _nAll = false;
            _nView = _nView.Zoom(factor, anchor, frame.Count);
        }
        NDraw();
    }

    private void NZoomClick(object sender, RoutedEventArgs args)
    {
        if (_nFrame is not { Count: > 0 }) return;
        switch (((Button)sender).Tag as string)
        {
            case "all":
                _nFollowing = false;
                _nAll = true;
                NDraw();
                break;
            case "range" when _nMarkers is { M1: int a, M2: int b }:
                _nFollowing = _nAll = false;
                _nView = new(Math.Min(a, b), Math.Max(a, b));
                NDraw();
                break;
            case "in": NZoom(.5, .5); break;
            case "out": NZoom(2, .5); break;
        }
    }

    private void NPlotWheel(object sender, PointerRoutedEventArgs args)
    {
        if (_nFrame is not { Count: > 0 } || _nDrag != null) return;
        var point = args.GetCurrentPoint(NPlot);
        var pos = point.Position;
        double factor = point.Properties.MouseWheelDelta > 0 ? .7 : 1 / .7;
        if (pos.X < NLeft || (args.KeyModifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)) != 0)
        {
            int lane = NLane(pos.Y);
            double ratio = (pos.Y - NTop) / NRow - _nVisible.IndexOf(lane);
            _nManual[lane] = _nScale[lane].Zoom(factor, 1 - Math.Clamp(ratio, 0, 1));
            NDraw();
        }
        else NZoom(factor, NX(pos.X));
        args.Handled = true;
    }

    private int NHit(Point pos)
    {
        foreach (var (which, index, other) in new[] { (1, _nMarkers.M1, _nMarkers.M2), (2, _nMarkers.M2, _nMarkers.M1) })
        {
            if (index is not int at || at < _nView.First || at > _nView.Last) continue;
            double x = NMarkerX(at);
            if (pos.Y < NTop)
            {
                double label = PowerMarkers.LabelLeft(x, other is int p ? NMarkerX(p) : null, which == 1, NLeft, NLeft + NWidth);
                if (pos.X >= label && pos.X <= label + PowerMarkers.LabelWidth) return which;
            }
            else if (Math.Abs(pos.X - x) < 6) return which;
        }
        return 0;
    }

    private void NPlotPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_nFrame is not { Count: > 0 } || _nDrag != null) return;
        var p = args.GetCurrentPoint(NPlot);
        var pos = p.Position;
        bool right = p.Properties.IsRightButtonPressed;
        int marker = NHit(pos);
        int lane = NLane(pos.Y);
        if (!NPlot.CapturePointer(args.Pointer)) return;
        _nDrag = new(args.Pointer.PointerId, pos, _nView, marker, lane, _nScale[lane], right);
        _nMoved = false;
        if (pos.X >= NLeft) _nAll = _nFollowing = false;
        args.Handled = true;
    }

    private void NPlotMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_nFrame is not { Count: > 0 } frame || _nDrag is not { } drag || args.Pointer.PointerId != drag.Id) return;
        var pos = args.GetCurrentPoint(NPlot).Position;
        double dx = pos.X - drag.Start.X, dy = pos.Y - drag.Start.Y;
        if (!_nMoved && Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;
        _nMoved = true;
        if (drag.Start.X < NLeft)
            _nManual[drag.Lane] = drag.Scale.Shift(dy / NRow);
        else if (!drag.Right && drag.Marker != 0)
        {
            NMoveMarker(drag.Marker, drag.View.At(NX(pos.X)));
            return;
        }
        else _nView = drag.View.Move(drag.View.First - (int)Math.Round(dx / NWidth * drag.View.Span), frame.Count);
        NDraw();
    }

    private void NPlotReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_nDrag is not { } drag || drag.Id != args.Pointer.PointerId) return;
        _nDrag = null;
        NPlot.ReleasePointerCapture(args.Pointer);
        if (_nMoved || drag.Start.X < NLeft) return;
        if (drag.Right)
        {
            _nMarkers = _nMarkers.Remove(drag.Marker);
            _nActive = _nMarkers.M1 != null ? 1 : 2;
            NDraw();
        }
        else if (drag.Marker != 0)
            NMoveMarker(drag.Marker, (drag.Marker == 1 ? _nMarkers.M1 : _nMarkers.M2)!.Value);
        else
        {
            int index = _nView.At(NX(drag.Start.X));
            var next = _nMarkers.Place(index);
            NMoveMarker(next.M1 == index ? 1 : 2, index);
        }
    }

    private void NPlotLost(object sender, PointerRoutedEventArgs args)
    {
        if (_nDrag?.Id == args.Pointer.PointerId) _nDrag = null;
    }

    private async void NAxisClick(object sender, RoutedEventArgs args)
    {
        var record = _nRecord;
        if (record == null || _nFrame is not { Count: > 0 }) return;
        var panel = new StackPanel { Spacing = 12, Width = 350 };
        panel.Children.Add(new TextBlock
        {
            Text = "取消自动后可输入上下限。也可在图中按 Ctrl 滚动缩放纵轴，拖动左边刻度上下移动。", TextWrapping = TextWrapping.Wrap
        });
        var rows = new List<(int Lane, CheckBox Auto, TextBox Low, TextBox High, double Factor)>();
        foreach (int lane in _nVisible)
        {
            var scale = _nScale[lane];
            double bound = Math.Max(Math.Abs(scale.Low), Math.Abs(scale.High));
            (double factor, string prefix) = bound switch
            {
                < 1e-6 => (1e9, "n"), < 1e-3 => (1e6, "µ"), < 1 => (1e3, "m"), _ => (1, "")
            };
            string name = lane == 0 ? "电压" : lane == 1 ? "电流" : "估算功率";
            string unit = prefix + NUnits[lane];
            var auto = new CheckBox { Content = name + " · 自动", IsChecked = _nManual[lane] == null, MinWidth = 0, VerticalAlignment = VerticalAlignment.Bottom };
            var low = new TextBox { Header = $"下限 ({unit})", Text = (scale.Low * factor).ToString("G10") };
            var high = new TextBox { Header = $"上限 ({unit})", Text = (scale.High * factor).ToString("G10") };
            auto.Click += (_, _) => low.IsEnabled = high.IsEnabled = auto.IsChecked != true;
            low.IsEnabled = high.IsEnabled = auto.IsChecked != true;
            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(121) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(low, 1);
            Grid.SetColumn(high, 2);
            grid.Children.Add(auto);
            grid.Children.Add(low);
            grid.Children.Add(high);
            panel.Children.Add(grid);
            rows.Add((lane, auto, low, high, factor));
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        panel.Children.Add(error);
        var dialog = Dialog("纵轴范围", panel, "应用", NLive);
        dialog.SecondaryButtonText = "全部自动";
        var revised = (ElogScale?[])_nManual.Clone();
        dialog.PrimaryButtonClick += (_, e) =>
        {
            foreach (var (lane, auto, low, high, factor) in rows)
            {
                if (auto.IsChecked == true) { revised[lane] = null; continue; }
                double min = NInput(low) / factor, max = NInput(high) / factor;
                if (!double.IsFinite(min) || !double.IsFinite(max) || Math.Abs(min) > 1e12 || Math.Abs(max) > 1e12 || max <= min)
                {
                    error.Text = "请填写有效范围，上限需要大于下限。";
                    error.Visibility = Visibility.Visible;
                    e.Cancel = true;
                    return;
                }
                revised[lane] = new(min, max);
            }
        };
        var result = await dialog.ShowAsync();
        if (_closed || record != _nRecord || result == ContentDialogResult.None) return;
        if (result == ContentDialogResult.Secondary) Array.Clear(_nManual);
        else revised.CopyTo(_nManual, 0);
        NDraw();
    }
}
