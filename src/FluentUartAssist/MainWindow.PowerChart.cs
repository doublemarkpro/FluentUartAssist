using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private bool _drawPower, _powerDirty;
    private double _plotStart, _plotWidth;
    private readonly record struct CurveArea(double Left, double Top, double Width, double Height, int First, int Last)
    {
        public double X(int i) => Left + (Last == First ? Width / 2 : Width * (i - First) / (Last - First));
    }

    private void PowerResized(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        NSide.Width = width < 750 ? 238 : width < 880 ? 265 : 300;
        PowerOpenLabel.Visibility = ShowFlash(width >= 630);
        PowerHeading.Visibility = ShowFlash(!_floating.ContainsKey(PowerLayout) && width >= 860);
        PowerSide.Width = width < 670 ? 210 : width < 850 ? 245 : 285;
        PowerBar.ColumnSpacing = width < 670 ? 0 : 4;
        PowerBar.Padding = new Thickness(width < 670 ? 2 : 8, 5, width < 670 ? 2 : 8, 5);
        PowerFilename.Visibility = width < 620 ? Visibility.Collapsed : Visibility.Visible;
        QueuePowerDraw();
    }

    private void NToolbarResized(object sender, SizeChangedEventArgs args)
    {
        // The DLOG return button also takes space when a file is open.
        NChannel.Width = args.NewSize.Width < 595 ? 144 : 172;
        NCopyLabel.Visibility = ShowFlash(args.NewSize.Width >= 620);
    }

    private void PowerChartResized(object sender, SizeChangedEventArgs args) => QueuePowerDraw();
    private void TogglePowerPeaks(object sender, RoutedEventArgs args) => QueuePowerDraw();

    private void QueuePowerDraw(bool curves = true)
    {
        if (_power == null || _closed || PowerLayout.Visibility != Visibility.Visible || NLive.Visibility == Visibility.Visible) return;
        _powerDirty |= curves;
        if (_drawPower) return;
        _drawPower = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _drawPower = false;
            if (_closed || PowerLayout.Visibility != Visibility.Visible || _power == null || _measuring == null) return;
            double w = PowerChartHost.ActualWidth, h = PowerChartHost.ActualHeight;
            if (w < 240 || h < 100) return;
            if (_powerDirty)
            {
                _powerDirty = false;
                var area = DrawPowerGraph(PowerChart, w, h, _powerFirst, _powerLast, _powerY);
                _plotStart = area.Left;
                _plotWidth = area.Width;
                DrawPowerOverview();
            }
            DrawPowerMarkers(h);
            ShowPowerNumbers();
        });
    }

    private static void ChartText(Canvas canvas, string text, double x, double y, double width, Brush brush,
        double size = 12, TextAlignment alignment = TextAlignment.Center)
    {
        Shape(canvas, new TextBlock
        {
            Text = text, Foreground = brush, FontSize = size, Width = Math.Max(1, width),
            TextAlignment = alignment, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false
        }, x, y);
    }

    private CurveArea DrawPowerGraph(Canvas canvas, double w, double h, int first, int last, double zoom)
    {
        canvas.Children.Clear();
        var log = _power!;
        var groups = log.Traces.Where(t => !_powerHidden.Contains(t.Key)).GroupBy(t => t.Unit).ToArray();
        var ink = PowerFooter.Foreground;
        double gutter = w < 425 ? 45 : 62;
        var area = new CurveArea(gutter, 29, w - gutter * groups.Length - (groups.Length == 1 ? 18 : 0),
            h - 59, first, last);
        int grid = Math.Clamp((int)(area.Height / 58), 2, 8);
        for (int k = 0; k <= grid; k++)
            Band(canvas, ink, area.Left, area.Top + area.Height * k / grid, area.Width, 1, .16);
        int steps = Math.Min(last - first, Math.Max(1, (int)(area.Width / 100)));
        for (int k = 0; k <= steps; k++)
        {
            int i = steps == 0 ? first : first + (int)Math.Round((double)(last - first) * k / steps);
            double x = area.X(i);
            Band(canvas, ink, x, area.Top, 1, area.Height, .13);
            int digits = Math.Clamp(2 - (int)Math.Floor(Math.Log10(log.Interval * Math.Max(1, last - first) / Math.Max(1, steps))), 1, 11);
            string label = (i * log.Interval).ToString(k == 0 || k == steps ? "G10" : "0." + new string('#', digits)) + " s";
            ChartText(canvas, label, Math.Clamp(x - 46, 0, w - 92), h - 24, 92, ink, 11);
        }
        int axis = 0;
        var lines = new List<(PowerTrace Trace, double Min, double Max, bool Peaks)>();
        foreach (var group in groups)
        {
            bool peaks = PowerPeaks.IsChecked == true;
            var totals = group.Select(trace => trace.Summarize(first, last)).ToArray();
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            foreach (var stats in totals)
            {
                if (stats.Valid > 0) { min = Math.Min(min, stats.Min); max = Math.Max(max, stats.Max); }
                if (peaks && double.IsFinite(stats.PeakLow)) min = Math.Min(min, stats.PeakLow);
                if (peaks && double.IsFinite(stats.PeakHigh)) max = Math.Max(max, stats.PeakHigh);
            }
            bool valid = double.IsFinite(min) && double.IsFinite(max);
            if (!valid) { min = 0; max = 1; }
            double mid = (max + min) / 2;
            double span = (max > min ? (max - min) * 1.15 : Math.Max(Math.Abs(mid) * .2, .001)) * zoom;
            min = mid - span / 2;
            max = mid + span / 2;
            double left = axis == 0 ? 0 : area.Left + area.Width + (axis - 1) * gutter;
            Brush color = TraceBrush(group.First());
            double scale = Math.Max(Math.Abs(min), Math.Abs(max));
            (double factor, string prefix) = scale switch { < 1e-6 => (1e9, "n"), < .001 => (1e6, "µ"), < 1 => (1e3, "m"), _ => (1, "") };
            ChartText(canvas, prefix + group.Key, left, 3, gutter, color, 13);
            for (int j = 0; j <= grid; j++)
                ChartText(canvas, valid ? ((max - span * j / grid) * factor).ToString(w < 425 ? "G4" : "G6") : "—",
                    left, area.Top + area.Height * j / grid - 8, gutter - 2, color, 11);
            Band(canvas, color, axis == 0 ? area.Left : left, area.Top, 1, area.Height, .48);
            foreach (var trace in group)
                lines.Add((trace, min, max, peaks && trace.HasPeaks));
            axis++;
        }
        foreach (var curve in lines.OrderBy(s => s.Trace == _measuring))
            DrawPowerLine(canvas, curve.Trace, area, curve.Min, curve.Max, curve.Peaks, curve.Trace == _measuring ? 1.65 : 1.15);
        return area;
    }

    private void DrawPowerLine(Canvas canvas, PowerTrace trace, CurveArea area, double min, double max, bool peaks, double thickness)
    {
        var color = TraceBrush(trace);
        double Y(double v) => area.Height * (max - v) / (max - min);
        var geometry = new PathGeometry();
        PolyLineSegment? line = null;
        var ribbon = new PathGeometry();
        var upper = new List<Point>();
        var lower = new List<Point>();
        void FinishBand()
        {
            if (upper.Count == 0) return;
            var band = new PathFigure { StartPoint = upper[0], IsClosed = true, IsFilled = true };
            var path = new PolyLineSegment();
            for (int i = 1; i < upper.Count; i++) path.Points.Add(upper[i]);
            for (int i = lower.Count - 1; i >= 0; i--) path.Points.Add(lower[i]);
            band.Segments.Add(path);
            ribbon.Figures.Add(band);
            upper.Clear(); lower.Clear();
        }
        void Add(int index, double v)
        {
            var p = new Point(area.X(index) - area.Left, Y(v));
            if (line == null)
            {
                var figure = new PathFigure { IsFilled = false, StartPoint = p };
                line = new PolyLineSegment();
                figure.Segments.Add(line);
                geometry.Figures.Add(figure);
                line.Points.Add(new Point(p.X + 1, p.Y));
            }
            else line.Points.Add(p);
        }

        int buckets = Math.Min(area.Last - area.First + 1, Math.Max(1, (int)area.Width));
        int bucket = 0;
        foreach (var stats in trace.Buckets(area.First, area.Last, buckets))
        {
            if (peaks && double.IsFinite(stats.PeakLow) && double.IsFinite(stats.PeakHigh))
            {
                double x = buckets == 1 ? area.Width / 2 : area.Width * bucket / (buckets - 1);
                upper.Add(new Point(x, Y(stats.PeakHigh)));
                lower.Add(new Point(x, Y(stats.PeakLow)));
            }
            else if (peaks) FinishBand();
            bucket++;
            if (stats.Valid == 0) { line = null; continue; }
            if (stats.MinAt <= stats.MaxAt)
            {
                Add(stats.MinAt, stats.Min);
                if (stats.MinAt != stats.MaxAt) Add(stats.MaxAt, stats.Max);
            }
            else { Add(stats.MaxAt, stats.Max); Add(stats.MinAt, stats.Min); }
        }
        FinishBand();
        var clip = new Rect(0, 0, area.Width + 1, area.Height);
        if (ribbon.Figures.Count != 0)
            Shape(canvas, new Microsoft.UI.Xaml.Shapes.Path { Data = ribbon, Fill = color, Opacity = .17,
                Clip = new RectangleGeometry { Rect = clip }, IsHitTestVisible = false }, area.Left, area.Top);
        Shape(canvas, new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, Stroke = color, StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round, Clip = new RectangleGeometry { Rect = clip }, IsHitTestVisible = false }, area.Left, area.Top);
    }

    private void DrawPowerOverview()
    {
        var trace = _measuring!;
        int last = _power!.Count - 1;
        double w = PowerOverview.ActualWidth;
        if (w <= 1) return;
        PowerOverview.Children.Clear();
        var total = trace.Summarize(0, last);
        double pad = Math.Max(1e-12, (total.Max - total.Min) * .08);
        if (total.Valid > 0)
            DrawPowerLine(PowerOverview, trace, new(0, 4, w, 46, 0, last), total.Min - pad, total.Max + pad, false, 1);
        var color = TraceBrush(trace);
        double left = w * _powerFirst / Math.Max(1, last), right = last == 0 ? w : w * _powerLast / last;
        Band(PowerOverview, color, left, 0, Math.Max(2, right - left), 54, .13);
        Band(PowerOverview, color, left, 1, 2, 52, .8);
        Band(PowerOverview, color, right - 2, 1, 2, 52, .8);
    }

    private double MarkerX(int index) => _plotStart + (_powerLast == _powerFirst ? _plotWidth / 2 :
        _plotWidth * (index - _powerFirst) / (_powerLast - _powerFirst));

    private double MarkerLabelX(int index, bool first)
    {
        int? other = first ? _m2 : _m1;
        return PowerMarkers.LabelLeft(MarkerX(index),
            other is int n && n >= _powerFirst && n <= _powerLast ? MarkerX(n) : null,
            first, _plotStart, _plotStart + _plotWidth);
    }

    private void DrawPowerMarkers(double h)
    {
        var layer = PowerCursors;
        layer.Children.Clear();
        if (Linked && _power != null && _alignment.Position(_cursorMs, _power.Interval, _power.Count) is int joint &&
            joint >= _powerFirst && joint <= _powerLast)
            Band(layer, LogicBrush(6), MarkerX(joint), 18, 2, h - 45, .95);
        if (HasMarkers)
        {
            var (a, b) = PowerScope;
            double left = Math.Max(_plotStart, MarkerX(a));
            Band(layer, LogicBrush(0), left, 29, Math.Min(MarkerX(b), _plotStart + _plotWidth) - left, h - 59, .08);
        }
        foreach (var (index, tag, color) in new[] { (_m1, "M1", LogicBrush(0)), (_m2, "M2", LogicBrush(3)) })
        {
            if (index is not int n || n < _powerFirst || n > _powerLast) continue;
            double x = MarkerX(n);
            layer.Children.Add(new Line { X1 = x, X2 = x, Y1 = 29, Y2 = h - 30, Stroke = color,
                StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 2 } });
            double flag = MarkerLabelX(n, tag == "M1");
            layer.Children.Add(new Line { X1 = flag + PowerMarkers.LabelWidth / 2, X2 = x, Y1 = 22, Y2 = 29,
                Stroke = color, StrokeThickness = 1 });
            Shape(layer, new Border { Background = color, CornerRadius = new CornerRadius(4), Opacity = .16,
                Width = PowerMarkers.LabelWidth, Height = 20 }, flag, 2);
            ChartText(layer, tag, flag, 3, PowerMarkers.LabelWidth, color);
        }
    }

    private async Task<InMemoryRandomAccessStream> RenderPowerImage(bool selected, CancellationToken token)
    {
        var log = _power!;
        var trace = _measuring!;
        var (first, last) = selected ? PowerScope : (0, log.Count - 1);
        var measure = log.Measure(trace, first, last);
        var chart = new Canvas { Width = 1200, Height = 720, Background = new SolidColorBrush(
            Root.ActualTheme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 32, 35, 40) : Microsoft.UI.Colors.White) };
        var ink = PowerFooter.Foreground;
        ChartText(chart, $"N6705   ·   {trace.Label}     {first * log.Interval:G10} – {last * log.Interval:G10} s",
            30, 16, 1140, ink, 21, TextAlignment.Left);
        var rows = Measurements(trace, measure);
        ChartText(chart, string.Join("     ", rows.Where(x => x.Label is "Δt" or "平均" or "均值线最小" or "均值线最大"
            or "采样峰值" or "估算上限" or "平均功率").Select(x => x.Label + " " + x.Value)),
            30, 54, 1140, ink, 15, TextAlignment.Left);
        int num = 0;
        foreach (var t in log.Traces.Where(t => !_powerHidden.Contains(t.Key)))
        {
            ChartText(chart, "━  " + t.Label + " (" + t.Unit + ")", 30 + (num % 6) * 190, 86 + (num / 6) * 22,
                188, TraceBrush(t), 14, TextAlignment.Left);
            num++;
        }
        var graph = new Canvas { Width = 1150, Height = 534 };
        Shape(chart, graph, 25, 128);
        DrawPowerGraph(graph, 1150, 534, first, last, 1);
        ChartText(chart, _powerFile + "    ·    " + log.InstrumentDate, 30, 678, 1140, ink, 14, TextAlignment.Left);
        var host = new Canvas { IsHitTestVisible = false };
        Shape(host, chart, -1800, 0);
        PowerChartHost.Children.Add(host);
        try
        {
            PowerChartHost.UpdateLayout();
            return await RenderPowerPng(chart, token, 1500, 900);
        }
        finally { if (!_closed) PowerChartHost.Children.Remove(host); }
    }

    private static async Task<InMemoryRandomAccessStream> RenderPowerPng(UIElement element,
        CancellationToken token = default, int width = 0, int height = 0)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            var bitmap = new RenderTargetBitmap();
            if (width > 0) await bitmap.RenderAsync(element, width, height);
            else await bitmap.RenderAsync(element);
            token.ThrowIfCancellationRequested();
            var pixels = await bitmap.GetPixelsAsync();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth,
                (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
            await encoder.FlushAsync();
            stream.Seek(0);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private void CopyPowerPng(InMemoryRandomAccessStream image)
    {
        var package = new DataPackage();
        package.SetBitmap(RandomAccessStreamReference.CreateFromStream(image));
        Clipboard.SetContent(package);
        Clipboard.Flush();
        Notify("曲线截图已复制。", InfoBarSeverity.Success);
    }

    private bool _nExporting;

    private async Task<InMemoryRandomAccessStream> RenderLivePng(ElogWindow frame)
    {
        // Use a separate bitmap. The live window may advance while WinUI renders the PNG.
        const int width = 1100, margin = 24, inner = width - 2 * margin;
        int height = 110 + 130 * _nVisible.Count;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var graph = NChart(_nRecord!.History, frame.Period, dark, inner, height, 1.5f);
        var page = new Canvas
        {
            Width = width, Background = new SolidColorBrush(ColorOf(dark ? 0x202124u : 0xFFFFFFu))
        };
        var ink = NReadMode.Foreground;
        ChartText(page, $"N6705   ·   {frame.Settings.Module}", margin, 16, 390, ink, 20, TextAlignment.Left);
        ChartText(page, $"采样间隔 {Engineering(frame.Period, "s")}    ·    {frame.Count:N0} 点    ·    {NReadMode.Text}  {NTime.Text}",
            415, 22, width - 415 - margin, ink, 14, TextAlignment.Right);
        var readings = new[] { NValueV, NValueI, NValueW };
        string[] names = ["电压", "电流", "估算功率"];
        double cell = (double)inner / _nVisible.Count;
        for (int i = 0; i < _nVisible.Count; i++)
        {
            int lane = _nVisible[i];
            ChartText(page, $"{names[lane]}   {readings[lane].Text}", margin + i * cell, 58, cell,
                readings[lane].Foreground, 19, TextAlignment.Left);
        }
        Shape(page, new Image { Width = inner, Height = height, Source = graph, Stretch = Stretch.Fill }, margin, 99);
        int y = height + 118;
        if (_nMarkers is { M1: not null, M2: not null })
        {
            ChartText(page, NDelta.Text, margin, y, 200, NDelta.Foreground, 18, TextAlignment.Left);
            ChartText(page, NInterval.Text, margin + 206, y + 3, inner - 206, ink, 15, TextAlignment.Left);
            y += 38;
            for (int row = 0; row < 4; row++)
            {
                if (row > 0 && !_nVisible.Contains(row - 1)) continue;
                for (int col = 0; col < 8; col++)
                {
                    var value = _nCells[row, col];
                    ChartText(page, value.Text, margin + col * inner / 8d, y, inner / 8d, col == 0 ? value.Foreground : ink, 15,
                        col == 0 ? TextAlignment.Left : TextAlignment.Right);
                }
                y += 26;
            }
        }
        else
        {
            ChartText(page, $"最低电压   {NMin.Text}        峰值电流   {NPeak.Text}        视窗电量   {NCharge.Text}",
                margin, y, inner, ink, 16, TextAlignment.Left);
            y += 28;
        }
        page.Height = y + 18;
        var host = new Canvas { IsHitTestVisible = false };
        Shape(host, page, -1800, 0);
        NPlotPanel.Children.Add(host);
        try
        {
            NPlotPanel.UpdateLayout();
            return await RenderPowerPng(page, default, width * 3 / 2, (int)page.Height * 3 / 2);
        }
        finally { if (!_closed) NPlotPanel.Children.Remove(host); }
    }

    private async void NExportClick(object sender, RoutedEventArgs args)
    {
        if (_nExporting || _nFrame is not { Count: > 0, FilePath: string source } frame) return;
        bool dlog = ReferenceEquals(sender, NSaveDlog);
        _nExporting = true;
        NCopy.IsEnabled = NExport.IsEnabled = false;
        try
        {
            // Freeze the image or the committed byte count before opening the file picker.
            using var image = dlog ? null : await RenderLivePng(frame);
            if (_closed) return;
            if (ReferenceEquals(sender, NCopy))
            {
                CopyPowerPng(image!);
                return;
            }
            string extension = dlog ? ".dlog" : ".png";
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(ActiveHandle))
            {
                SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(source) + (dlog ? "-采集数据" : "-波形"),
                DefaultFileExtension = extension
            };
            picker.FileTypeChoices.Add(dlog ? "DLOG 采集数据" : "PNG 波形截图", new[] { extension });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || _closed) return;
            if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"请选择 {extension} 文件。");
            if (dlog)
                await frame.ExportDlogAsync(path);
            else
            {
                using var input = image!.AsStreamForRead();
                await PowerFileExport.SaveAsync(input, input.Length, path);
            }
            if (!_closed) Notify((dlog ? $"DLOG 已保存 · {frame.Count:N0} 点 · {RecordingPlan.Size(frame.FileBytes)}" :
                "波形截图已保存") + "  ·  " + path, InfoBarSeverity.Success);
        }
        catch (Exception ex) { if (!_closed) Notify("导出失败。" + ex.Message); }
        finally
        {
            _nExporting = false;
            if (!_closed) NCopy.IsEnabled = NExport.IsEnabled = _nFrame is { Count: > 0 };
        }
    }

    private async void PowerImage(object sender, RoutedEventArgs args)
    {
        bool selected = ReferenceEquals(sender, PowerCopyRegion);
        if (selected && !HasMarkers) return;
        await RunPowerAsync("复制截图", async token =>
        {
            using var image = await RenderPowerImage(selected, token);
            token.ThrowIfCancellationRequested();
            CopyPowerPng(image);
        });
    }
}
