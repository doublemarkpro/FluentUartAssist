using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using System.Runtime.InteropServices.WindowsRuntime;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private const float NLeft = 84, NTop = 23, NBottom = 24;
    private static readonly string[] NUnits = ["V", "A", "W"];
    private readonly uint[] _nTones = new uint[3];
    private readonly List<int> _nVisible = [];
    private readonly ElogScale?[] _nManual = new ElogScale?[3];
    private readonly ElogScale[] _nScale = new ElogScale[3];
    private readonly TextBlock[,] _nCells = new TextBlock[4, 8];
    private ElogWindow? _nFrame;
    private ElogViewport _nView;
    private PowerMarkers _nMarkers;
    private bool _nFollowing = true, _nAll;
    private int? _nFollowPoints;
    private int _nPreset = 2;
    private int _nActive = 1;

    private void NResetPlot()
    {
        _nFrame = null;
        _nDrag = null;
        _nMarkers = default;
        _nFollowing = true;
        _nAll = false;
        _nActive = 1;
        _nView = default;
        Array.Clear(_nManual);
        _nFollowPoints = null;
        NSpan.SelectedIndex = _nPreset;
    }

    private void NPlotResized(object sender, SizeChangedEventArgs args)
    {
        if (_powerReady && NLive.Visibility == Visibility.Visible) NDraw();
    }

    private void NBuildTable()
    {
        string[] headers = ["", "M1", "M2", "M2−M1", "最小", "最大", "平均", "峰峰值"];
        for (int row = 0; row <= 3; row++)
            for (int col = 0; col < headers.Length; col++)
            {
                var cell = new TextBlock
                {
                    Text = row == 0 ? headers[col] : "", FontSize = 12,
                    TextAlignment = col == 0 ? TextAlignment.Left : TextAlignment.Right,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Opacity = row == 0 ? .72 : 1
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, col);
                NTable.Children.Add(cell);
                _nCells[row, col] = cell;
            }
    }

    private void NShowMeasurements(ElogHistory history, double period, int m1, int m2, TextBlock[] values)
    {
        int count = Math.Abs(m2 - m1) + 1;
        var amps = history.Summarize(1, Math.Min(m1, m2), Math.Max(m1, m2));
        string charge = amps.Valid == count ? "   ·   " + Engineering(amps.Sum * period / 3600, "Ah") : "";
        NDelta.Text = $"Δt  {Engineering((count - 1) * period, "s")}";
        NInterval.Text = $"M1  {m1 * period:0.######} s   ·   M2  {m2 * period:0.######} s   ·   {count:N0} 点{charge}";
        for (int i = 0; i < 3; i++)
        {
            int row = i + 1;
            bool shown = _nVisible.Contains(i);
            for (int j = 0; j < 8; j++) _nCells[row, j].Visibility = ShowFlash(shown);
            if (!shown) continue;
            var measure = history.Measure(i, m1, m2);
            _nCells[row, 0].Text = i == 0 ? "电压" : i == 1 ? "电流" : "估算功率";
            _nCells[row, 0].Foreground = values[i].Foreground;
            double[] numbers = [measure.M1, measure.M2, measure.Delta, measure.Minimum, measure.Maximum,
                measure.Stats.Mean, measure.PeakToPeak];
            for (int j = 0; j < numbers.Length; j++)
            {
                var cell = _nCells[row, j + 1];
                string value = Engineering(numbers[j], NUnits[i]);
                cell.Text = value;
                ToolTipService.SetToolTip(cell, $"{value}   ·   有效 {measure.Stats.Valid:N0} / {count:N0}");
            }
        }
    }

    private void NDraw()
    {
        if (_closed || NLive.Visibility != Visibility.Visible) return;
        bool firstFrame = _nFrame is not { Count: > 0 };
        var data = _nFrame = _nRecord?.Window(0);
        bool points = data is { Count: > 0 };
        NStorageChanged();
        NCopy.IsEnabled = NExport.IsEnabled = points && !_nExporting;
        NBlank.Visibility = ShowFlash(!points);
        NGraph.Visibility = ShowFlash(points);
        NPrompt.Text = _nStop != null ? "正在等待第一组采样…" :
            _nDevice == null ? "连接 N6705 以查看实时波形" : "选择通道，开始采集";
        NPromptHint.Text = _nStop != null ? "收到数据后将自动保存 DLOG。" :
            _nDevice == null ? "在右侧选择网口或 USB，也可以直接拖入 DLOG 文件。" :
            "「开始采集」保持输出状态。记录启动过程可选「延时上电」。";
        NSeek.IsEnabled = NMark1.IsEnabled = NMark2.IsEnabled = NZoomIn.IsEnabled = NZoomOut.IsEnabled =
            NFit.IsEnabled = NFollow.IsEnabled = NYAxis.IsEnabled = points;
        NClearMarks.IsEnabled = _nMarkers != default;
        NMark1.IsChecked = _nActive == 1 && _nMarkers.M1 != null;
        NMark2.IsChecked = _nActive == 2 && _nMarkers.M2 != null;
        bool pair = _nMarkers is { M1: not null, M2: not null };
        NFocus.IsEnabled = pair && _nMarkers.M1 != _nMarkers.M2;
        NOverview.Visibility = ShowFlash(!pair);
        NMeasurements.Visibility = ShowFlash(pair);
        NFollow.IsChecked = _nFollowing;
        bool reviewing = !_nFollowing && !_nAll;
        NStatus.Text = (_nStop != null ? _nArmed ? "采集基线" : reviewing ? "采集中 · 回看" : "采集中" : points ? "已停止" : _nDevice == null ? "未连接" : "就绪")
            + (points ? $"  ·  {data!.Count * data.Period:F2} s" : "");
        int? marker = _nFollowing ? null : _nActive == 1 ? _nMarkers.M1 : _nMarkers.M2;
        NReadMode.Text = marker != null ? $"M{_nActive} 读数" : reviewing ? "视窗末端" : _nStop == null && points ? "末次读数" : "实时读数";
        bool small = NPlot.ActualWidth < 440;
        NValueV.FontSize = NValueI.FontSize = NValueW.FontSize = small ? 15 : 22;
        NShowW.Content = small ? "估算 W" : "估算功率";
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        ReadOnlySpan<uint> defaults = dark ? [0x77B6FF, 0x56DFBE, 0xC697FF] : [0x196BDB, 0x008469, 0x8546C5];
        var values = new[] { NValueV, NValueI, NValueW };
        var chips = new[] { NColorV, NColorI, NColorW };
        var module = data?.Settings.Module ?? _nModule;
        var boxes = new[] { NShowV, NShowI, NShowW };
        _nVisible.Clear();
        for (int i = 0; i < boxes.Length; i++)
        {
            _nTones[i] = module != null && _powerColors.TryGetValue($"{module.Channel}-{NUnits[i]}", out uint custom) ? custom : defaults[i];
            if (values[i].Foreground is not SolidColorBrush brush || brush.Color != ColorOf(_nTones[i]))
                values[i].Foreground = new SolidColorBrush(ColorOf(_nTones[i]));
            chips[i].Background = values[i].Foreground;
            chips[i].Visibility = ShowFlash(module != null);
            bool available = data == null || i switch
            {
                0 => data.Settings.Voltage, 1 => data.Settings.Current, _ => data.Settings.Quantity == ElogQuantity.Both
            };
            boxes[i].IsEnabled = available;
            if (available && boxes[i].IsChecked == true) _nVisible.Add(i);
        }
        if (_nVisible.Count == 0)
        {
            int i = boxes[0].IsEnabled ? 0 : 1;
            boxes[i].IsChecked = true;
            _nVisible.Add(i);
        }
        if (data is not { Count: > 0 } || _nRecord == null)
        {
            PowerFooter.Text = "Keysight N6705  ·  实时采集  ·  自动保存到记录文件夹";
            NMin.Text = NPeak.Text = NCharge.Text = NValueV.Text = NValueI.Text = NValueW.Text = "—";
            NTime.Text = "0.000 s";
            return;
        }
        if (_nArmed && _nStop is { IsCancellationRequested: false })
        {
            double remaining = data.Settings.OutputDelayMs / 1000d - data.Count * data.Period;
            NMessage.Text = remaining > 0 ? $"距上电约 {remaining:0.00} 秒" : "正在核对仪器设定…";
        }
        if (firstFrame && _nStop != null && !_nArmed && !_nBusy)
        {
            NOutputButtons();
            NMessage.Text = NEnable.IsEnabled && _nOutput?.Enabled == false ? "已收到采样数据，可点击「开启输出」。" : "正在记录。";
        }
        if (_nFollowing || _nAll)
        {
            int n = _nAll ? data.Count : _nFollowPoints ?? (int)Math.Ceiling(NSpans[_nPreset] / data.Period);
            _nView = ElogViewport.Latest(data.Count, n);
        }
        var history = _nRecord.History;
        string range = !data.Settings.Current ? "" : data.Amperes is double a ? "  ·  量程 " + Engineering(a, "A") : "  ·  电流 Auto";
        PowerFooter.Text = $"{data.Settings.Module}  ·  DLOG {NStorage.Text}  ·  实际间隔 {Engineering(data.Period, "s")}{range}  ·  {data.Count:N0} 点  ·  视窗 {Engineering(_nView.Span * data.Period, "s")}" +
            (_nRecord.Path != null ? $"  ·  {_nRecord.Path}" : "");
        if (data.Invalid > 0 && (_nStop != null || NInfo.Visibility == Visibility.Collapsed))
        {
            NInfo.Text = $"检测到 {data.Invalid:N0} 个超量程或无效采样，请检查量程。无效值不参与统计。";
            NInfo.Visibility = Visibility.Visible;
        }
        int index = marker ?? _nView.Last;
        _nBinding = true;
        NSeek.Maximum = Math.Max(1, data.Count - 1);
        NSeek.Value = index;
        _nBinding = false;
        NTime.Text = $"{index * data.Period:0.######} s";
        var point = history[index];
        var stats = new PowerStats[3];
        for (int i = 0; i < 3; i++)
        {
            values[i].Text = Engineering(point.Value(i), NUnits[i]);
            stats[i] = history.Summarize(i, _nView.First, _nView.Last);
            _nScale[i] = _nManual[i] ?? ElogScale.Fit(stats[i]);
        }
        if (_nMarkers is { M1: int first, M2: int last })
            NShowMeasurements(history, data.Period, first, last, values);
        else
        {
            NMin.Text = Engineering(stats[0].PeakLow, "V");
            NPeak.Text = Engineering(stats[1].PeakHigh, "A");
            NCharge.Text = stats[1].Valid != _nView.Span + 1 ? "—" : Engineering(stats[1].Sum * data.Period / 3600, "Ah");
        }
        float w = (float)NPlot.ActualWidth, h = (float)NPlot.ActualHeight;
        if (w < 125 || h < 80) return;
        float dpi = (float)Math.Min(NPlot.XamlRoot?.RasterizationScale ?? 1, Math.Sqrt(6000000 / (w * h)));
        var chart = NChart(history, data.Period, dark, w, h, dpi, NGraph.Source as WriteableBitmap);
        if (!ReferenceEquals(chart, NGraph.Source)) NGraph.Source = chart;
    }

    private float NMarkerX(int index, float? span = null) => NLeft + (span ?? (float)NWidth) *
        ((index - _nView.First) / (float)Math.Max(1, _nView.Span));

    private WriteableBitmap NChart(ElogHistory data, double period, bool dark, float w, float h, float dpi,
        WriteableBitmap? target = null)
    {
        int width = (int)Math.Ceiling(w * dpi), height = (int)Math.Ceiling(h * dpi);
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(dpi);
        var ink = dark ? SKColors.White : SKColors.Black;
        using var grid = new SKPaint { Color = ink.WithAlpha(28), StrokeWidth = 1 / dpi };
        using var label = new SKPaint { Color = ink.WithAlpha(162), IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 11);
        float span = w - NLeft - 8, bottom = h - NBottom, row = (bottom - NTop) / _nVisible.Count;
        int ticks = Math.Clamp((int)(span / 94), 1, 12);
        for (int i = 0; i <= ticks; i++)
        {
            float x = NLeft + span * i / ticks;
            canvas.DrawLine(x, NTop, x, bottom, grid);
            double seconds = (_nView.First + _nView.Span * (double)i / ticks) * period;
            canvas.DrawText($"{seconds:0.######} s", x, h - 5, i == ticks ? SKTextAlign.Right : SKTextAlign.Center, font, label);
        }
        if (_nMarkers is { M1: int a, M2: int b })
        {
            float left = Math.Clamp(NMarkerX(Math.Min(a, b), span), NLeft, w - 8);
            float right = Math.Clamp(NMarkerX(Math.Max(a, b), span), NLeft, w - 8);
            label.Color = new SKColor(68, 120, 230, 24);
            canvas.DrawRect(left, NTop, right - left, bottom - NTop, label);
        }
        foreach (int lane in _nVisible)
        {
            float top = NTop + row * _nVisible.IndexOf(lane);
            for (int j = 0; j <= 4; j++)
                canvas.DrawLine(NLeft, top + row * j / 4, w - 8, top + row * j / 4, grid);
            var scale = _nScale[lane];
            float Y(double v) => top + row * (1 - (float)Math.Clamp((v - scale.Low) / scale.Span, -1000, 1000));
            var tone = new SKColor(_nTones[lane] | 0xff000000);
            using var line = new SKPaint { Color = tone, IsAntialias = true, StrokeWidth = 1.35f, Style = SKPaintStyle.Stroke };
            label.Color = tone;
            canvas.DrawText(Engineering(scale.High, NUnits[lane]), NLeft - 6, top + 12, SKTextAlign.Right, font, label);
            canvas.DrawText(Engineering(scale.Low, NUnits[lane]), NLeft - 6, top + row - 5, SKTextAlign.Right, font, label);
            canvas.Save();
            canvas.ClipRect(new SKRect(NLeft, top, w - 8, top + row));
            using var path = new SKPath();
            bool move = true;
            void Add(int index, double value)
            {
                float x = NMarkerX(index, span), y = Y(value);
                if (move) { path.MoveTo(x, y); canvas.DrawPoint(x, y, line); }
                else path.LineTo(x, y);
                move = false;
            }
            int length = _nView.Span + 1;
            int bins = Math.Min(length, (int)(span * dpi * 2));
            for (int i = 0; i < bins; i++)
            {
                int start = _nView.First + (int)((long)i * length / bins);
                int end = _nView.First + (int)((long)(i + 1) * length / bins) - 1;
                if (start == end)
                {
                    float value = data[start].Value(lane);
                    if (float.IsFinite(value)) Add(start, value);
                    else move = true;
                    continue;
                }
                var bin = data.Summarize(lane, start, end);
                if (bin.Valid == 0) { move = true; continue; }
                if (bin.MinAt < bin.MaxAt) { Add(bin.MinAt, bin.Min); Add(bin.MaxAt, bin.Max); }
                else { Add(bin.MaxAt, bin.Max); Add(bin.MinAt, bin.Min); }
            }
            canvas.DrawPath(path, line);
            foreach (int? at in new[] { _nMarkers.M1, _nMarkers.M2 })
                if (at is int p && p >= _nView.First && p <= _nView.Last && float.IsFinite(data[p].Value(lane)))
                    canvas.DrawCircle(NMarkerX(p, span), Y(data[p].Value(lane)), 3.5f, label);
            canvas.Restore();
        }
        foreach (var (name, index, other, color) in new[] {
            ("M1", _nMarkers.M1, _nMarkers.M2, 0xFF1565C0u), ("M2", _nMarkers.M2, _nMarkers.M1, 0xFFB45309u) })
        {
            if (index is not int at || at < _nView.First || at > _nView.Last) continue;
            float x = NMarkerX(at, span);
            float left = (float)PowerMarkers.LabelLeft(x, other is int p ? NMarkerX(p, span) : null, name == "M1", NLeft, w - 8);
            label.Color = new SKColor(color);
            canvas.DrawLine(x, NTop - 3, x, bottom, label);
            canvas.DrawRoundRect(left, 1, 28, 19, 4, 4, label);
            label.Color = SKColors.White;
            canvas.DrawText(name, left + 14, 15, SKTextAlign.Center, font, label);
        }
        if (target == null || target.PixelWidth != width || target.PixelHeight != height)
            target = new WriteableBitmap(width, height);
        using (var stream = target.PixelBuffer.AsStream()) stream.Write(bitmap.GetPixelSpan());
        target.Invalidate();
        return target;
    }
}
