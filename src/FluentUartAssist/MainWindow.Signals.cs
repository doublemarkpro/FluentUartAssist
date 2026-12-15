using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private async void RestartSimulated()
    {
        int id = CurrentUnit.Unit;
        var ask = Dialog("模拟设备重启", $"恢复站 {id} 开始监听时的数据并重新计时，保留当前规则。", "重启");
        ask.DefaultButton = ContentDialogButton.Close;
        if (await ask.ShowAsync() != ContentDialogResult.Primary || _closed || _slave == null) return;
        _bank.Restart(id);
        RenderSlave();
    }

    private async void EditSignal(object sender, RoutedEventArgs args)
    {
        if (SlaveRows.SelectedIndex < 0 || AreaIndex >= 4) return;
        int area = AreaIndex, address = _firstCell + SlaveRows.SelectedIndex;
        var unit = CurrentUnit;
        var s = unit.Signals.FirstOrDefault(s => s.Area == area && s.Address == address)
            ?? new(area, address, SignalShape.Hold, 0, area < 2 ? 1 : 65535, 1000, 1, unit.Areas[area].Start, "x", []);
        var kind = OptionsBox("生成方式", ["保持手动或主站写入值", "固定最小值", "范围随机", "随机游走", "正弦波", "方波", "三角波",
            "递增至上限", "递减至下限", "循环计数", "其他地址计算", "CSV 循环回放", "周期突变"], (int)s.Shape);
        var min = InputBox("最小值", s.Min);
        var max = InputBox("最大值", s.Max);
        var period = InputBox("间隔或周期 (ms)", s.Period);
        var step = InputBox("步长", s.Step);
        var source = InputBox("同区源地址 x", s.Source);
        var expression = InputBox("计算公式", s.Expression, 160);
        var formula = FormLine(source, expression);
        var samples = s.Samples;
        var csv = new Button { Content = $"导入 CSV（末列整数，已有 {samples.Length} 项）" };
        var numbers = FormLine(min, max, period, step);
        var hint = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = Dialog($"站 {unit.Unit} · {AreaNames[area]} · {address}", new StackPanel
        {
            Width = 415, Spacing = 10, Children = { kind, numbers, formula, csv, hint, error }
        }, "应用");
        void Update()
        {
            var shape = (SignalShape)kind.SelectedIndex;
            numbers.Visibility = shape == SignalShape.Hold ? Visibility.Collapsed : Visibility.Visible;
            formula.Visibility = shape == SignalShape.Formula ? Visibility.Visible : Visibility.Collapsed;
            csv.Visibility = shape == SignalShape.Replay ? Visibility.Visible : Visibility.Collapsed;
            step.IsEnabled = shape is SignalShape.Up or SignalShape.Down or SignalShape.Counter or SignalShape.Walk;
            hint.Text = shape == SignalShape.Hold ? "移除当前地址的生成规则，保留现值。" :
                "监听时按原始整数生成。波形使用完整周期，其他模式使用更新间隔。结果限制在设定范围内。";
        }
        kind.SelectionChanged += (_, _) => Update();
        csv.Click += async (_, _) =>
        {
            try
            {
                if (await PickOpen(".csv") is not string path) return;
                if (new FileInfo(path).Length > 2_000_000) throw new ArgumentException("CSV 应小于 2 MB。");
                samples = SlaveSignal.ReadSamples(await File.ReadAllTextAsync(path));
                csv.Content = $"重新导入 CSV（已有 {samples.Length} 项）";
                error.Text = "";
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        Update();
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try
            {
                var shape = (SignalShape)kind.SelectedIndex;
                var next = shape == SignalShape.Hold ? s with { Shape = shape } : new SlaveSignal(area, address, shape,
                    PollGroup.Parse(min.Text, "最小值"), PollGroup.Parse(max.Text, "最大值"), PollGroup.Parse(period.Text, "间隔"),
                    step.IsEnabled ? PollGroup.Parse(step.Text, "步长") : 1,
                    shape == SignalShape.Formula ? PollGroup.Parse(source.Text, "源地址") : 0,
                    expression.Text, shape == SignalShape.Replay ? samples : []);
                _bank.SetSignal(unit.Unit, next);
            }
            catch (ArgumentException ex) { error.Text = ex.Message; e.Cancel = true; }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
        _units = _bank.Snapshot().Stations;
        SaveSlave();
        RenderSlave();
    }
}
