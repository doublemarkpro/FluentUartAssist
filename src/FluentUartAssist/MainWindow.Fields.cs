using System.Globalization;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void RenderFields(GroupState g)
    {
        bool show = BusViews.SelectedItem == FieldTab;
        FieldView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        int index = FieldRows.SelectedIndex;
        WriteFieldValue.IsEnabled = _busCancel == null && g.Group.Function == 3 && g.Group.Fields.Length > 0;
        ToolTipService.SetToolTip(WriteFieldValue, "请停止轮询，选择保持寄存器中的数值字段");
        var fields = g.Group.Fields;
        FieldEmpty.Visibility = ShowFlash(fields.Length == 0);
        RefreshRows(FieldRows, fields.Select(f => f.Decode(g.Bytes)).ToArray());
        if (fields.Length != 0) FieldRows.SelectedIndex = Math.Clamp(index, 0, fields.Length - 1);
        FieldHint.Text = fields.Length == 0 ? "新建字段，自定义解析读取到的字节。" : $"{fields.Length} 个字段   ·   双击编辑并预览字节序";
        EditValue.IsEnabled = DeleteValue.IsEnabled = fields.Length != 0;
    }

    private void FieldSelected(object sender, SelectionChangedEventArgs args) =>
        EditValue.IsEnabled = DeleteValue.IsEnabled = FieldRows.SelectedIndex >= 0;

    private void FieldTapped(object sender, DoubleTappedRoutedEventArgs args) => EditField(sender, args);
    private async void AddField(object sender, RoutedEventArgs args) => await ConfigureField(-1);
    private async void EditField(object sender, RoutedEventArgs args)
    {
        if (FieldRows.SelectedIndex >= 0) await ConfigureField(FieldRows.SelectedIndex);
    }

    private async void DeleteField(object sender, RoutedEventArgs args)
    {
        var g = SelectedGroup;
        int index = FieldRows.SelectedIndex;
        if (index < 0) return;
        var dialog = Dialog("移除解析字段", $"确认移除「{g.Group.Fields[index].Name}」？原始数据会保留。", "移除");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
        SetFields(g, g.Group.Fields.Where((_, i) => i != index).ToArray());
    }

    private void SetFields(GroupState g, PayloadField[] fields)
    {
        g.Group = g.Group with { Fields = fields };
        g.Monitor = new();
        if (g.Bytes != null) g.Monitor.Append(DateTime.Now, fields.Select(f => f.Decode(g.Bytes)));
        SaveTemplate();
        RenderBus();
    }

    private static double DecimalValue(TextBox box)
    {
        if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
            return number;
        throw new ArgumentException($"请检查{box.Header}，小数点使用 .");
    }

    private async Task ConfigureField(int index, int row = -1)
    {
        var g = SelectedGroup;
        var group = g.Group;
        var original = index >= 0 ? group.Fields[index] : new PayloadField
        {
            Name = row < 0 ? $"字段 {group.Fields.Length + 1}" : $"地址 {group.DisplayAddress(row)}",
            ByteOffset = row < 0 ? 0 : group.Bits ? row / 8 : row * 2, Bit = group.Bits && row >= 0 ? row % 8 : 0,
            Type = group.Bits ? ValueTypeCode.Bool : ValueTypeCode.UInt16, Length = group.Bits ? 1 : 2
        };
        byte[]? snapshot = g.Bytes;
        string Num(double? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "";
        var name = InputBox("字段名称", original.Name, 48);
        var type = OptionsBox("数据类型", Enum.GetNames<ValueTypeCode>(), (int)original.Type);
        var offsetUnit = OptionsBox("偏移基准", ["字节偏移", "寄存器偏移"], 0);
        offsetUnit.IsEnabled = !group.Bits;
        var offset = InputBox("偏移（从 0 开始）", original.ByteOffset);
        var length = InputBox("字节长度", original.Size);
        var order = InputBox("自定义顺序", original.Layout, 26);
        var presets = OptionsBox("常用字节序", [], -1);
        var bit = InputBox("起始位 (LSB 0)", original.Bit);
        var width = InputBox("位数", original.Bits);
        var labels = InputBox("位名称（低到高，逗号分隔）", original.Labels, 512);
        var bits = FormLine(bit, width);
        var unit = InputBox("单位", original.Unit, 24);
        var scale = InputBox("比例 ×", Num(original.Scale), 32);
        var bias = InputBox("偏置 +", Num(original.Bias), 32);
        var digits = InputBox("小数位", original.Digits < 0 ? "" : original.Digits);
        digits.PlaceholderText = "自动";
        var low = InputBox("低报警值", Num(original.Low), 32);
        var high = InputBox("高报警值", Num(original.High), 32);
        var expression = InputBox("公式（先计算，再乘比例并加偏置）", original.Expression, 160);
        expression.PlaceholderText = "例如 (x - 4000) * 100 / 16000 或 (x >> 4) & 0x0F";
        var transform = FormLine(scale, bias, digits);
        var limits = FormLine(low, high, unit);
        var preview = new TextBlock { FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var drag = ByteOrderStrip(order);
        var inspector = new TextBlock { FontSize = 13, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        var form = new StackPanel { Width = 420, Spacing = 8, Children =
        {
            inspector, FormLine(name, type), FormLine(offsetUnit, offset, length), FormLine(presets, order), drag,
            preview, bits, labels, expression, transform, limits, error
        }};
        var dialog = Dialog(row >= 0 ? "解析所选数据 · 快照" : index < 0 ? "新建解析字段" : "编辑解析字段",
            new ScrollViewer { Content = form }, row >= 0 ? "保存为字段" : "保存");
        if (row >= 0) dialog.CloseButtonText = "关闭";
        bool changing = false;

        PayloadField Read()
        {
            var f = new PayloadField { Type = (ValueTypeCode)type.SelectedIndex };
            bool numeric = !f.Textual;
            bool flag = f.Type is ValueTypeCode.Bool or ValueTypeCode.BitField;
            f = f with
            {
                Watched = original.Watched, Name = name.Text.Trim(), Length = PollGroup.Parse(length.Text, "长度"),
                ByteOffset = PollGroup.Parse(offset.Text, "偏移") * (offsetUnit.SelectedIndex == 1 ? 2 : 1),
                Order = order.Text.Trim().ToUpperInvariant(),
                Expression = numeric ? expression.Text.Trim() : "", Unit = unit.Text.Trim(), Scale = numeric ? DecimalValue(scale) : 1, Bias = numeric ? DecimalValue(bias) : 0,
                Digits = numeric && digits.Text.Length != 0 ? PollGroup.Parse(digits.Text, "小数位") : -1,
                Low = numeric && low.Text.Length > 0 ? DecimalValue(low) : null,
                High = numeric && high.Text.Length > 0 ? DecimalValue(high) : null,
                Bit = flag ? PollGroup.Parse(bit.Text, "起始位") : 0,
                Bits = f.Type == ValueTypeCode.BitField ? PollGroup.Parse(width.Text, "位数") : 1,
                Labels = flag ? labels.Text.Replace('，', ',') : ""
            };
            f.Validate(group.PayloadLength);
            return f;
        }

        void Preview()
        {
            if (changing) return;
            try
            {
                var f = Read();
                inspector.Text = row >= 0 && snapshot != null && !group.Bits ? InspectBytes(group, snapshot, f.ByteOffset) : "";
                inspector.Visibility = inspector.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                error.Text = "";
                if (snapshot == null) { preview.Text = $"范围 +{f.ByteOffset} 至 +{f.ByteOffset + f.Size - 1}  ·  读取后可对比字节序"; return; }
                var value = f.Decode(snapshot);
                preview.Text = $"{value.Raw}  →  {value.Text} {value.Unit}  ·  {value.Status}";
                if (f.Size is 2 or 4 or 8)
                    preview.Text += "\n" + string.Join("\n", PayloadField.Orders(f.Size).Select(key =>
                    {
                        var alternative = (f with { Order = key, Digits = -1 }).Decode(snapshot);
                        string text = f.Type == ValueTypeCode.Float32 && alternative.Number is double number
                            ? number.ToString("G9", CultureInfo.InvariantCulture) : alternative.Text;
                        return $"{key}   {text}";
                    }));
            }
            catch (ArgumentException ex) { inspector.Text = ""; preview.Text = ex.Message; }
        }
        void RefreshOptions(bool reset)
        {
            if (changing) return;
            changing = true;
            var sample = new PayloadField { Type = (ValueTypeCode)type.SelectedIndex };
            bool flag = sample.Type is ValueTypeCode.Bool or ValueTypeCode.BitField;
            length.IsEnabled = flag || sample.Textual || sample.Type == ValueTypeCode.BCD;
            if (!length.IsEnabled) length.Text = sample.Size.ToString();
            int.TryParse(length.Text, out int n);
            var options = PayloadField.Orders(n);
            if (reset) order.Text = options[0];
            presets.ItemsSource = options;
            presets.SelectedIndex = Array.IndexOf(options, order.Text);
            order.IsEnabled = presets.IsEnabled = n is > 1 and <= 26;
            expression.Visibility = transform.Visibility = sample.Textual ? Visibility.Collapsed : Visibility.Visible;
            low.IsEnabled = high.IsEnabled = !sample.Textual;
            bits.Visibility = labels.Visibility = flag ? Visibility.Visible : Visibility.Collapsed;
            width.IsEnabled = sample.Type == ValueTypeCode.BitField;
            changing = false;
            Preview();
        }
        type.SelectionChanged += (_, _) => RefreshOptions(true);
        length.TextChanged += (_, _) => RefreshOptions(true);
        presets.SelectionChanged += (_, _) =>
        {
            if (!changing && presets.SelectedItem is string key) order.Text = key;
        };
        order.TextChanged += (_, _) =>
        {
            if (changing) return;
            changing = true;
            presets.SelectedItem = order.Text.ToUpperInvariant();
            changing = false;
            Preview();
        };
        offsetUnit.SelectionChanged += (_, _) => Preview();
        foreach (var box in new[] { name, offset, unit, scale, bias, digits, low, high, bit, width, labels, expression })
            box.TextChanged += (_, _) => Preview();
        RefreshOptions(false);
        PayloadField[]? updated = null;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try
            {
                var fields = group.Fields.ToList();
                if (index < 0) fields.Add(Read()); else fields[index] = Read();
                updated = fields.ToArray();
                (group with { Fields = updated }).Validate();
                if (_groups.Where(x => x != g).Sum(x => x.Group.Fields.Length) + updated.Length > 512)
                    throw new ArgumentException("模板最多 512 个字段。");
            }
            catch (ArgumentException ex) { e.Cancel = true; error.Text = ex.Message; }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || updated == null || _closed) return;
        SetFields(g, updated);
        FieldRows.SelectedIndex = index < 0 ? updated.Length - 1 : index;
    }
}
