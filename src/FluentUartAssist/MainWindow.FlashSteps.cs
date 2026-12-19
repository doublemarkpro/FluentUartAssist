using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private sealed record FlashCard(Button Button, CheckBox Include, FontIcon Icon, TextBlock Caption, ProgressBar Bar);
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
            var icon = new FontIcon { Glyph = symbols[i], FontSize = 21 };
            var title = new TextBlock { Text = $"{i + 1}. {name}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            var status = new TextBlock { FontSize = 12 };
            var labels = new StackPanel { Spacing = 4, Children = { title, status } };
            var content = new StackPanel { Spacing = 10, Orientation = Orientation.Horizontal, Children = { icon, labels } };
            var action = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(4, 12, 4, 2), Tag = step.ToString(), Content = content };
            ToolTipService.SetToolTip(action, $"单独执行{name}");
            AutomationProperties.SetName(action, $"单独执行{name}");
            action.Click += FlashAction;
            var check = new CheckBox { MinWidth = 24, Width = 24, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right };
            AutomationProperties.SetName(check, $"自动流程包含{name}");
            ToolTipService.SetToolTip(check, "勾选后加入自动流程");
            check.Click += FlashOption;
            var bar = new ProgressBar { Height = 4, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed,
                Margin = new Thickness(5, 0, 5, 1), IsHitTestVisible = false };
            grid.Children.Add(action); grid.Children.Add(check); grid.Children.Add(bar);
            Grid.SetColumn(grid, i);
            FlashSteps.Children.Add(grid);
            _stepCards.Add(step, new(action, check, icon, status, bar));
        }
        SetConnectionStyle(FlashStop, true);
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
        FlashStatus.Text = MspWorkflow.Label(p.Step) + " · " + p.Percent + "%";
        bool done = p.Percent == 100;
        string elapsed = $"{p.Elapsed.TotalSeconds:F2} s";
        ShowStep(p.Step, done ? "成功" : "执行", done ? elapsed : $"执行 {p.Percent}%", p.Percent);
        if (p.Percent == 0) FlashLine(MspWorkflow.Label(p.Step), "执行");
        if (done)
        {
            FlashLine($"{MspWorkflow.Label(p.Step)}完成 · {elapsed}", "成功");
            _activeStep = MspStep.None;
        }
    }

    private void EnableFlash(bool enable)
    {
        FlashKind.IsEnabled = FlashId.IsEnabled = FlashRead.IsEnabled = FlashVerify.IsEnabled = FlashRun.IsEnabled =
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
