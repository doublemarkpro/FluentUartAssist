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
    private PlanEditor _batchEditor = null!, _replyEditor = null!;
    private PlanEditor Editor(ToolPane pane) => pane == ToolPane.Answer ? _replyEditor : _batchEditor;

    private void SelectPlanCommand(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext: PlanRow row })
            (row.ReplyVisibility == Visibility.Visible ? _replyEditor : _batchEditor).SelectPlanCommand(sender, args);
    }

    private static bool ValidNumber(NumberBox input) => double.IsInteger(input.Value)
        && input.Value >= input.Minimum && input.Value <= input.Maximum;

    private void SynchronizePlans(List<CommandSpec> library)
    {
        _batchPlan.Synchronize(_commands, library);
        _replyPlan.Synchronize(_commands, library);
    }

    // Both plans share the command library and serial transport, but own their controls and selection.
    private sealed class PlanEditor
    {
        private readonly MainWindow owner;
        internal Grid Page { get; }
        private readonly ComboBox PlanGroup;
        private readonly Button PlanNew;
        private readonly CheckBox PlanAll;
        private readonly Button PlanUp;
        private readonly Button PlanDown;
        private readonly Button PlanEdit;
        private readonly Button PlanDelete;
        private readonly ListView PlanList;
        private readonly TextBlock PlanEmpty;
        private readonly Grid BatchOptions;
        private readonly NumberBox BatchDelay;
        private readonly NumberBox BatchLoops;
        private readonly NumberBox AnswerDelay;
        private readonly TextBlock PlanStatus;
        private readonly Button PlanStart;

        internal PlanEditor(MainWindow host, bool reply)
        {
            owner = host;
            ReplyPage = reply;
            Page = (Grid)((DataTemplate)host.Root.Resources["PlanTemplate"]).LoadContent();
            PlanGroup = (ComboBox)Page.FindName(nameof(PlanGroup));
            PlanNew = (Button)Page.FindName(nameof(PlanNew));
            PlanAll = (CheckBox)Page.FindName(nameof(PlanAll));
            PlanUp = (Button)Page.FindName(nameof(PlanUp));
            PlanDown = (Button)Page.FindName(nameof(PlanDown));
            PlanEdit = (Button)Page.FindName(nameof(PlanEdit));
            PlanDelete = (Button)Page.FindName(nameof(PlanDelete));
            PlanList = (ListView)Page.FindName(nameof(PlanList));
            PlanEmpty = (TextBlock)Page.FindName(nameof(PlanEmpty));
            BatchOptions = (Grid)Page.FindName(nameof(BatchOptions));
            BatchDelay = (NumberBox)Page.FindName(nameof(BatchDelay));
            BatchLoops = (NumberBox)Page.FindName(nameof(BatchLoops));
            AnswerDelay = (NumberBox)Page.FindName(nameof(AnswerDelay));
            PlanStatus = (TextBlock)Page.FindName(nameof(PlanStatus));
            PlanStart = (Button)Page.FindName(nameof(PlanStart));
            PlanGroup.SelectionChanged += PlanGroupChanged;
            PlanList.SelectionChanged += PlanSelectionChanged;
            PlanNew.Click += NewPlanCommand;
            PlanAll.Click += TogglePlanAll;
            PlanUp.Click += MovePlanUp;
            PlanDown.Click += MovePlanDown;
            PlanEdit.Click += EditPlanCommand;
            PlanDelete.Click += DeletePlanCommand;
            PlanStart.Click += RunPlan;
            host.Dock.Children.Add(Page);
        }

        private bool _buildingPlan;
        private bool ReplyPage { get; }
        private CommandPlan CurrentPlan => ReplyPage ? owner._replyPlan : owner._batchPlan;
        internal bool PlanRunning => ReplyPage ? owner._answer != null : owner._job != null && owner._jobName == "批量";

        internal void BuildPlan(string? group = null)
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
            var items = PlanRunning ? (ReplyPage ? owner._runningRules : owner._runningBatch) : plan.Visible;
            var rows = items.Select((c, i) => new PlanRow(c, i + 1, ReplyPage, PlanRunning || plan.IsEnabled(c))).ToArray();
            PlanRow.AlignColumns(rows, new TextBlock { Style = (Style)owner.Root.Resources["Caption"] });
            PlanList.ItemsSource = rows;
            PlanEmpty.Visibility = rows.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            PlanEmpty.Text = ReplyPage ? "新建规则，填写匹配内容和应答数据。" : "从指令库添加发送内容。";
            _buildingPlan = false;
            UpdatePlan();
        }

        private void PlanGroupChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_buildingPlan || PlanRunning || !owner._toolsReady) return;
            CurrentPlan.Group = PlanGroup.SelectedIndex <= 0 ? null : PlanGroup.SelectedItem as string;
            BuildPlan();
        }

        private void PlanSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (!_buildingPlan && owner._toolsReady) UpdatePlan();
        }

        internal void SelectPlanRow(CommandSpec command)
        {
            var row = PlanList.Items.OfType<PlanRow>().FirstOrDefault(r => ReferenceEquals(r.Command, command));
            if (row == null) return;
            PlanList.SelectedItem = row;
            PlanList.ScrollIntoView(row);
        }

        internal void SelectPlanCommand(object sender, RoutedEventArgs args)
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
            var seed = owner.CurrentCommand() with { Name = ReplyPage ? "新规则" : "新指令" };
            await owner.EditCommand(seed, requireTrigger: ReplyPage, initialGroup: CurrentPlan.Group ?? (ReplyPage ? "应答" : "常用"));
        }

        private async void EditPlanCommand(object sender, RoutedEventArgs args)
        {
            if (!PlanRunning && PlanList.SelectedItem is PlanRow row)
                await owner.EditCommand(row.Command, owner._commands.FindIndex(c => ReferenceEquals(c, row.Command)), ReplyPage);
        }

        private async void DeletePlanCommand(object sender, RoutedEventArgs args)
        {
            if (PlanRunning || PlanList.SelectedItem is not PlanRow row) return;
            var confirm = owner.Dialog("从指令库删除", $"将从所有窗口的快捷指令、批量发送和应答列表中删除「{row.Command.Name}」。已启动的任务保持原内容。", "删除");
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            var copy = owner._commands.ToList();
            int index = copy.FindIndex(c => ReferenceEquals(c, row.Command));
            if (index < 0) { owner.Notify("指令已变更，请重新选择。"); return; }
            copy.RemoveAt(index);
            owner.SaveLibrary(copy);
        }

        internal void UpdatePlan()
        {
            if (!owner._toolsReady || _buildingPlan || Page.Visibility != Visibility.Visible) return;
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
            PlanStart.IsEnabled = active || owner.CanSend && owner._answer == null && selected.Length > 0;
            if (active) { ShowPlanProgress(); return; }
            string hint = ReplyPage ? "从上到下匹配，每 100 ms 最多应答一次。" : "按列表顺序发送，单条间隔优先。";
            if (owner._session == null) hint = "连接串口或本地回环后可启动。";
            else if (owner._answer != null || owner._job != null) hint = "请先停止当前自动任务。";
            PlanStatus.Text = $"已选 {selected.Length} / {total}  ·  {hint}";
        }

        internal void ShowPlanProgress()
        {
            string status = ReplyPage ? $"已启用 {owner._runningRules.Length} 条规则  ·  已应答 {owner._answer?.ReplyCount ?? 0:N0} 次"
                : "批量发送中  ·  " + owner._progress;
            if (PlanStatus.Text != status) PlanStatus.Text = status;
        }

        private async void RunPlan(object sender, RoutedEventArgs args)
        {
            if (PlanRunning)
            {
                if (ReplyPage) await owner.StopAnswer();
                else owner._job?.Cancel();
                return;
            }
            if (!owner.CanSend || owner._session is not { } session || owner._answer != null) return;
            var selected = CurrentPlan.Snapshot();
            if (selected.Length == 0) return;
            if (ReplyPage)
            {
                if (!ValidNumber(AnswerDelay)) { owner.Notify("请填写有效的应答延时。"); return; }
                try
                {
                    owner._answer = LogConsumer.Reply(owner._vm.Log, session, selected, (int)AnswerDelay.Value);
                    owner._runningRules = selected;
                    BuildPlan();
                    owner.UpdateSend();
                }
                catch (ArgumentException ex) { owner.Notify(ex.Message); }
                return;
            }
            if (!ValidNumber(BatchDelay) || !ValidNumber(BatchLoops)) { owner.Notify("请填写有效的间隔和循环次数。"); return; }
            int loops = (int)BatchLoops.Value, delay = (int)BatchDelay.Value;
            owner._runningBatch = selected;
            await owner.RunJob("批量", (s, token) =>
            {
                BuildPlan();
                return Transfer.BatchAsync(s, selected, loops, delay, owner.Progress, token);
            });
            owner._runningBatch = [];
            if (!owner._closed) BuildPlan();
        }
    }
}
