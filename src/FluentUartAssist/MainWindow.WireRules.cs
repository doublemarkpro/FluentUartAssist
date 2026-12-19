using System.Globalization;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private async Task ConfigureWire(string title, StackPanel form, Func<FrameSpec> read)
    {
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        form.Children.Add(message);
        var dialog = Dialog(title, new ScrollViewer { Content = form }, "保存并清空显示");
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try { ApplyWire(read()); }
            catch (Exception ex) { message.Text = ex.Message; e.Cancel = true; }
        };
        await dialog.ShowAsync();
    }

    private async void EditWireRule(object sender, RoutedEventArgs args)
    {
        var spec = _wireSpec;
        var name = InputBox("协议名称", spec.Name, 80);
        var header = InputBox("帧头 HEX", Packet.FormatHex(spec.Header), 96);
        var fixedSize = InputBox("固定总长（0 为变长）", spec.FixedLength);
        var offset = InputBox("长度偏移", spec.LengthOffset);
        var size = OptionsBox("长度类型", ["1 字节", "2 字节大端", "2 字节小端"], spec.LengthSize == 1 ? 0 : spec.LittleEndian ? 2 : 1);
        var adjust = InputBox("总长修正 ±", spec.Adjustment);
        var minimum = InputBox("最小帧长", spec.MinimumLength);
        var checks = CheckAlgorithm.Presets.Select(a => a.Name).Prepend("无校验").Append("帧内 16 位字和").ToArray();
        var check = OptionsBox("校验方式（默认位于帧尾）", checks,
            spec.WordCheck != null ? checks.Length - 1 : Math.Max(0, Array.IndexOf(checks, spec.Check)));
        var word = spec.WordCheck ?? new(spec.FixedLength == 0 ? spec.LengthOffset + spec.LengthSize : spec.Header.Length,
            false, CarryMode.Discard, false, false);
        var position = InputBox("校验偏移", word.Offset);
        var endian = OptionsBox("字顺序", ["大端", "小端"], word.LittleEndian ? 1 : 0);
        var carry = OptionsBox("进位", ["丢弃", "回卷一次", "循环回卷"], (int)word.Carry);
        var invert = new CheckBox { Content = "结果取反", IsChecked = word.Invert };
        var pad = new CheckBox { Content = "奇数长度补零", IsChecked = word.PadOdd };
        var options = new StackPanel { Spacing = 6, Children = {
            FormLine(position, endian, carry), FormLine(invert, pad),
            new TextBlock { Text = "校验两字节按零计算。未勾选补零时忽略末尾单字节。", TextWrapping = TextWrapping.Wrap }
        }};
        void ShowOptions() => options.Visibility = check.SelectedIndex == checks.Length - 1 ? Visibility.Visible : Visibility.Collapsed;
        check.SelectionChanged += (_, _) => ShowOptions();
        ShowOptions();
        var skip = InputBox("校验起点", spec.Skip);
        var order = OptionsBox("校验顺序", ["低字节先", "高字节先"], spec.HighFirst ? 1 : 0);
        var esc = new CheckBox { Content = "帧头后解转义（7D 后一个字节 XOR 20）", IsChecked = spec.Escaped };
        var reset = new CheckBox { Content = "同时移除已有字段和所有分支" };
        await ConfigureWire("帧规则", new StackPanel { Width = 428, Spacing = 12, Children =
        {
            FormLine(name, minimum), FormLine(header, fixedSize), FormLine(offset, size, adjust),
            new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "偏移从 0 开始。变长帧总长 = 长度字段值 + 修正值。总长按解转义后计算，含帧头和校验，最多 4096 字节。" },
            check, options, FormLine(skip, order), esc, reset
        } }, () => spec with
        {
            Name = name.Text.Trim(), MinimumLength = PollGroup.Parse(minimum.Text, "最小帧长"),
            Header = CheckAlgorithm.Input(header.Text, true), FixedLength = PollGroup.Parse(fixedSize.Text, "固定总长"),
            LengthOffset = PollGroup.Parse(offset.Text, "长度偏移"), LengthSize = size.SelectedIndex == 0 ? 1 : 2,
            LittleEndian = size.SelectedIndex == 2, Adjustment = int.Parse(adjust.Text, CultureInfo.InvariantCulture),
            Check = check.SelectedIndex == 0 || check.SelectedIndex == checks.Length - 1 ? "" : checks[check.SelectedIndex],
            WordCheck = check.SelectedIndex == checks.Length - 1
                ? new(PollGroup.Parse(position.Text, "校验偏移"), endian.SelectedIndex == 1, (CarryMode)carry.SelectedIndex,
                    invert.IsChecked == true, pad.IsChecked == true) : null,
            Skip = PollGroup.Parse(skip.Text, "校验起点"),
            HighFirst = order.SelectedIndex == 1, Escaped = esc.IsChecked == true,
            Fields = reset.IsChecked == true ? [] : spec.Fields, Layouts = reset.IsChecked == true ? [] : spec.Layouts
        });
    }

    private async void AddWireField(object sender, RoutedEventArgs args) => await ConfigureWireField(-1);
    private async void EditWireField(object sender, RoutedEventArgs args)
    {
        if (WireValues.SelectedIndex < 0) { Notify("请先选择一个字段。"); return; }
        await ConfigureWireField(WireValues.SelectedIndex);
    }

    private FrameSpec ReplaceFields(FrameLayout? branch, PayloadField[] fields) =>
        branch == null ? _wireSpec with { Fields = fields } : _wireSpec with
        {
            Layouts = _wireSpec.Layouts.Select(l => l == branch ? l with { Fields = fields } : l).ToArray()
        };

    private async Task ConfigureWireField(int index)
    {
        var branch = index >= _wireSpec.Fields.Length ? _shownLayout : null;
        var fields = branch?.Fields ?? _wireSpec.Fields;
        if (branch != null) index -= _wireSpec.Fields.Length;
        var old = index < 0 ? new PayloadField { Name = "字段 " + (fields.Length + 1) } : fields[index];
        var scope = OptionsBox("字段范围", _shownLayout == null ? ["公共字段"] : ["公共字段", _shownLayout.Name],
            branch == null ? 0 : 1);
        scope.IsEnabled = index < 0 && _shownLayout != null;
        var display = OptionsBox("显示方式", ["按定义", "十进制", "十六进制", "浮点数"], (int)old.Display);
        var name = InputBox("字段名称", old.Name, 48);
        var type = OptionsBox("数据类型", Enum.GetNames<ValueTypeCode>(), (int)old.Type);
        var offset = InputBox("字节偏移（从 0 开始）", old.ByteOffset);
        var order = InputBox("顺序（留空为大端）", old.Order, 26);
        order.PlaceholderText = "如 CDAB";
        var unit = InputBox("单位", old.Unit, 24);
        var length = InputBox("文本或位域长度 B", old.Length);
        var bit = InputBox("起始位", old.Bit);
        var bits = InputBox("位数", old.Bits);
        var scale = InputBox("比例", old.Scale.ToString(CultureInfo.InvariantCulture), 32);
        var bias = InputBox("偏置", old.Bias.ToString(CultureInfo.InvariantCulture), 32);
        var expression = InputBox("公式（变量 x，先计算再乘比例并加偏置）", old.Expression, 160);
        await ConfigureWire(index < 0 ? "新建解析字段" : "编辑解析字段", new StackPanel { Width = 420, Spacing = 10, Children =
        {
            scope,
            name, FormLine(type, display), FormLine(offset, order), ByteOrderStrip(order),
            FormLine(length, bit, bits), FormLine(scale, bias, unit), expression
        } }, () =>
        {
            var field = old with
            {
                Name = name.Text.Trim(), Type = (ValueTypeCode)type.SelectedIndex, Display = (WireDisplay)display.SelectedIndex,
                ByteOffset = PollGroup.Parse(offset.Text, "偏移"),
                Order = order.Text.Trim().ToUpperInvariant(), Length = PollGroup.Parse(length.Text, "字节数"),
                Bit = PollGroup.Parse(bit.Text, "起始位"), Bits = PollGroup.Parse(bits.Text, "位数"),
                Scale = DecimalValue(scale), Bias = DecimalValue(bias), Expression = expression.Text.Trim(), Unit = unit.Text.Trim()
            };
            if (index < 0 && scope.SelectedIndex == 1 && _shownLayout is { } selected)
                return ReplaceFields(selected, [.. selected.Fields, field]);
            return ReplaceFields(branch, index < 0 ? [.. fields, field] : fields.Select((f, i) => i == index ? field : f).ToArray());
        });
    }

    private async void DeleteWireField(object sender, RoutedEventArgs args)
    {
        int index = WireValues.SelectedIndex;
        if (index < 0) { Notify("请先选择一个字段。"); return; }
        var branch = index >= _wireSpec.Fields.Length ? _shownLayout : null;
        var fields = branch?.Fields ?? _wireSpec.Fields;
        if (branch != null) index -= _wireSpec.Fields.Length;
        if (await Dialog("删除字段", $"从{branch?.Name ?? "公共字段"}移除「{fields[index].Name}」并清空当前解析结果？", "删除").ShowAsync() != ContentDialogResult.Primary || _closed) return;
        try { ApplyWire(ReplaceFields(branch, fields.Where((_, i) => i != index).ToArray())); }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async void ImportWireFields(object sender, RoutedEventArgs args)
    {
        var group = OptionsBox("主站读取组", _groups.Select(g => g.Group.Name).ToArray(), Math.Max(0, BusGroup.SelectedIndex));
        var offset = InputBox("第一个数据字节在整帧中的偏移", 0);
        await ConfigureWire("替换公共解析字段", new StackPanel { Width = 400, Spacing = 10, Children = { group, offset } }, () =>
        {
            var fields = _groups[group.SelectedIndex].Group.Fields;
            if (fields.Length == 0) throw new ArgumentException("该组尚未配置字段。");
            int start = PollGroup.Parse(offset.Text, "偏移");
            return _wireSpec with { Fields = fields.Select(f => f with { ByteOffset = f.ByteOffset + start }).ToArray() };
        });
    }
}
