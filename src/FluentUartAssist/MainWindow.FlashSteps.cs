using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private sealed record FlashCard(Button Button, CheckBox Include, FontIcon Icon, TextBlock Title, TextBlock Caption, ProgressBar Bar);
    private readonly Dictionary<MspStep, FlashCard> _stepCards = [];
    private MspStep _activeStep;
    private MspStep SelectedSteps => _stepCards.Aggregate(MspStep.None, (s, p) => p.Value.Include.IsChecked == true ? s | p.Key : s);

    private void BuildFlashSteps()
    {
        string[] symbols = ["\uE75C", "\uE721", "\uE896", "\uE73E", "\uE777"];
        for (int i = 0; i < MspWorkflow.Order.Length; i++)
        {
            var step = MspWorkflow.Order[i];
            string name = MspWorkflow.Label(step);
            var grid = new Grid { Height = 86 };
            var icon = new FontIcon { Glyph = symbols[i], FontSize = 21,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var tile = (Border)((DataTemplate)Root.Resources["FlashStepTile"]).LoadContent();
            tile.Child = icon;
            var title = new TextBlock { TextAlignment = TextAlignment.Center, Text = $"{i + 1}. {name}",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            var status = new TextBlock { FontSize = 12, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { title, status } };
            Grid.SetColumn(labels, 1);
            var content = new Grid
            {
                ColumnDefinitions = { new() { Width = GridLength.Auto }, new() },
                Children = { tile, labels }
            };
            var action = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(0), Tag = step.ToString(), Content = content };
            ToolTipService.SetToolTip(action, $"单独执行{name}");
            AutomationProperties.SetName(action, $"单独执行{name}");
            action.Click += FlashAction;
            var check = new CheckBox { MinWidth = 24, Width = 24, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right };
            AutomationProperties.SetName(check, $"自动流程包含{name}");
            ToolTipService.SetToolTip(check, "勾选后加入自动流程");
            check.Click += FlashOption;
            grid.SizeChanged += (_, e) =>
            {
                double width = e.NewSize.Width;
                bool tight = width < 148;
                tile.Width = tile.Height = width < 118 ? 25 : tight ? 32 : 42;
                tile.Margin = new Thickness(tight ? 4 : 10, 0, 0, 0);
                icon.FontSize = tight ? 17 : 21;
                title.FontSize = tight ? 13 : 14;
                labels.Margin = new Thickness(0, 0, tight ? 3 : 26, 0);
                check.Margin = new Thickness(0, tight ? -3 : 0, 4, 0);
            };
            var bar = new ProgressBar { Height = 4, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed,
                Margin = new Thickness(5, 0, 5, 1), IsHitTestVisible = false };
            grid.Children.Add(action); grid.Children.Add(check); grid.Children.Add(bar);
            Grid.SetColumn(grid, i);
            FlashSteps.Children.Add(grid);
            _stepCards.Add(step, new(action, check, icon, title, status, bar));
        }
        SetConnectionStyle(FlashStop, true);
    }

    private string StepName(MspStep step) => step == MspStep.Reset && _flashKind == FlashBackend.JFlash ? "启动" : MspWorkflow.Label(step);

    private void ConfigureStepNames(FlashBackend kind)
    {
        var reset = _stepCards[MspStep.Reset];
        reset.Title.Text = "5. " + StepName(MspStep.Reset);
        AutomationProperties.SetName(reset.Button, "单独执行" + StepName(MspStep.Reset));
        AutomationProperties.SetName(reset.Include, "自动流程包含" + StepName(MspStep.Reset));
        ToolTipService.SetToolTip(reset.Button, kind == FlashBackend.JFlash ? "启动应用" : "复位运行");
        ToolTipService.SetToolTip(_stepCards[MspStep.Erase].Button, kind switch
        {
            FlashBackend.Msp430 => "擦除选定区域",
            FlashBackend.JFlash => "J-Link Commander 按固件实际地址擦除扇区",
            _ => "擦除映像涉及的整个扇区"
        });
        ToolTipService.SetToolTip(_stepCards[MspStep.Write].Button, kind == FlashBackend.C2000 ?
            "TI 编程并内部校验，不执行擦除" : "仅写入，不执行擦除");
    }

    private void RenderDspMap(string model, C2000Image? image)
    {
        SectorMap.Children.Clear();
        SectorMap.ColumnDefinitions.Clear();
        int count = model == "F2806" ? 4 : 8;
        for (int i = 0; i < count; i++)
        {
            int n = count - 1 - i;
            char sector = (char)('A' + n);
            int address = 0x3F6000 - n * 0x2000;
            bool used = image?.Sectors.Contains(sector) == true;
            var tile = new Border { Height = 34, CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(32, 96, 128, 144)),
                Child = new TextBlock { Text = sector.ToString(), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas") } };
            if (used)
            {
                tile.Background = FlashInk("成功");
                ((TextBlock)tile.Child).Foreground = new SolidColorBrush(Root.ActualTheme == ElementTheme.Dark ?
                    Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
            }
            ToolTipService.SetToolTip(tile, $"扇区 {sector} · 0x{address:X} – 0x{address + 0x1fff:X}（字）");
            SectorMap.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(tile, i);
            SectorMap.Children.Add(tile);
        }
        SectorInfo.Text = image == null ? "拖入 OUT / ELF 查看占用扇区" : $"涉及 {image.Sectors} · 每扇区 8,192 字";
    }

    private void SetSteps(MspStep steps)
    {
        foreach (var (step, card) in _stepCards) card.Include.IsChecked = steps.HasFlag(step);
    }

    private SolidColorBrush FlashInk(string state)
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        return new SolidColorBrush(ColorOf(state switch
        {
            "完成" or "成功" => dark ? 0x63E3B2u : 0x057552u,
            "执行" => dark ? 0x8FBFFFu : 0x1461C8u,
            "错误" => dark ? 0xFFACA4u : 0xB42318u,
            _ => dark ? 0xC6CBD3u : 0x525D69u
        }));
    }

    private void ShowStep(MspStep step, string state, string label, int percent = -1)
    {
        var card = _stepCards[step];
        card.Caption.Text = label;
        ToolTipService.SetToolTip(card.Caption, label);
        card.Caption.Foreground = card.Icon.Foreground = FlashInk(state);
        card.Bar.Visibility = ShowFlash(percent >= 0);
        card.Bar.Value = Math.Max(0, percent);
        card.Bar.Foreground = FlashInk(state);
        if (percent >= 0 || state == "错误")
        {
            var color = FlashInk(state).Color;
            card.Button.BorderBrush = new SolidColorBrush(color);
            color.A = 21;
            card.Button.Background = new SolidColorBrush(color);
        }
        else
        {
            card.Button.ClearValue(Control.BackgroundProperty);
            card.Button.ClearValue(Control.BorderBrushProperty);
        }
    }

    private void RefreshFlashInk()
    {
        if (_flashKind == null) return;
        foreach (Grid row in FlashLog.Children)
            if (row.Children[1] is TextBlock level) level.Foreground = FlashInk(level.Text);
        foreach (var (step, card) in _stepCards)
        {
            string state = card.Caption.Text switch
            {
                "失败" => "错误", _ when card.Bar.Visibility == Visibility.Visible => card.Bar.Value >= 100 ? "成功" : "执行", _ => ""
            };
            ShowStep(step, state, card.Caption.Text, card.Bar.Visibility == Visibility.Visible ? (int)card.Bar.Value : -1);
        }
    }

    private void ResetStepStatus()
    {
        _activeStep = MspStep.None;
        foreach (var (step, card) in _stepCards)
            ShowStep(step, "", card.Include.IsChecked == true ? "等待" : "未勾选");
        FlashProgress.Value = 0;
        FlashPercent.Text = "0%";
    }

    private void UpdateFlashProgress(MspWorkflow flow, MspProgress p)
    {
        _activeStep = p.Step;
        var order = MspWorkflow.Order.Where(flow.Has).ToArray();
        int percent = (Array.IndexOf(order, p.Step) * 100 + p.Percent) / order.Length;
        FlashProgress.IsIndeterminate = false;
        FlashProgress.Value = percent;
        FlashPercent.Text = $"{percent}%";
        FlashStatus.Text = StepName(p.Step) + " · " + p.Percent + "%";
        bool done = p.Percent == 100;
        string elapsed = $"{p.Elapsed.TotalSeconds:F2} s";
        ShowStep(p.Step, done ? "成功" : "执行", done ? elapsed : $"执行 {p.Percent}%", p.Percent);
        if (p.Percent == 0) FlashLine(StepName(p.Step), "执行");
        if (done)
        {
            FlashLine($"{StepName(p.Step)}完成 · {elapsed}", "成功");
            _activeStep = MspStep.None;
        }
    }

    private void EnableFlash(bool enable)
    {
        FlashKind.IsEnabled = FlashId.IsEnabled = FlashRead.IsEnabled = DspChip.IsEnabled =
            JLinkDevice.IsEnabled = DspAdapter.IsEnabled = FlashDsp.IsEnabled = FlashDspProbe.IsEnabled =
            FlashStart.IsEnabled = FlashClear.IsEnabled = FlashOperations.IsEnabled = FlashSettingsLink.IsEnabled =
            FlashScope.IsEnabled = FlashFrom.IsEnabled = FlashTo.IsEnabled = FlashSettingsKind.IsEnabled =
            FlashBoth.IsEnabled = FlashJustApp.IsEnabled = FlashJustBoot.IsEnabled = enable;
        foreach (var card in _stepCards.Values) card.Include.IsEnabled = card.Button.IsEnabled = enable;
        FlashFiles.IsHitTestVisible = FlashSettings.IsHitTestVisible = enable;
        UseBoot.IsEnabled = UseApp.IsEnabled = AppBrowse.IsEnabled = BootBrowse.IsEnabled = enable;
        FlashAddress.IsReadOnly = FlashBootAddress.IsReadOnly = !enable;
        FlashStop.IsEnabled = !enable;
        FlashProgress.IsIndeterminate = !enable;
    }
}
