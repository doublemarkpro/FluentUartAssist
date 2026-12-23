using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using System.Runtime.InteropServices.WindowsRuntime;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private ElogWindow? _nFrame;
    private const float NLeft = 78;

    private void NPlotResized(object sender, SizeChangedEventArgs args)
    {
        if (_powerReady && NLive.Visibility == Visibility.Visible) NDraw();
    }

    private void NInspect(object sender, RoutedEventArgs e) => NDraw();

    private void NPlotPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_nFrame == null || _nFrame.Points.Length == 0 || NPlot.ActualWidth < NLeft + 12) return;
        double position = (args.GetCurrentPoint(NPlot).Position.X - NLeft) / (NPlot.ActualWidth - NLeft - 8);
        NCursor.IsChecked = true;
        NSeek.Value = Math.Round(Math.Clamp(position, 0, 1) * (_nFrame.Points.Length - 1));
        NDraw();
    }

    private void NDraw()
    {
        if (_closed || NLive.Visibility != Visibility.Visible || NSpan.SelectedIndex < 0) return;
        bool locked = NCursor.IsChecked == true && _nFrame != null;
        var latest = _nRecord?.Window(locked ? 0 : NSpans[NSpan.SelectedIndex]);
        if (!locked) _nFrame = latest;
        var data = _nFrame;
        bool points = data is { Points.Length: > 0 };
        NBlank.Visibility = ShowFlash(!points);
        NGraph.Visibility = ShowFlash(points);
        NPrompt.Text = _nStop != null ? "正在等待第一组采样…" :
            _nDevice == null ? "连接 N6705 以查看实时波形" : "选择通道，开始采集";
        NSeek.IsEnabled = NCursor.IsEnabled = points;
        NStatus.Text = (_nStop != null ? "采集中" : points ? "已停止" : _nDevice == null ? "未连接" : "就绪")
            + (latest is { Count: > 0 } ? $"  ·  {latest.Count * latest.Period:F2} s" : "");
        NReadMode.Text = locked ? (_nStop != null ? "游标锁定 · 后台采集中" : "游标锁定") : _nStop == null && points ? "末次读数" : "实时读数";
        NCursor.Content = locked ? "退出游标" : "游标";
        bool small = NPlot.ActualWidth < 440;
        NValueV.FontSize = NValueI.FontSize = NValueW.FontSize = small ? 15 : 22;
        NShowW.Content = small ? "估算 W" : "估算功率";
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        uint[] tones = dark ? [0x77B6FF, 0x56DFBE, 0xC697FF] : [0x196BDB, 0x008469, 0x8546C5];
        var values = new[] { NValueV, NValueI, NValueW };
        var boxes = new[] { NShowV, NShowI, NShowW };
        var units = new[] { "V", "A", "W" };
        var visible = new List<int>();
        for (int i = 0; i < boxes.Length; i++)
        {
            if (values[i].Foreground is not SolidColorBrush brush || brush.Color != ColorOf(tones[i]))
                values[i].Foreground = new SolidColorBrush(ColorOf(tones[i]));
            bool available = data == null || i switch
            {
                0 => data.Settings.Voltage, 1 => data.Settings.Current, _ => data.Settings.Quantity == ElogQuantity.Both
            };
            boxes[i].IsEnabled = available;
            if (available && boxes[i].IsChecked == true) visible.Add(i);
        }
        if (visible.Count == 0)
        {
            int i = boxes[0].IsEnabled ? 0 : 1;
            boxes[i].IsChecked = true;
            visible.Add(i);
        }
        if (latest is not { Count: > 0 } || data == null)
        {
            PowerFooter.Text = "Keysight N6705  ·  实时采集  ·  自动保存到记录文件夹";
            NMin.Text = NPeak.Text = NCharge.Text = NValueV.Text = NValueI.Text = NValueW.Text = "—";
            NTime.Text = "0.000 s";
            return;
        }
        string range = !latest.Settings.Current ? "" : latest.Amperes is double a ? "  ·  量程 " + Engineering(a, "A") : "  ·  电流 Auto";
        PowerFooter.Text = $"{latest.Settings.Module}  ·  实际间隔 {Engineering(latest.Period, "s")}{range}  ·  {latest.Count:N0} 点" +
            (_nRecord?.Path != null ? $"  ·  {_nRecord.Path}" : "");
        if (latest.Invalid > 0 && (_nStop != null || NInfo.Visibility == Visibility.Collapsed))
        {
            NInfo.Text = $"检测到 {latest.Invalid:N0} 个超量程或无效采样，请检查量程。无效值不参与统计。";
            NInfo.Visibility = Visibility.Visible;
        }
        _nBinding = true;
        NSeek.Maximum = Math.Max(1, data.Points.Length - 1);
        if (!locked) NSeek.Value = data.Points.Length - 1;
        _nBinding = false;
        int index = Math.Min(data.Points.Length - 1, (int)NSeek.Value);
        NTime.Text = $"{data.Time(index):F4} s";
        var point = data.Points[index];
        for (int i = 0; i < 3; i++)
            values[i].Text = Engineering(NValue(point, i), units[i]);
        double min = double.PositiveInfinity, peak = double.NegativeInfinity, sum = 0;
        int valid = 0;
        foreach (var sample in data.Points)
        {
            if (float.IsFinite(sample.MinimumVoltage)) min = Math.Min(min, sample.MinimumVoltage);
            if (float.IsFinite(sample.PeakCurrent)) peak = Math.Max(peak, sample.PeakCurrent);
            if (float.IsFinite(sample.Current)) { sum += sample.Current; valid++; }
        }
        NMin.Text = Engineering(min, "V");
        NPeak.Text = Engineering(peak, "A");
        NCharge.Text = valid != data.Points.Length ? "—" : Engineering(sum * data.Period / 3600, "Ah");
        NChart(data, visible, locked ? index : -1, tones, dark, units);
    }

    private static float NValue(ElogSample point, int series) => series switch
    {
        0 => point.Voltage, 1 => point.Current, _ => point.Power
    };

    private void NChart(ElogWindow data, List<int> visible, int cursor, uint[] tones, bool dark, string[] units)
    {
        float w = (float)NPlot.ActualWidth, h = (float)NPlot.ActualHeight;
        if (w < 125 || h < 80) return;
        float dpi = (float)Math.Min(NPlot.XamlRoot?.RasterizationScale ?? 1, Math.Sqrt(6000000 / (w * h)));
        int width = (int)Math.Ceiling(w * dpi), height = (int)Math.Ceiling(h * dpi);
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(dpi);
        var ink = dark ? SKColors.White : SKColors.Black;
        using var grid = new SKPaint { Color = ink.WithAlpha(28), StrokeWidth = 1 / dpi };
        using var label = new SKPaint { Color = ink.WithAlpha(162), IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 11);
        float span = w - NLeft - 8, bottom = h - 24, row = bottom / visible.Count;
        int ticks = Math.Clamp((int)(span / 94), 1, 12);
        float X(int i) => NLeft + span * i / Math.Max(1, data.Points.Length - 1);
        for (int i = 0; i <= ticks; i++)
        {
            float x = NLeft + span * i / ticks;
            canvas.DrawLine(x, 0, x, bottom, grid);
            double seconds = data.Time(0) + data.Period * (data.Points.Length - 1) * i / ticks;
            canvas.DrawText($"{seconds:0.###} s", x, h - 5, i == ticks ? SKTextAlign.Right : SKTextAlign.Center, font, label);
        }
        foreach (int series in visible)
        {
            float top = row * visible.IndexOf(series);
            double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
            foreach (var sample in data.Points)
            {
                double v = NValue(sample, series);
                if (!double.IsFinite(v)) continue;
                lo = Math.Min(lo, v);
                hi = Math.Max(hi, v);
            }
            for (int j = 0; j <= 4; j++)
                canvas.DrawLine(NLeft, top + row * j / 4, w - 8, top + row * j / 4, grid);
            if (lo > hi) continue;
            if (hi == lo) { double pad = Math.Max(1e-9, Math.Abs(lo * .01)); hi += pad; lo -= pad; }
            float Y(double v) => top + row * (.86f - .72f * (float)((v - lo) / (hi - lo)));
            var tone = new SKColor(tones[series] | 0xff000000);
            using var line = new SKPaint { Color = tone, IsAntialias = true, StrokeWidth = 1.4f, Style = SKPaintStyle.Stroke };
            label.Color = tone;
            foreach (double v in new[] { hi, lo })
                canvas.DrawText(Engineering(v, units[series]), NLeft - 6, Y(v) + 4, SKTextAlign.Right, font, label);
            using var path = new SKPath();
            bool move = true;
            for (int i = 0; i < data.Points.Length; i++)
            {
                float value = NValue(data.Points[i], series);
                if (!float.IsFinite(value)) { move = true; continue; }
                if (move) { path.MoveTo(X(i), Y(value)); canvas.DrawPoint(X(i), Y(value), line); }
                else path.LineTo(X(i), Y(value));
                move = false;
            }
            canvas.DrawPath(path, line);
            if (cursor >= 0 && float.IsFinite(NValue(data.Points[cursor], series)))
                canvas.DrawCircle(X(cursor), Y(NValue(data.Points[cursor], series)), 4, label);
        }
        if (cursor >= 0)
        {
            grid.Color = ink.WithAlpha(150);
            canvas.DrawLine(X(cursor), 0, X(cursor), bottom, grid);
        }
        if (NGraph.Source is not WriteableBitmap target || target.PixelWidth != width || target.PixelHeight != height)
            NGraph.Source = target = new WriteableBitmap(width, height);
        using (var stream = target.PixelBuffer.AsStream()) stream.Write(bitmap.GetPixelSpan());
        target.Invalidate();
    }
}
