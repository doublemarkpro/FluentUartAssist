using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private bool _rollingPreview;
    private long _liveSecond;
    private LiveStrip? _shownStrip;
    private readonly Image _liveImage = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private uint[] _livePixels = [];

    private void ClearLivePreview()
    {
        _liveSession = null;
        _shownStrip = null;
        LivePanel.Visibility = Visibility.Collapsed;
        LiveCanvas.Children.Clear();
        _liveImage.Source = null;
        _livePixels = [];
    }

    private void ClosePausedPreview()
    {
        if (_sampleStop != null || _liveSession == null) return;
        ClearLivePreview();
        LogicBody.Visibility = ShowFlash(_capture != null);
        LogicEmpty.Visibility = ShowFlash(_capture == null);
        LogicLink.IsEnabled = true;
        SetLogicToolsEnabled(true);
        ScheduleLogicDraw();
    }

    private void RefreshPausedPreview()
    {
        if (_sampleStop == null && _liveSession?.PausedPreview() is { } strip) DrawLiveStrip(strip);
    }

    private void ResizeLivePreview(object sender, SizeChangedEventArgs args) => RefreshPausedPreview();

    private void LiveWheel(object sender, PointerRoutedEventArgs args)
    {
        var p = args.GetCurrentPoint(LiveCanvas).Properties;
        if (_liveSession == null || p.IsHorizontalMouseWheel || p.MouseWheelDelta == 0) return;
        ZoomLive(-Math.Sign(p.MouseWheelDelta));
        args.Handled = true;
    }

    private void ResetLiveView(object sender, DoubleTappedRoutedEventArgs args) => ZoomLive(0);

    private void ToggleLiveHistory(object sender, RoutedEventArgs args)
    {
        if (LiveAll.IsChecked == true)
        {
            _liveSession?.ShowAll();
            RefreshPausedPreview();
        }
        else ZoomLive(0);
    }

    private void ZoomLive(int delta)
    {
        if (_liveSession is not { } session) return;
        if (delta == 0) session.ResetZoom();
        else session.Scale += delta;
        LiveAll.IsChecked = session.FullHistory;
        RefreshPausedPreview();
    }

    private void LiveZoom(object sender, RoutedEventArgs args)
    {
        if (_liveSession == null) return;
        string tag = (string)((Button)sender).Tag;
        ZoomLive(tag == "reset" ? 0 : tag == "in" ? -1 : 1);
    }

    private static string LiveDuration(double seconds) => seconds >= 86400 ? $"{(long)(seconds / 86400)} 天 {TimeSpan.FromSeconds(seconds):hh\\:mm\\:ss}" :
        seconds >= 60 ? TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\.fff") :
        seconds >= 1 ? $"{seconds:0.###} s" : seconds >= .001 ? $"{seconds * 1e3:0.###} ms" : $"{seconds * 1e6:0.###} µs";

    private void BeginLiveMetrics(RecordingPlan? plan, bool rolling)
    {
        _rollingPreview = rolling;
        _liveSecond = -1;
        LiveStats.Visibility = Visibility.Collapsed;
        LiveMetrics.Visibility = Visibility.Visible;
        LiveRemainingGroup.Visibility = ShowFlash(plan != null);
        LiveCapacityGroup.Visibility = ShowFlash(plan != null || rolling);
        LiveMetrics.ColumnDefinitions[1].Width = new(plan != null ? 1 : 0, GridUnitType.Star);
        LiveMetrics.ColumnDefinitions[4].Width = new(plan != null || rolling ? 1 : 0, GridUnitType.Star);
        LiveCountLabel.Text = rolling ? "跳变次数" : "已保存段数";
        LiveCapacityLabel.Text = rolling ? "跳变上限" : "可用空间";
        LiveElapsed.Text = "00:00:00";
        LiveRemaining.Text = "—";
        LiveSamples.Text = LiveCount.Text = "0";
        LiveCapacity.Text = rolling ? $"{LogicCapture.EdgeLimit:N0}" : "—";
        if (plan is { Samples: > 0 } || rolling)
        {
            SampleState.Visibility = Visibility.Collapsed;
            SampleProgress.Visibility = Visibility.Visible;
            SampleProgressLabel.Text = rolling ? "跳变用量 · 停止后查看全程" : "采集进度";
            SamplePercent.Text = "0.0%";
            SampleBar.Value = 0;
        }
        else SampleMessage("准备采集…");
    }

    private static void UpdateLiveText(TextBlock label, string value)
    {
        if (label.Text != value) label.Text = value;
    }

    private void ShowLiveFrame()
    {
        if (Interlocked.Exchange(ref _preview, null) is not { } state || _sampleStop == null ||
            _sampleStop.IsCancellationRequested || _liveSession is not { } session) return;
        var plan = session.Plan;
        string heading = plan != null ? "长时记录" : state.Waiting ? "等待触发" : _rollingPreview ? "实时滚动" : "采集中";
        if (LiveHeading.Text != heading)
        {
            LiveHeading.Text = heading;
            SampleNow.IsEnabled = state.Waiting;
            if (!_rollingPreview && plan is not { Samples: > 0 })
                SampleMessage(plan != null ? "不限时记录 · 手动停止后可回看全程" : heading);
        }

        // Preview frames can arrive many times a second. Keep all counters on
        // the same sample clock without throttling the trace or trigger changes.
        if (_liveSecond != state.ElapsedSeconds)
        {
            _liveSecond = state.ElapsedSeconds;
            UpdateLiveText(LiveElapsed, state.Elapsed);
            UpdateLiveText(LiveSamples, $"{state.Received:N0}");
            UpdateLiveText(LiveCount, $"{(_rollingPreview ? state.Edges : state.Saved):N0}");
            if (plan is { } recording)
            {
                UpdateLiveText(LiveRemaining, state.Remaining(recording.Samples));
                UpdateLiveText(LiveCapacity, RecordingPlan.Size(session.FreeBytes));
                UpdateLiveText(WaveStorage, $"已写入分段 {RecordingPlan.Size(session.SegmentBytes)}");
            }
            if (_rollingPreview || plan is { Samples: > 0 })
            {
                double progress = _rollingPreview ? SamplingView.Percent(state.Edges, LogicCapture.EdgeLimit) :
                    SamplingView.Percent(state.Received, plan!.Value.Samples);
                if (SampleBar.Value != progress)
                {
                    SampleBar.Value = progress;
                    SamplePercent.Text = $"{progress:F1}%";
                }
            }
        }
        DrawLiveStrip(state.Preview);
    }

    private void DrawLiveStrip(LiveStrip strip)
    {
        double span = strip.Span / (double)strip.Rate;
        UpdateLiveText(LiveSpan, strip.FullHistory && _sampleStop != null ? "滚轮缩放 · 双击复位" :
            (strip.FullHistory ? "全程 " : "视窗 ") + LiveDuration(span));
        if (LogicLayout.Visibility != Visibility.Visible || LiveCanvas.XamlRoot == null) return;

        const double top = 26;
        double left = strip.Pins.Any(_samplingNames.ContainsKey) ? Math.Clamp(LiveCanvas.ActualWidth * .2, 46, Axis) : 46;
        double width = LiveCanvas.ActualWidth - left - 4, height = LiveCanvas.ActualHeight - top;
        if (width < 20 || height < strip.Pins.Length * 6) return;
        LiveCanvas.Children.Clear();
        var ink = LiveStats.Foreground;
        double unit = span >= 1 ? 1 : span >= .001 ? 1e3 : 1e6;
        Mark(LiveCanvas, unit == 1 ? "s" : unit == 1e3 ? "ms" : "µs", 0, 1, left - 3, ink);
        double first = strip.First * unit / strip.Rate;
        double ideal = span * unit * 110 / width;
        double power = Math.Pow(10, Math.Floor(Math.Log10(ideal)));
        double step = power * (ideal <= power ? 1 : ideal <= 2 * power ? 2 : ideal <= 5 * power ? 5 : 10);
        int digits = Math.Max(0, -(int)Math.Floor(Math.Log10(step)));
        for (double tick = Math.Ceiling(first / step) * step; tick <= first + span * unit; tick += step)
        {
            double x = left + (tick - first) * width / (span * unit);
            Band(LiveCanvas, ink, x, 21, 1, height + 5, .18);
            if (x < left + 50 || x > left + width - 50) continue;
            Mark(LiveCanvas, tick.ToString("F" + digits), x - 52, 1, 104, ink, true);
        }
        var colors = new uint[strip.Pins.Length];
        for (int i = 0; i < strip.Pins.Length; i++)
        {
            int pin = strip.Pins[i];
            var brush = ChannelBrush(pin);
            var color = brush.Color;
            colors[i] = 0xff000000u | (uint)color.R << 16 | (uint)color.G << 8 | color.B;
            double h = height / strip.Pins.Length;
            if (h >= 14)
            {
                double y = top + h * (i + .5) - 8;
                var name = _samplingNames.GetValueOrDefault(pin);
                if (name != null && h >= 36)
                {
                    Mark(LiveCanvas, $"CH{pin}", 0, y - 9, left - 4, brush);
                    Mark(LiveCanvas, name, 0, y + 9, left - 4, ink);
                }
                else Mark(LiveCanvas, name == null ? $"CH{pin}" : $"CH{pin} · {name}", 0, y, left - 4, brush);
            }
            Band(LiveCanvas, ink, 0, top + i * h, left + width, 1, .12);
        }
        double scale = LiveCanvas.XamlRoot.RasterizationScale;
        int w = (int)Math.Round(width * scale), hpx = (int)Math.Round(height * scale);
        if (_liveImage.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != w || bitmap.PixelHeight != hpx)
            _liveImage.Source = bitmap = new WriteableBitmap(w, hpx);
        if (_livePixels.Length < w * hpx) _livePixels = new uint[w * hpx];
        var pixels = _livePixels.AsSpan(0, w * hpx);
        strip.Draw(pixels, w, Math.Max(1, (int)Math.Round(scale * 1.4)), colors);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(MemoryMarshal.AsBytes(pixels));
        bitmap.Invalidate();
        _liveImage.Width = w / scale;
        _liveImage.Height = hpx / scale;
        Shape(LiveCanvas, _liveImage, left, top);
        _shownStrip = strip;
        if (strip.End < strip.First + strip.Span)
            Band(LiveCanvas, ink, left + (strip.End - strip.First) * width / strip.Span, top, 1, height, .5);
    }
}
