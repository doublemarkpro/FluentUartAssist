using FluentUartAssist.Core;
using FluentUartAssist.Drawings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private PcbPoint? _gerberHover;
    private (uint Id, PcbPoint Start, PcbPoint Origin, bool Right, bool SelectNet)? _gerberDrag;
    private bool _gerberMoved;

    private PcbPoint GerberPosition(PointerRoutedEventArgs args)
    {
        var p = args.GetCurrentPoint(GerberSurface).Position;
        return new(p.X, p.Y);
    }

    private PcbPoint GerberTarget(PcbPoint pos) => GerberSnap.IsChecked == true && GerberMeasure.IsChecked == true
        ? _tab.View.Snap(pos, _tab.Layers, 10) : _tab.View.Board(pos);

    private void GerberPress(object sender, PointerRoutedEventArgs args)
    {
        var buttons = args.GetCurrentPoint(GerberSurface).Properties;
        if (_tab.View.Scale <= 0 || _gerberDrag != null || !(buttons.IsLeftButtonPressed || buttons.IsRightButtonPressed)) return;
        if (!GerberSurface.CapturePointer(args.Pointer)) return;
        var modifier = _drawing?.IsBoard == false ? VirtualKeyModifiers.Menu : VirtualKeyModifiers.Control;
        var key = _drawing?.IsBoard == false ? VirtualKey.Menu : VirtualKey.Control;
        _gerberDrag = (args.Pointer.PointerId, GerberPosition(args), _tab.View.Origin, buttons.IsRightButtonPressed,
            buttons.IsLeftButtonPressed && (args.KeyModifiers.HasFlag(modifier) || IsDown(key)));
        _gerberMoved = false;
        args.Handled = true;
    }

    private void GerberMove(object sender, PointerRoutedEventArgs args)
    {
        if (_tab.View.Scale <= 0) return;
        var pos = GerberPosition(args);
        if (_gerberDrag is { } drag)
        {
            if (args.Pointer.PointerId != drag.Id) return;
            MoveDrawingPointer(pos, false);
            args.Handled = true;
            return;
        }
        var p = GerberTarget(pos);
        GerberXY.Text = $"X {p.X:F3}   Y {p.Y:F3} mm";
        if (GerberMeasure.IsChecked != true) return;
        _gerberHover = p;
        DrawGerberMeasurement();
    }

    private void GerberRelease(object sender, PointerRoutedEventArgs args)
    {
        if (_gerberDrag is not { } drag || args.Pointer.PointerId != drag.Id) return;
        MoveDrawingPointer(GerberPosition(args), true);
        args.Handled = true;
        GerberSurface.ReleasePointerCapture(args.Pointer);
    }

    private void MoveDrawingPointer(PcbPoint pos, bool release)
    {
        if (_gerberDrag is not { } drag) return;
        if (release) _gerberDrag = null;
        var delta = pos - drag.Start;
        if (delta.Length > 3) _gerberMoved = true;
        if (_gerberMoved)
        {
            PanDrawing(drag.Origin + delta);
            return;
        }
        if (!release) return;
        if (drag.Right) { ClearDrawingMarker(); return; }
        if (drag.SelectNet && _drawing is { } drawing)
        {
            var surface = ActiveSurface;
            var tolerance = drawing.IsBoard ? Math.Min(.25, 2 / _tab.View.Scale) : Math.Min(1.8, 4 / _tab.View.Scale);
            var net = drawing.NetAt(_tab.View.Board(pos), _tab.View.Back, surface == null ? _tab.Visible : null,
                tolerance, surface ?? SurfaceLayers.All, _tab.Pour, _tab.Outline);
            SetNet(net == _tab.Net ? null : net);
            return;
        }
        if (GerberMeasure.IsChecked != true) return;
        if (pos.X < 36 || pos.Y < 25) return;
        var p = GerberTarget(pos);
        if (_tab.A == null || _tab.B != null) { _tab.A = p; _tab.B = null; }
        else _tab.B = p;
        _gerberHover = null;
        DrawGerberMeasurement();
    }

    private void GerberLost(object sender, PointerRoutedEventArgs args) => _gerberDrag = null;
    private void GerberExit(object sender, PointerRoutedEventArgs args)
    {
        _gerberHover = null;
        GerberXY.Text = "";
        DrawGerberMeasurement();
    }

    private void GerberWheel(object sender, PointerRoutedEventArgs args)
    {
        var delta = args.GetCurrentPoint(GerberSurface).Properties.MouseWheelDelta;
        ZoomGerber(GerberPosition(args), Math.Pow(1.2, delta/120d));
        args.Handled = true;
    }
    private void GerberPlus(object sender, RoutedEventArgs args) => ZoomGerber(new(GerberSurface.ActualWidth/2, GerberSurface.ActualHeight/2), 1.25);
    private void GerberMinus(object sender, RoutedEventArgs args) => ZoomGerber(new(GerberSurface.ActualWidth/2, GerberSurface.ActualHeight/2), .8);
    private void ZoomGerber(PcbPoint p, double multiplier)
    {
        if (_tab.View.Scale <= 0 || _gerberDrag != null) return;
        double current = _tab.View.Scale/_tab.FitScale;
        _tab.View = _tab.View.Zoom(p, Math.Clamp(current*multiplier,.15,200)/current);
        _gerberHover = null;
        RenderGerber();
    }

    private void GerberClear(object sender, RightTappedRoutedEventArgs args)
    {
        // Mouse clicks are resolved at release, after the movement threshold is known.
        // Retain touch-and-hold without clearing a completed mouse pan a second time.
        args.Handled = true;
        if (args.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse && !_gerberMoved)
            ClearDrawingMarker();
    }

    private void ClearDrawingMarker()
    {
        if (_tab.Net != null || _tab.Link?.Unmatched != null) { SetNet(null); return; }
        if (_drawing != null) { ClearDrawingLocation(); return; }
        _tab.A = _tab.B = _gerberHover = null;
        DrawGerberMeasurement();
    }

    private void GerberMeasureChanged(object sender, RoutedEventArgs args)
    {
        _gerberHover = null;
        DrawGerberMeasurement();
    }

    private void DrawGerberMeasurement()
    {
        GerberOverlay.Children.Clear();
        bool active = GerberMeasure.IsChecked == true;
        GerberCopy.IsEnabled = active && _tab.B.HasValue;
        var ink = new SolidColorBrush(ColorOf(GerberLight ? 0x0069B9u : 0x48EDFFu));
        var contrast = new SolidColorBrush(ColorOf(GerberLight ? 0xFFFFFFu : 0x0C2132u));
        void Dot(PcbPoint p, double size)
        {
            foreach (bool outline in new[] { true, false })
            {
                double diameter = outline ? size + 2 : size;
                var e = new Ellipse { Width = diameter, Height = diameter, Stroke = outline ? contrast : ink, StrokeThickness = outline ? 3.8 : 1.8 };
                Canvas.SetLeft(e,p.X-diameter/2); Canvas.SetTop(e,p.Y-diameter/2);
                GerberOverlay.Children.Add(e);
            }
        }
        void Line(PcbPoint from, PcbPoint to)
        {
            GerberOverlay.Children.Add(new Line { X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y, Stroke = contrast, StrokeThickness = 3.2 });
            GerberOverlay.Children.Add(new Line { X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y, Stroke = ink, StrokeThickness = 1.6 });
        }
        if (active && _gerberHover is { } hover) Dot(_tab.View.Screen(hover),14);
        if (active && _tab.A is { } start) Dot(_tab.View.Screen(start),9);
        if (!active || _tab.A is not { } a || (_tab.B ?? _gerberHover) is not { } b)
        {
            GerberDistance.Text = "—";
            GerberDelta.Text = !active ? "开启测量后，依次点击两点。" : _tab.A == null ? "点击起点，可吸附孔心和焊盘。" : "点击终点完成测量。";
            return;
        }
        var delta = b-a;
        GerberDistance.Text = $"{delta.Length:0.00#} mm";
        GerberDelta.Text = $"ΔX      {delta.X:F3} mm\nΔY      {delta.Y:F3} mm\n角度    {Math.Atan2(delta.Y,delta.X)*180/Math.PI:F2}°";
        var first = _tab.View.Screen(a); var last = _tab.View.Screen(b);
        var mid = (first+last)*.5;
        double y = mid.Y-38;
        if (Math.Abs(first.Y-last.Y)<.1 && Math.Abs(first.X-last.X)>150)
        {
            double dy = mid.Y < GerberSurface.ActualHeight/2 ? -Math.Min(mid.Y-42,60) : Math.Min(GerberSurface.ActualHeight-mid.Y-18,60);
            var u = first + new PcbPoint(0,dy); var v = last + new PcbPoint(0,dy);
            Line(first,u); Line(u,v); Line(v,last);
            int sign = Math.Sign(v.X-u.X);
            foreach (int h in new[]{-4,4})
            {
                Line(u,u+new PcbPoint(8*sign,h)); Line(v,v+new PcbPoint(-8*sign,h));
            }
            y = u.Y-13;
        }
        else Line(first,last);
        Dot(last,9);
        var tag = new Border { Background = contrast, Padding = new(7,3,7,3),
            CornerRadius = new(5), Child = new TextBlock { Text = GerberDistance.Text, Foreground = ink, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold } };
        tag.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(tag,mid.X-tag.DesiredSize.Width/2); Canvas.SetTop(tag,y);
        GerberOverlay.Children.Add(tag);
    }

    private void GerberCopyResult(object sender, RoutedEventArgs args)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(GerberDistance.Text + Environment.NewLine + GerberDelta.Text);
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (Exception ex) { Notify("复制测量结果失败。" + ex.Message); }
    }
}
