using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private LyLinkLogicPattern logicFind = new(LyLinkPatternKind.Pulse, 0, false, 0, 20);
    private long logicFindFrom;
    private async void EditLogicPattern(bool search)
    {
        if (!LogicIdle || search && logicWave == null) return;
        var wave = logicWave;
        var last = search ? logicFind : logicSettings.Pattern ?? logicFind;
        var mode = Select("条件", ["脉宽或毛刺", "两级序列"], (int)last.Kind - 1, _ => { }, 175);
        var pinNames = Enumerable.Range(0, 4).Select(LogicPinLabel).ToArray();
        var pin = Select("第一通道", pinNames, last.Channel, _ => { }, 175);
        var next = Select("第二通道", pinNames, last.NextChannel, _ => { }, 175);
        var polarity = Select("电平", ["低电平", "高电平"], last.High ? 1 : 0, _ => { }, 175);
        var edge = Select("第一跳变", ["下降沿", "上升沿"], last.High ? 1 : 0, _ => { }, 175);
        var second = Select("第二跳变", ["下降沿", "上升沿"], last.NextHigh ? 1 : 0, _ => { }, 175);
        string Us(double n) => n.ToString("G7", CultureInfo.InvariantCulture);
        TextBox Time(string label, double us) => new() { Width = 175, Header = label, Text = Us(us), MaxLength = 14 };
        var low = Time("最短时间 / µs", last.MinUs);
        var high = Time("最长时间 / µs", last.MaxUs);
        var gap = Time("最大间隔 / µs", last.Kind == LyLinkPatternKind.Sequence ? last.MaxUs : 1000);
        var hint = Wrap("", 13, Blue);
        var pulse = V(8, H(12, pin, polarity), H(12, low, high));
        var sequencePin = Select("第一通道", pinNames, last.Channel, _ => { }, 175);
        var sequence = V(8, Small("第一跳变"), H(12, sequencePin, edge), Small("第二跳变"), H(12, next, second), gap);
        void RefreshPattern()
        {
            pulse.Visibility = mode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            sequence.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = mode.SelectedIndex == 0 ? "一个完整高电平或低电平。最短填 0 查短毛刺，最长填 0 表示不限。" :
                "先出现第一跳变，再出现第二跳变。最大间隔填 0 表示不限。";
        }
        mode.SelectionChanged += (_, _) => RefreshPattern();
        RefreshPattern();
        var pane = V(10, mode, pulse, sequence, hint, Rule(), Wrap(search ?
            "在已采集的波形中查找，不改变下次采集设置。" :
            "下次单次或循环采集使用此条件。需要新固件和 USB 直连。实时流式不使用触发条件。", 13));
        if (!await Dialog(search ? "在波形中查找" : "高级硬件触发",
            new ScrollViewer { MaxHeight = 395, Content = pane }, search ? "查找" : "设为触发条件") || !LogicIdle) return;
        double Parse(TextBox field) => double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture,
            out double d) ? d : double.NaN;
        var pattern = mode.SelectedIndex == 0
            ? new LyLinkLogicPattern(LyLinkPatternKind.Pulse, pin.SelectedIndex, polarity.SelectedIndex == 1, Parse(low), Parse(high))
            : new LyLinkLogicPattern(LyLinkPatternKind.Sequence, sequencePin.SelectedIndex, edge.SelectedIndex == 1,
                0, Parse(gap), next.SelectedIndex, second.SelectedIndex == 1);
        try
        {
            if (search && wave != null && wave == logicWave)
            {
                var result = pattern.Find(wave);
                logicFind = pattern;
                logicFindFrom = 0;
                JumpLogicPattern(wave, result);
            }
            else if (!search)
            {
                pattern.Validate(logicSettings.Rate);
                var old = logicSettings;
                logicSettings = new(old.Rate, old.Depth, old.PreTrigger, old.TimeoutMs) { Pattern = pattern };
                if (logicAcquisition == 2) logicAcquisition = 0;
                error = "";
                Render();
            }
        }
        catch (ArgumentException ex) { Warn(ex.Message); }
    }

    private void NextLogicPattern()
    {
        if (!LogicIdle || logicWave is not { } wave) return;
        JumpLogicPattern(wave, logicFind.Find(wave, logicFindFrom) ?? logicFind.Find(wave));
    }

    private void JumpLogicPattern(LogicCapture wave, (long First, long Last)? hit)
    {
        error = "";
        if (hit is not { } bounds)
        {
            Warn($"没有找到符合条件的完整信号。{logicFind.Label}");
            return;
        }
        logicA = bounds.First;
        logicB = bounds.Last;
        logicPin = logicFind.Channel;
        logicFindFrom = logicA + 1;
        logicView = LogicViewport.Fit(wave.Count, (logicA + logicB) / 2d, Math.Max(24, (logicB - logicA) * 2));
        logicNote = $"{logicFind.Label}   ·   样点 {logicA:N0} – {logicB:N0}   ·   {LogicPulse.Duration(logicB - logicA, wave.Rate)}";
        Render();
    }

    private async void EditLogicLayers()
    {
        if (!LogicIdle) return;
        var current = logicPlan;
        var selections = new List<(LogicKind kind, CheckBox box)>();
        var body = V(9, Wrap("勾选的协议同时解码。单击协议名切换会回到单一协议。可以为每种协议单独修改接线。", 13));
        foreach (var kind in Enum.GetValues<LogicKind>())
        {
            var fields = current.Buses.Where(b => b.Kind == kind).ToArray();
            bool selected = fields.Length != 0;
            if (!selected) fields = LyLinkLogic.DefaultPlan(kind).Buses;
            var box = new CheckBox { IsChecked = selected, Content = LogicModes[(int)kind] };
            selections.Add((kind, box));
            body.Children.Add(V(2, box, Wrap(string.Join("  /  ", fields.Select(b => b.Label)), 12)));
        }
        if (!await Dialog("多协议同时解码", new ScrollViewer { Content = Sized(body, 384), MaxHeight = 390 }, "重新解码") ||
            !LogicIdle) return;
        var chosen = selections.Where(x => x.box.IsChecked == true).Select(x => x.kind).ToArray();
        if (chosen.Length == 0) { Warn("至少选择一种协议。"); return; }
        var buses = chosen.SelectMany(kind =>
        {
            var existing = current.Buses.Where(b => b.Kind == kind).ToArray();
            return existing.Length == 0 ? LyLinkLogic.DefaultPlan(kind).Buses : existing;
        }).ToArray();
        RecodeLogic(LyLinkLogic.Combine(buses));
    }
}
