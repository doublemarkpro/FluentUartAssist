using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

// Owned by a single decoder editor. Never applies changes to an active report.
internal sealed class LogicUartPanel : IDisposable
{
    private readonly LogicCapture _capture;
    private readonly LogicSeries? _series;
    private readonly LogicViewport _view;
    private readonly Func<(int Pin, bool Reverse, bool Reject)> _read;
    private readonly Action<LogicBus> _fill;
    private readonly Button _detect = new() { Content = "识别串口参数", Padding = new Thickness(10, 5, 10, 5) };
    private readonly TextBlock _message = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap,
        Opacity = .85, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _options = new() { Spacing = 4 };
    private CancellationTokenSource? _job;
    public StackPanel View { get; } = new() { Spacing = 4 };

    public LogicUartPanel(LogicCapture capture, Func<(int, bool, bool)> read, Action<LogicBus> fill,
        LogicSeries? series, LogicViewport view)
    {
        _capture = capture;
        _series = series;
        _view = view;
        _read = read;
        _fill = fill;
        var line = new Grid { ColumnSpacing = 10, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() } };
        Grid.SetColumn(_message, 1);
        line.Children.Add(_detect);
        line.Children.Add(_message);
        View.Children.Add(line);
        View.Children.Add(_options);
        _detect.Click += Detect;
        Reset();
    }

    public void Reset()
    {
        _job?.Cancel();
        _job = null;
        _options.Children.Clear();
        _detect.IsEnabled = true;
        _message.Text = "试算波特率、数据位、校验、停止位和极性。";
    }

    private async void Detect(object sender, RoutedEventArgs args)
    {
        Reset();
        var (pin, reverse, reject) = _read();
        if (pin < 0) { _message.Text = "请先选择串口通道。"; return; }
        if (_series == null && _capture.Channel(pin).Edges.Length == 0) { _message.Text = $"CH{pin} 无跳变，请更换通道。"; return; }
        using var job = _job = new CancellationTokenSource();
        _detect.IsEnabled = false;
        _message.Text = $"正在分析 CH{pin}…";
        try
        {
            var choices = await Task.Run(() =>
            {
                var waveform = _series?.ProbeInput(_view, pin, job.Token) ?? _capture;
                return LogicUartProbe.Suggest(waveform, pin, reverse, reject, job.Token);
            }, job.Token);
            if (_job != job) return;
            if (choices.Length == 0)
            {
                _message.Text = "没有可靠候选。请检查通道，采集更多不同字节或提高采样率。";
                return;
            }
            _message.Text = "点击候选填入。多种帧格式可能兼容，请核对后应用。";
            foreach (var choice in choices)
            {
                var row = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(10, 5, 10, 5),
                    Content = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap,
                        Text = $"{(choice.Bus.IsTrial(_capture.Rate) ? "试解" : _options.Children.Count == 0 ? "推荐" : "备选")}  {choice.Format}    ·    {choice.Symbols - choice.Errors}/{choice.Symbols} 字节通过检查" }
                };
                ToolTipService.SetToolTip(row, "基于前 2,048 次跳变，每组最多试解 160 字节。停止位与校验位通过不代表数据内容正确。");
                row.Click += (_, _) =>
                {
                    if (_read() != (pin, reverse, reject)) { Reset(); return; }
                    _fill(choice.Bus);
                    _options.Children.Clear();
                    _message.Text = $"已填入 {choice.Format}，点击「应用并解析」生效。";
                };
                _options.Children.Add(row);
            }
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception ex) { if (_job == job) _message.Text = "识别失败。" + ex.Message; }
        finally
        {
            if (_job == job) { _job = null; _detect.IsEnabled = true; }
        }
    }

    public void Dispose()
    {
        _job?.Cancel();
        _job = null;
        _detect.Click -= Detect;
    }
}
