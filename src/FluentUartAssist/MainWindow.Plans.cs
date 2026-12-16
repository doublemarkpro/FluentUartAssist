using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed class PlanRow(CommandSpec command, int index, bool reply, bool enabled)
{
    public CommandSpec Command { get; } = command;
    public string Number => index.ToString("D2");
    public bool? Enabled { get; set; } = enabled;
    public int Span => reply ? 2 : 1;
    public Visibility BatchVisibility => reply ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ReplyVisibility => reply ? Visibility.Visible : Visibility.Collapsed;
    public string Preview => $"{Command.Name}  ·  {Options}\n{Details}";
    public string Format => Command.Format == WireFormat.Hex ? "HEX" : Command.Encoding == Charset.Gbk ? "GBK" : "UTF-8";
    public string Delay => Command.DelayMs == 0 ? "默认" : $"{Command.DelayMs} ms";
    public string Repeat => $"×{Command.RepeatCount}";
    public string Options => reply ? Format : $"{Format}  {Delay}  {Repeat}";

    public double FormatWidth { get; private set; }
    public double DelayWidth { get; private set; }
    public double RepeatWidth { get; private set; }

    // Measure once per list, including rows that have not been realized by the ListView.
    public static void AlignColumns(PlanRow[] rows, TextBlock ruler)
    {
        if (rows.Length == 0) return;
        double Width(string text)
        {
            ruler.Text = text;
            ruler.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(ruler.DesiredSize.Width);
        }
        double format = Width("UTF-8");
        double delay = Math.Max(Width("默认"), Width(rows.MaxBy(r => r.Command.DelayMs)!.Delay));
        double repeat = Width(rows.MaxBy(r => r.Command.RepeatCount)!.Repeat);
        foreach (var row in rows)
        {
            row.FormatWidth = format;
            row.DelayWidth = delay;
            row.RepeatWidth = repeat;
        }
    }

    public string Details
    {
        get
        {
            static string Brief(string text) => (text.Length > 140 ? text[..140] + "…" : text).ReplaceLineEndings(" ");
            return (reply ? Brief(Command.Trigger) + "  →  " : "") + Brief(Command.Payload);
        }
    }
}

public sealed partial class MainWindow
{
    private readonly CommandPlan _batchPlan = new(false), _replyPlan = new(true);
    private CommandSpec[] _runningBatch = [], _runningRules = [];
    private bool _buildingPlan;
    private bool ReplyPage => _tool == ToolPane.Answer;
    private CommandPlan CurrentPlan => ReplyPage ? _replyPlan : _batchPlan;
    private bool PlanRunning => ReplyPage ? _answer != null : _tool == ToolPane.Batch && _job != null && _jobName == "批量";

    private void SynchronizePlans(List<CommandSpec> library)
    {
        _batchPlan.Synchronize(_commands, library);
        _replyPlan.Synchronize(_commands, library);
    }

    private void BuildPlan(string? group = null)
    {
        _buildingPlan = true;
        var plan = CurrentPlan;
        if (group != null) plan.Group = plan.Groups.Contains(group) ? group : null;
        PlanNew.Content = ReplyPage ? "＋ 新建规则" : "＋ 新建指令";
        BatchOptions.Visibility = ReplyPage ? Visibility.Collapsed : Visibility.Visible;
        AnswerDelay.Visibility = ReplyPage ? Visibility.Visible : Visibility.Collapsed;
        string[] groups = PlanRunning ? ["正在执行的指令"] : ["全部分组", .. plan.Groups];
        PlanGroup.ItemsSource = groups;
        PlanGroup.SelectedIndex = PlanRunning || plan.Group == null ? 0 : Array.IndexOf(groups, plan.Group);
        var items = PlanRunning ? (ReplyPage ? _runningRules : _runningBatch) : plan.Visible;
        var rows = items.Select((c, i) => new PlanRow(c, i + 1, ReplyPage, PlanRunning || plan.IsEnabled(c))).ToArray();
        PlanRow.AlignColumns(rows, new TextBlock { Style = (Style)Root.Resources["Caption"] });
        PlanList.ItemsSource = rows;
        PlanEmpty.Visibility = rows.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        PlanEmpty.Text = ReplyPage ? "新建规则，填写匹配内容和应答数据。" : "从指令库添加发送内容。";
        _buildingPlan = false;
        UpdatePlan();
    }

