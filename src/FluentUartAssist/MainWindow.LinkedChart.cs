using FluentUartAssist.Core;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void DrawLinked(Brush ink, double right)
    {
        if (_timeline is not { } axis || _measuring is not { } trace) return;
        var chart = LinkedChart;
        chart.Children.Clear();
        double h = chart.ActualHeight;
        if (h < 36 || chart.ActualWidth < 180) return;

        double X(double sample) => Axis + (sample - _left) * WaveWidth / (_right - _left);
        var tone = TraceBrush(trace);
        string Value(double n) => Engineering(n, trace.Unit);
        string Cursor(long s) => axis.Marker(s) is int i ? Value(trace[i]) : "—";
        var region = axis.PowerRange(_a, _b);
        var selection = region is { } selected ? trace.Summarize(selected.First, selected.Last) : default;
        string cursors = $"A  {Cursor(_a)}    B  {Cursor(_b)}";
        string reading = cursors;
        if (selection.Valid > 0) reading += $"    均值  {Value(selection.Mean)}    均值线最大  {Value(selection.Max)}";
        else reading += "    选区无有效采样";
        LinkedReading.Text = chart.ActualWidth < 790 ? cursors : reading;
        if (!Equals(Microsoft.UI.Xaml.Controls.ToolTipService.GetToolTip(LinkedReading), reading))
            Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(LinkedReading, reading);
        double a = Math.Max(Axis, LogicX(_a)), b = Math.Min(right, LogicX(_b));
        Band(chart, LogicBrush(0), a, 0, b - a, h, .06);
        double leftEdge = Math.Clamp(X(axis.PowerPosition(0)), Axis, right);
        double rightEdge = Math.Clamp(X(axis.PowerPosition(axis.Count - 1)), Axis, right);
        Band(chart, ink, Axis, 0, leftEdge - Axis, h, .08);
        Band(chart, ink, rightEdge, 0, right - rightEdge, h, .08);
        double top = 9, bottom = h - 20;
        Band(chart, ink, Axis, top, WaveWidth, 1, .13);
        Band(chart, ink, Axis, bottom, WaveWidth, 1, .13);
        var range = axis.PowerRange(_left, _right);
        var stats = range is { } span ? trace.Summarize(span.First, span.Last) : default;
        if (range is { } window && stats.Valid > 0)
        {
            double low = stats.Min, high = stats.Max;
            if (PowerPeaks.IsChecked == true && trace.HasPeaks)
            {
                if (double.IsFinite(stats.PeakLow)) low = Math.Min(low, stats.PeakLow);
                if (double.IsFinite(stats.PeakHigh)) high = Math.Max(high, stats.PeakHigh);
            }
            Mark(chart, Value(high), 7, 0, Axis - 10, tone);
            Mark(chart, Value(low), 7, bottom - 9, Axis - 10, tone);
            if (h > 75) Mark(chart, "N6705", 7, (top + bottom) / 2 - 8, Axis - 10, ink);
            double x0 = Math.Clamp(X(axis.PowerPosition(window.First)), Axis, right);
            double x1 = Math.Clamp(X(axis.PowerPosition(window.Last)), Axis, right);
            if (high == low)
            {
                double pad = Math.Max(.000001, Math.Abs(high) * .05);
                high += pad;
                low -= pad;
            }
            if (window.First == window.Last)
            {
                double y = top + (high - stats.Min) / (high - low) * (bottom - top);
                Band(chart, tone, x0 - 2, y - 2, 4, 4, 1);
            }
            else
            {
                var area = new CurveArea(x0, top, x1 - x0, bottom - top, window.First, window.Last);
                DrawPowerLine(chart, trace, area, low, high, PowerPeaks.IsChecked == true && trace.HasPeaks, 1.6);
            }
        }
        else Mark(chart, "此时间段没有有效的电源采样点", Axis, (top + bottom) / 2 - 9, WaveWidth, ink, true);

        Mark(chart, "电源 / s", 7, h - 17, Axis - 10, ink);
        int ticks = Math.Max(1, (int)(WaveWidth / 136));
        for (int i = 0; i <= ticks; i++)
        {
            double fraction = i / (double)ticks;
            double x = Axis + fraction * WaveWidth;
            double seconds = axis.PowerSeconds(_left + (_right - _left) * fraction);
            if (seconds < 0 || seconds > (axis.Count - 1) * axis.Interval) continue;
            Band(chart, ink, x, 0, 1, bottom, .13);
            Mark(chart, seconds.ToString("G10"), Math.Clamp(x - 46, Axis, right - 92), h - 17, 92, ink, true);
        }
        double zero = X(axis.LogicSample(axis.Reference.PowerSeconds));
        if (zero >= Axis && zero <= right)
        {
            Band(chart, ink, zero, 0, 1, bottom, .7);
            Band(LogicPlot, ink, zero, 0, 1, LogicPlot.Height, .5);
            Band(LogicRuler, ink, zero - 3, 20, 7, 6, .9);
        }
        foreach (var (sample, tint) in new[] { (_a, 0), (_b, 3) })
        {
            if (sample >= _left && sample <= _right)
                Band(chart, LogicBrush(tint), LogicX(sample), 0, 1.5, bottom + 2, .95);
        }
    }
}
