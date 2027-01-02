using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private FrameworkElement TunePage()
    {
        tuneRevision = tune.Revision;
        var modes = Segments(["模拟", "实机"], tuneReal ? 1 : 0, i =>
        {
            if (tuneActive || !TuneIdle || (i == 1) == tuneReal) return;
            tuneReal = i == 1;
            tune = new();
            tuneName = tuneDraft = tuneNote = tuneOrigin = error = "";
            Render();
        });
        modes.IsHitTestVisible = !tuneActive && TuneIdle;
        modes.Opacity = modes.IsHitTestVisible ? 1 : .7;
        var toggle = Allow(Btn(tuneActive ? "停止接收" : "开始接收", () =>
        {
            if (tuneActive) StopTune("已停止调参接收。旁路监听状态保持不变。");
            else StartTune();
        }, tuneActive ? "\uE71A" : "\uE768", tuneActive ? "" : "blue"), TuneIdle && (tuneActive || !tuneReal || listening));
        var tools = H(6, modes, toggle, Allow(Btn("导出", ExportTune, "\uE74E"), TuneIdle && TuneHasData));
        var title = H(8, T("实时调参", 17, true), Badge("@LY1"),
            tuneActive ? Live("接收中") : Badge(TuneHasData ? "已冻结" : "待接收", Muted, Bg));
        var head = V(7, tight ? V(8, title, tools) : Between(title, tools));
        if (tuneOrigin != "") head.Children.Add(Wrap(tuneOrigin, 13));
        if (tuneReal && !tuneActive && !listening)
            head.Children.Add(Between(Wrap("先开启 UART / RTT 旁路监听，再接收参数。", 13),
                Link("打开旁路", () => { page = 3; nextRadio = 0; Render(); })));
        if (tuneNote != "") head.Children.Add(Wrap(tuneNote, 13, Gold));
        if (tune.Feedback != "") head.Children.Add(Wrap(tune.Feedback, 13,
            tune.Result == LyLinkTuneResult.Matched ? Green : Gold));
        var pageBox = V(10, Panel(head, 13));
        if (tune.Values.Count == 0)
        {
            var empty = V(11, Center(I("\uE9E9", 28, Blue)),
                Center(T(tuneActive ? "等待新的参数行" : "按名称观察和调整参数", 17, true)),
                Center(Wrap("目标发送 LF 或 CRLF 结尾的文本。无范围为只读，带有效上下限才可编辑。", 13)),
                Center(Box(V(5, Mono("@LY1,V,speed,572", 14, Muted), Mono("@LY1,V,setpoint,600,0,2000", 14, Blue)), Bg, 14)),
                Center(Wrap("最多 32 个参数，3 秒无更新即过期。仅在可信调试链路上授权写入。", 13)));
            pageBox.Children.Add(Panel(empty, 24));
            return pageBox;
        }

        var values = tune.Values.ToArray();
        if (tune.Get(tuneName) == null)
        {
            tuneName = (values.FirstOrDefault(x => x.Writable) ?? values[0]).Name;
            tuneDraft = "";
            tunePageIndex = Array.FindIndex(values, v => v.Name == tuneName) / 8;
        }
        var count = Small("");
        var list = V(6, Between(T("参数", 15, true), count), Rule());
        refresh.Add(() => count.Text = $"{tune.Values.Count} / 32   ·   {tune.Count:N0} 次上报   ·   {tune.Rejected:N0} 条忽略");
        foreach (var value in values.Skip(8 * tunePageIndex).Take(8))
        {
            var name = value.Name;
            var number = Mono("", 14);
            var status = Small("");
            var badge = T(value.Writable ? "可调" : "只读", 12, true, value.Writable ? Green : Muted);
            var button = Allow(Btn("", () =>
            {
                tuneName = name;
                tuneDraft = "";
                Render();
            }, "", "flat", name), TuneIdle);
            button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Height = 40;
            button.Content = Cols((1.65, T(name, 14, true, name == tuneName ? Blue : Ink)), (1.04, number),
                (.56, badge), (.8, status));
            if (name == tuneName) button.Background = B(Soft);
            refresh.Add(() =>
            {
                var item = tune.Get(name);
                long now = Environment.TickCount64;
                number.Text = item?.Value.ToString() ?? "—";
                bool fresh = item?.Fresh(now) == true;
                status.Text = !tuneActive ? "已冻结" : !fresh ? "已过期" : $"{now - item!.Updated} ms";
                status.Foreground = B(tuneActive && !fresh ? Gold : Muted);
            });
            list.Children.Add(button);
        }
        if (values.Length > 8)
        {
            void Turn(int delta)
            {
                if (!TuneIdle) return;
                tunePageIndex = Math.Clamp(tunePageIndex + delta, 0, (values.Length - 1) / 8);
                tuneName = values[8 * tunePageIndex].Name;
                tuneDraft = "";
                Render();
            }
            list.Children.Add(Between(Small($"第 {tunePageIndex + 1} / {(values.Length + 7) / 8} 页"),
                H(5, Btn("上一页", () => Turn(-1), "", "flat"), Btn("下一页", () => Turn(1), "", "flat"))));
        }
        var editor = TuneEditor(tune.Get(tuneName)!);
        pageBox.Children.Add(tight ? V(10, Panel(list, 13), editor) : Cols((1.23, Anchor(Panel(list, 13), 0, 0, 10)), (1, editor)));
        pageBox.Children.Add(Wrap("记录保留最近 4096 次上报。调参只发送参数名和整数值，目标程序仍须自行检查权限与范围。", 12));
        return pageBox;
    }

    private FrameworkElement TuneEditor(LyLinkTuneValue selected)
    {
        var actual = Mono("", 22, Blue);
        var box = V(9, T(selected.Name, 16, true), Small("目标当前值"), actual, Rule(),
            T("允许范围   " + selected.Range, 13, true, selected.Writable ? Green : Muted));
        refresh.Add(() => actual.Text = tune.Get(selected.Name)?.Value.ToString() ?? "—");
        if (!selected.Writable || !tuneActive)
        {
            box.Children.Add(Wrap(!tuneActive ? "接收停止后不能写入。重新接收将开启新会话。" :
                "未声明有效范围，或当前值不在范围内。请在目标端检查配置。", 13));
            return Panel(box, 15);
        }

        int lo = selected.Minimum!.Value, hi = selected.Maximum!.Value;
        int initial = int.TryParse(tuneDraft, out int draft) && draft >= lo && draft <= hi ? draft : selected.Value;
        if (tuneDraft.Length == 0) tuneDraft = initial.ToString();
        var slider = new Slider { Minimum = lo, Maximum = hi, Value = initial, StepFrequency = 1, IsThumbToolTipEnabled = true };
        var input = new TextBox { Text = tuneDraft, MaxLength = 11, FontFamily = new("Consolas") };
        var authorize = new CheckBox { Content = "允许本次会话写入", IsChecked = tune.Armed };
        var send = Btn("确认调整", SendTune, "\uE724", "blue");
        var hintText = Wrap("", 12, Gold);
        bool syncing = false;
        void Ready()
        {
            var v = tune.Get(selected.Name);
            bool fresh = v != null && v.Fresh(Environment.TickCount64);
            bool enabled = TuneIdle && tuneActive && fresh && (!tuneReal ||
                TuneBound && monitor.Last?.Cursor != null && !monitor.Paused);
            bool valid = int.TryParse(tuneDraft, out int n) && n >= lo && n <= hi;
            slider.IsEnabled = input.IsEnabled = authorize.IsEnabled = enabled;
            send.IsEnabled = enabled && valid && tune.Armed && n != v?.Value;
            authorize.IsChecked = tune.Armed;
            hintText.Text = !fresh ? "参数已过期，等待新的上报。" :
                TuneRunning ? "正在等待调参结果。" :
                !enabled ? "请核对旁路状态，实机写入需要实时游标。" :
                !valid ? "请输入范围内的有符号整数。" : !tune.Armed ? "勾选授权后，仍需逐次确认。" :
                n == v?.Value ? "新值与当前值相同。" : "发送后以目标重新上报的值为准。";
        }
        input.TextChanged += (_, _) =>
        {
            if (syncing) return;
            tuneDraft = input.Text;
            syncing = true;
            if (int.TryParse(tuneDraft, out int n) && n >= lo && n <= hi) slider.Value = n;
            syncing = false;
            Ready();
        };
        slider.ValueChanged += (_, e) =>
        {
            if (syncing) return;
            syncing = true;
            input.Text = tuneDraft = ((int)Math.Round(e.NewValue)).ToString();
            syncing = false;
            Ready();
        };
        authorize.Click += (_, _) => { tune.Authorize(authorize.IsChecked == true); tuneRevision = tune.Revision; Ready(); };
        refresh.Add(Ready);
        box.Children.Add(Between(T("新值", 13, true), Sized(input, 153)));
        box.Children.Add(slider);
        box.Children.Add(Between(Small(lo.ToString()), Small(hi.ToString())));
        box.Children.Add(Between(authorize, send));
        box.Children.Add(hintText);
        return Panel(box, 15);
    }
}