    private void PlanGroupChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_buildingPlan || PlanRunning || !_toolsReady) return;
        CurrentPlan.Group = PlanGroup.SelectedIndex <= 0 ? null : PlanGroup.SelectedItem as string;
        BuildPlan();
    }

    private void PlanSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_buildingPlan && _toolsReady) UpdatePlan();
    }

    private void SelectPlanRow(CommandSpec command)
    {
        var row = PlanList.Items.OfType<PlanRow>().FirstOrDefault(r => ReferenceEquals(r.Command, command));
        if (row == null) return;
        PlanList.SelectedItem = row;
        PlanList.ScrollIntoView(row);
    }

    private void SelectPlanCommand(object sender, RoutedEventArgs args)
    {
        if (PlanRunning || sender is not CheckBox { DataContext: PlanRow row } box) return;
        row.Enabled = box.IsChecked == true;
        CurrentPlan.SetEnabled(row.Command, row.Enabled == true);
        PlanList.SelectedItem = row;
        UpdatePlan();
    }

    private void TogglePlanAll(object sender, RoutedEventArgs args)
    {
        if (PlanRunning) return;
        foreach (var item in CurrentPlan.Visible) CurrentPlan.SetEnabled(item, PlanAll.IsChecked == true);
        BuildPlan();
    }

    private void MovePlanUp(object sender, RoutedEventArgs args) => MovePlan(-1);
    private void MovePlanDown(object sender, RoutedEventArgs args) => MovePlan(1);
    private void MovePlan(int delta)
    {
        if (PlanRunning || PlanList.SelectedItem is not PlanRow row) return;
        CurrentPlan.Move(row.Command, delta);
        BuildPlan();
        SelectPlanRow(row.Command);
    }

    private async void NewPlanCommand(object sender, RoutedEventArgs args)
    {
        if (PlanRunning) return;
        var seed = CurrentCommand() with { Name = ReplyPage ? "新规则" : "新指令" };
        await EditCommand(seed, requireTrigger: ReplyPage, initialGroup: CurrentPlan.Group ?? (ReplyPage ? "应答" : "常用"));
    }

    private async void EditPlanCommand(object sender, RoutedEventArgs args)
    {
        if (!PlanRunning && PlanList.SelectedItem is PlanRow row)
            await EditCommand(row.Command, _commands.FindIndex(c => ReferenceEquals(c, row.Command)), ReplyPage);
    }

    private async void DeletePlanCommand(object sender, RoutedEventArgs args)
    {
        if (PlanRunning || PlanList.SelectedItem is not PlanRow row) return;
        var confirm = Dialog("从指令库删除", $"将从所有窗口的快捷指令、批量发送和应答列表中删除「{row.Command.Name}」。已启动的任务保持原内容。", "删除");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        var copy = _commands.ToList();
        int index = copy.FindIndex(c => ReferenceEquals(c, row.Command));
        if (index < 0) { Notify("指令已变更，请重新选择。"); return; }
        copy.RemoveAt(index);
        SaveLibrary(copy);
    }

    private static bool ValidNumber(NumberBox input) => double.IsInteger(input.Value)
        && input.Value >= input.Minimum && input.Value <= input.Maximum;

    private void UpdatePlan()
    {
        if (!_toolsReady || _buildingPlan || _tool is not (ToolPane.Batch or ToolPane.Answer)) return;
        int i = PlanList.SelectedIndex, total = PlanList.Items.Count;
        bool active = PlanRunning;
        PlanEdit.IsEnabled = PlanDelete.IsEnabled = !active && i >= 0;
        PlanUp.IsEnabled = !active && i > 0;
        PlanDown.IsEnabled = !active && i >= 0 && i + 1 < total;
        PlanList.IsEnabled = PlanGroup.IsEnabled = PlanNew.IsEnabled =
            AnswerDelay.IsEnabled = BatchDelay.IsEnabled = BatchLoops.IsEnabled = !active;
        PlanAll.IsEnabled = !active && total > 0;
        var selected = CurrentPlan.Snapshot();
        PlanAll.IsChecked = total > 0 && (active || selected.Length == total);
        PlanStart.Content = ReplyPage ? active ? "停止自动应答" : "启动自动应答" : active ? "停止批量发送" : "开始批量发送";
        PlanStart.IsEnabled = active || CanSend && _answer == null && selected.Length > 0;
        if (active) { ShowPlanProgress(); return; }
        string hint = ReplyPage ? "从上到下匹配，每 100 ms 最多应答一次。" : "按列表顺序发送，单条间隔优先。";
        if (_session == null) hint = "连接串口或本地回环后可启动。";
        else if (_answer != null || _job != null) hint = "请先停止当前自动任务。";
        PlanStatus.Text = $"已选 {selected.Length} / {total}  ·  {hint}";
    }

    private void ShowPlanProgress()
    {
        string status = ReplyPage ? $"已启用 {_runningRules.Length} 条规则  ·  已应答 {_answer?.ReplyCount ?? 0:N0} 次"
            : "批量发送中  ·  " + _progress;
        if (PlanStatus.Text != status) PlanStatus.Text = status;
    }

    private async void RunPlan(object sender, RoutedEventArgs args)
    {
        if (PlanRunning)
        {
            if (ReplyPage) await StopAnswer();
            else _job?.Cancel();
            return;
        }
        if (!CanSend || _session is not { } session || _answer != null) return;
        var selected = CurrentPlan.Snapshot();
        if (selected.Length == 0) return;
        if (ReplyPage)
        {
            if (!ValidNumber(AnswerDelay)) { Notify("请填写有效的应答延时。"); return; }
            try
            {
                _answer = LogConsumer.Reply(_vm.Log, session, selected, (int)AnswerDelay.Value);
                _runningRules = selected;
                BuildPlan();
                UpdateSend();
            }
            catch (ArgumentException ex) { Notify(ex.Message); }
            return;
        }
        if (!ValidNumber(BatchDelay) || !ValidNumber(BatchLoops)) { Notify("请填写有效的间隔和循环次数。"); return; }
        int loops = (int)BatchLoops.Value, delay = (int)BatchDelay.Value;
        _runningBatch = selected;
        await RunJob("批量", (s, token) =>
        {
            BuildPlan();
            return Transfer.BatchAsync(s, selected, loops, delay, Progress, token);
        });
        _runningBatch = [];
        if (!_closed && _tool == ToolPane.Batch) BuildPlan();
    }
}
