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
        var header = InputBox("帧头 HEX", Packet.FormatHex(spec.Header), 96);
        var fixedSize = InputBox("固定总长（0 为变长）", spec.FixedLength);
        var offset = InputBox("长度偏移", spec.LengthOffset);
        var size = OptionsBox("长度类型", ["1 字节", "2 字节大端", "2 字节小端"], spec.LengthSize == 1 ? 0 : spec.LittleEndian ? 2 : 1);
        var adjust = InputBox("总长修正 ±", spec.Adjustment);
        var checks = CheckAlgorithm.Presets.Select(a => a.Name).Prepend("无校验").ToArray();
        var check = OptionsBox("帧尾校验", checks, Math.Max(0, Array.IndexOf(checks, spec.Check)));
        var skip = InputBox("校验起点", spec.Skip);
        var order = OptionsBox("校验顺序", ["低字节先", "高字节先"], spec.HighFirst ? 1 : 0);
        var esc = new CheckBox { Content = "帧头后解转义（7D 后一个字节 XOR 20）", IsChecked = spec.Escaped };
        var reset = new CheckBox { Content = "同时移除已有字段，重新定义数据布局" };
        await ConfigureWire("帧规则", new StackPanel { Width = 428, Spacing = 12, Children =
        {
            FormLine(header, fixedSize), FormLine(offset, size, adjust),
            new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "偏移从 0 开始。变长帧总长 = 长度字段值 + 修正值。总长按解转义后计算，含帧头和校验，最多 4096 字节。" },
            check, FormLine(skip, order), esc, reset
        } }, () => spec with
        {
            Header = CheckAlgorithm.Input(header.Text, true), FixedLength = PollGroup.Parse(fixedSize.Text, "固定总长"),
            LengthOffset = PollGroup.Parse(offset.Text, "长度偏移"), LengthSize = size.SelectedIndex == 0 ? 1 : 2,
            LittleEndian = size.SelectedIndex == 2, Adjustment = int.Parse(adjust.Text, CultureInfo.InvariantCulture),
            Check = check.SelectedIndex == 0 ? "" : checks[check.SelectedIndex], Skip = PollGroup.Parse(skip.Text, "校验起点"),
            HighFirst = order.SelectedIndex == 1, Escaped = esc.IsChecked == true,
            Fields = reset.IsChecked == true ? [] : spec.Fields
        });
    }

    private async void AddWireField(object sender, RoutedEventArgs args) => await ConfigureWireField(-1);
    private async void EditWireField(object sender, RoutedEventArgs args)
    {
        if (WireValues.SelectedIndex < 0) { Notify("请先选择一个字段。"); return; }
        await ConfigureWireField(WireValues.SelectedIndex);
    }

    private async Task ConfigureWireField(int index)
    {
        var fields = _wireSpec.Fields;
        var old = index < 0 ? new PayloadField { Name = "字段 " + (fields.Length + 1) } : fields[index];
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
            FormLine(name, type), FormLine(offset, order), ByteOrderStrip(order),
            FormLine(length, bit, bits), FormLine(scale, bias, unit), expression
        } }, () =>
        {
            var field = old with
            {
                Name = name.Text.Trim(), Type = (ValueTypeCode)type.SelectedIndex, ByteOffset = PollGroup.Parse(offset.Text, "偏移"),
                Order = order.Text.Trim().ToUpperInvariant(), Length = PollGroup.Parse(length.Text, "字节数"),
                Bit = PollGroup.Parse(bit.Text, "起始位"), Bits = PollGroup.Parse(bits.Text, "位数"),
                Scale = DecimalValue(scale), Bias = DecimalValue(bias), Expression = expression.Text.Trim(), Unit = unit.Text.Trim()
            };
            return _wireSpec with { Fields = index < 0 ? [.. fields, field] : fields.Select((f, i) => i == index ? field : f).ToArray() };
        });
    }

    private async void DeleteWireField(object sender, RoutedEventArgs args)
    {
        int index = WireValues.SelectedIndex;
        if (index < 0) { Notify("请先选择一个字段。"); return; }
        if (await Dialog("删除字段", $"移除「{_wireSpec.Fields[index].Name}」并清空当前解析结果？", "删除").ShowAsync() != ContentDialogResult.Primary || _closed) return;
        try { ApplyWire(_wireSpec with { Fields = _wireSpec.Fields.Where((_, i) => i != index).ToArray() }); }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async void ImportWireFields(object sender, RoutedEventArgs args)
    {
        var group = OptionsBox("主站读取组", _groups.Select(g => g.Group.Name).ToArray(), Math.Max(0, BusGroup.SelectedIndex));
        var offset = InputBox("第一个数据字节在整帧中的偏移", 0);
        await ConfigureWire("替换全部解析字段", new StackPanel { Width = 400, Spacing = 10, Children = { group, offset } }, () =>
        {
            var fields = _groups[group.SelectedIndex].Group.Fields;
            if (fields.Length == 0) throw new ArgumentException("该组尚未配置字段。");
            int start = PollGroup.Parse(offset.Text, "偏移");
            return _wireSpec with { Fields = fields.Select(f => f with { ByteOffset = f.ByteOffset + start }).ToArray() };
        });
    }
}
