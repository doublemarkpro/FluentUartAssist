using Microsoft.UI.Xaml.Media;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void RawSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_busReady) UpdateRawHint();
    }

    private void UpdateRawHint()
    {
        var g = SelectedGroup;
        var group = g.Group;
        int row = RawRows.SelectedIndex;
        bool valid = g.Bytes != null && row >= 0 && row < group.Count;
        WriteRaw.IsEnabled = _busCancel == null && valid && group.Function is 1 or 3;
        string title = valid ? $"地址 {group.DisplayAddress(row)}" : "选择一行";
        if (valid)
        {
            int offset = group.Bits ? row / 8 : row * 2;
            var names = group.Fields.Where(f => group.Bits && f.Type == ValueTypeCode.Bool
                ? f.ByteOffset == offset && f.Bit == row % 8
                : f.ByteOffset < offset + (group.Bits ? 1 : 2) && f.ByteOffset + f.Size > offset).Select(f => f.Name);
            title = string.Join(" · ", names.Prepend(title));
        }
        RawHint.Text = title + (g.Failed ? "   ·   上次有效值" : "   ·   双击解析");
        ToolTipService.SetToolTip(RawHint, RawHint.Text);
    }

    private void RawTapped(object sender, DoubleTappedRoutedEventArgs args) => InspectRow(sender, args);

    private async void InspectRow(object sender, RoutedEventArgs args)
    {
        int row = RawRows.SelectedIndex;
        if (row < 0 || SelectedGroup.Bytes == null) { Notify("请先读取并选择一行。"); return; }
        await ConfigureField(-1, row);
    }

    private void WriteRegister(object sender, RoutedEventArgs args)
    {
        if (RawRows.SelectedIndex >= 0 && SelectedGroup.Group.Function is 1 or 3) EditWrite(RawRows.SelectedIndex);
    }

    private static string InspectBytes(PollGroup group, byte[] data, int offset)
    {
        string Value(ValueTypeCode type, string order = "")
        {
            var f = new PayloadField { Type = type, Order = order, ByteOffset = offset };
            return f.Decode(data).Text;
        }
        int size = Math.Min(8, data.Length - offset);
        string result = $"地址 {group.DisplayAddress(offset / 2)}  +{offset} B   {Packet.FormatHex(data[offset..(offset + size)])}";
        if (size >= 2) result += $"\nInt16 {Value(ValueTypeCode.Int16)}   UInt16 {Value(ValueTypeCode.UInt16)}   {data[offset]:B8} {data[offset + 1]:B8}";
        if (size >= 4)
        {
            result += "\n顺序       Int32       UInt32    Float32";
            foreach (string order in PayloadField.Orders(4))
                result += $"\n{order} {Value(ValueTypeCode.Int32, order),11}  {Value(ValueTypeCode.UInt32, order),10}    {Value(ValueTypeCode.Float32, order)}";
        }
        if (size == 8) result += $"\nFloat64 ABCDEFGH   {Value(ValueTypeCode.Float64)}";
        return result;
    }

    private static FrameworkElement ByteOrderStrip(TextBox order)
    {
        var list = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left,
            ManipulationMode = ManipulationModes.None, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        var strip = new StackPanel { Spacing = 4, Children =
            { new TextBlock { Text = "拖动字节调整解析顺序 · A 为首字节", FontSize = 12 }, list } };
        var fill = new SolidColorBrush(Windows.UI.Color.FromArgb(32, 128, 128, 128));
        var focus = new SolidColorBrush(Windows.UI.Color.FromArgb(104, 64, 158, 225));
        uint? pointer = null;
        int index = -1;
        string initial = "";
        void Sync()
        {
            string key = order.Text.ToUpperInvariant();
            bool valid = key.Length is 2 or 4 or 8 && key.Order().SequenceEqual(PayloadField.Orders(key.Length)[0]);
            strip.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
            if (!valid) return;
            if (list.Children.Count != key.Length)
            {
                list.Children.Clear();
                foreach (char _ in key)
                    list.Children.Add(new Border { CornerRadius = new CornerRadius(5), Width = 44, Height = 34,
                        Margin = new Thickness(2), Child = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas") } });
            }
            for (int i = 0; i < key.Length; i++)
            {
                var cell = (Border)list.Children[i];
                cell.Background = i == index ? focus : fill;
                ((TextBlock)cell.Child).Text = key[i].ToString();
            }
        }
        void Move(double x)
        {
            int to = Math.Clamp((int)(x / 48), 0, initial.Length - 1);
            if (index == to || order.Text.Length != initial.Length) return;
            var key = order.Text.ToUpperInvariant();
            var next = key.Remove(index, 1).Insert(to, key[index].ToString());
            index = to;
            order.Text = next;
            Sync();
        }
        void End(bool save)
        {
            pointer = null;
            index = -1;
            if (!save) order.Text = initial;
            list.ReleasePointerCaptures();
            Sync();
        }
        list.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(list);
            if (pointer != null || !point.Properties.IsLeftButtonPressed || !list.CapturePointer(e.Pointer)) return;
            e.Handled = true;
            pointer = e.Pointer.PointerId;
            initial = order.Text;
            index = Math.Clamp((int)(point.Position.X / 48), 0, initial.Length - 1);
            Sync();
        };
        list.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            e.Handled = true;
            Move(e.GetCurrentPoint(list).Position.X);
        };
        list.PointerReleased += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            e.Handled = true;
            var point = e.GetCurrentPoint(list).Position;
            Move(point.X);
            End(point.Y >= -12 && point.Y <= list.ActualHeight + 12);
        };
        list.PointerCaptureLost += (_, e) => { if (pointer == e.Pointer.PointerId) End(false); };
        list.PointerCanceled += (_, e) => { if (pointer == e.Pointer.PointerId) End(false); };
        order.TextChanged += (_, _) => Sync();
        Sync();
        return strip;
    }

    private async void WriteField(object sender, RoutedEventArgs args)
    {
        var group = SelectedGroup.Group;
        int i = FieldRows.SelectedIndex;
        if (_busCancel != null || i < 0 || i >= group.Fields.Length || group.Function != 3) return;
        var field = group.Fields[i];
        var data = field.Decode(SelectedGroup.Bytes);
        var input = InputBox($"目标工程值 {field.Unit}", "", 48);
        var inverse = InputBox("完整反算公式（x 为目标工程值）", "", 160);
        inverse.PlaceholderText = "留空按比例和偏置反算，例 x * 10";
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"{field.Name}  ·  {field.Format}  ·  地址 {group.DisplayAddress(field.ByteOffset / 2)}\n上次读取 {data.Text} {field.Unit}   ·   {data.Raw}\n读取公式 ({(field.Expression.Length == 0 ? "x" : field.Expression)}) × {field.Scale} + {field.Bias}" };
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var editor = Dialog("写入工程值", new StackPanel { Width = 410, Spacing = 12, Children = { hint, input, inverse, preview } }, "核对写入");
        ModbusRequest? cmd = null;
        var serial = _session;
        var tcp = _tcp;
        void Preview()
        {
            cmd = null;
            editor.IsPrimaryButtonEnabled = false;
            try
            {
                cmd = RegisterWriter.Prepare(group, field, input.Text, inverse.Text, BusMode);
                preview.Text = $"零基地址 {cmd.Address}   ·   FC {cmd.Function:X2}\n寄存器值   {cmd.Argument}";
                editor.IsPrimaryButtonEnabled = true;
            }
            catch (ArgumentException ex) { preview.Text = ex.Message; }
        }
        input.TextChanged += (_, _) => Preview();
        inverse.TextChanged += (_, _) => Preview();
        Preview();
        if (await editor.ShowAsync() != ContentDialogResult.Primary || _closed || cmd == null) return;
        if (serial != _session || tcp != _tcp) { Notify("连接已改变，已取消写入。"); return; }
        await ConfirmWrite(cmd, $"{field.Name} → {input.Text} {field.Unit}   ·   {field.Layout}");
    }
}
