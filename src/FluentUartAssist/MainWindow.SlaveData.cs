using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private const int SlavePageSize = 64;
    private int _firstCell;
    private bool _refreshingSlaveFrames;
    private int AreaIndex => Math.Max(0, SlaveTabs.Items.IndexOf(SlaveTabs.SelectedItem));

    private void SelectArea()
    {
        if (AreaIndex < 4) ShowPage(CurrentUnit.Areas[AreaIndex].Start);
        else RenderSlave();
    }

    private void ShowPage(int first)
    {
        _firstCell = first;
        AreaJump.Text = first.ToString();
        SlaveRows.SelectedIndex = -1;
        RenderSlave();
        if (SlaveRows.Items.Count > 0) SlaveRows.ScrollIntoView(SlaveRows.Items[0]);
    }

    private void StepPage(object sender, RoutedEventArgs args)
    {
        var block = CurrentUnit.Areas[AreaIndex];
        ShowPage(Math.Clamp(_firstCell + (ReferenceEquals(sender, NextArea) ? SlavePageSize : -SlavePageSize), block.Start, block.End));
    }

    private void JumpKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter) return;
        args.Handled = true;
        JumpArea(sender, args);
    }

    private void JumpArea(object sender, RoutedEventArgs args)
    {
        try
        {
            int address = RegisterAddress.Parse(AreaJump.Text, (byte)(AreaIndex + 1), AddressView.Zero);
            if (!CurrentUnit.Areas[AreaIndex].Contains(address, 1)) throw new ArgumentException("地址超出当前数据区。");
            ShowPage(address);
            Notice.IsOpen = false;
        }
        catch (ArgumentException ex) { Notify(ex.Message); }
    }

    private void RenderSlave()
    {
        if (!_slaveReady) return;
        if (SlaveSelected) ShowSlaveTotals();
        int area = AreaIndex;
        bool trace = area == 4;
        SlaveData.Visibility = trace ? Visibility.Collapsed : Visibility.Visible;
        SlaveHistory.Visibility = trace ? Visibility.Visible : Visibility.Collapsed;
        if (trace) { RenderSlaveFrames(); return; }
        var unit = CurrentUnit;
        var block = unit.Areas[area];
        if (!block.Contains(_firstCell, 1)) _firstCell = block.Start;
        int count = Math.Min(SlavePageSize, block.End - _firstCell + 1);
        ushort[] data = _bank.Read(unit.Unit, area, _firstCell, count);
        PrevArea.IsEnabled = _firstCell > block.Start;
        NextArea.IsEnabled = _firstCell + count <= block.End;
        AreaTitle.Text = $"站 {unit.Unit}   ·   {block.Start} – {block.End}   ·   共 {block.Count} 项";
        bool bits = area < 2;
        AreaHint.Text = $"FC {area + 1:D2}   ·   {(area is 0 or 2 ? "主站可读写" : "主站只读")}   ·   延时 {unit.Delay} ms" +
            (unit.ExceptionCode != 0 ? $"   ·   强制异常 0x{unit.ExceptionCode:X2}" : "") +
             $"   ·   当前 {_firstCell} – {_firstCell + count - 1}   ·   动态 {unit.Signals.Count(s => s.Area == area)} 项   ·   双击改值";
        int old = SlaveRows.SelectedIndex;
        var dynamicAddresses = unit.Signals.Where(s => s.Area == area).Select(s => s.Address).ToHashSet();
        RefreshRows(SlaveRows, data.Select((v, i) => new RegisterRow((_firstCell + i) + (dynamicAddresses.Contains(_firstCell + i) ? " ∿" : ""),
            RegisterAddress.Format(_firstCell + i, (byte)(area + 1), AddressView.Plc),
            bits ? $"{v}" : $"{v:X4}", v.ToString(), ((short)v).ToString(), bits ? $"{v}" : $"{v:B16}")).ToArray());
        SlaveRows.SelectedIndex = Math.Clamp(old, 0, count - 1);
    }

    private void CellsTapped(object sender, DoubleTappedRoutedEventArgs args) => EditCells(sender, args);

    private async void EditCells(object sender, RoutedEventArgs args)
    {
        int area = AreaIndex;
        if (area >= 4 || SlaveRows.SelectedIndex < 0) return;
        int start = _firstCell + SlaveRows.SelectedIndex;
        var unit = CurrentUnit;
        bool bits = area < 2;
        var input = InputBox(bits ? "位值（0 或 1）" : "值（按顺序填入连续地址）", _bank.Read(unit.Unit, area, start, 1)[0], 4096);
        input.AcceptsReturn = true;
        input.TextWrapping = TextWrapping.Wrap;
        input.MaxHeight = 130;
        var type = OptionsBox("格式", ["16 位原始值", "Int32", "UInt32", "Float32", "Float64"], 0);
        var order = OptionsBox("字节序", PayloadField.Orders(4), 0);
        var controls = FormLine(type, order);
        controls.Visibility = bits ? Visibility.Collapsed : Visibility.Visible;
        order.IsEnabled = false;
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = Dialog($"站 {unit.Unit} · {AreaNames[area]} · 地址 {start}", new StackPanel { Width = 410, Spacing = 10, Children =
        {
            controls, input, new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Text = "多个值用空格或逗号分隔。仅改变本地从站数据。" + (bits ? "" : "原始值支持十进制、负数和 0x 前缀。") }, preview
        } }, "应用");
        ushort[]? next = null;
        void Preview()
        {
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                string[] values = input.Text.Split([' ', ',', '，', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (values.Length == 0 || values.Length > 256) throw new ArgumentException("请输入 1 至 256 个值。");
                List<ushort> words = [];
                foreach (string value in values)
                {
                    if (type.SelectedIndex == 0)
                    {
                        if (!bits && short.TryParse(value, out short signed)) words.Add((ushort)signed);
                        else words.Add((ushort)RegisterAddress.Parse(value, 3, AddressView.Zero));
                    }
                    else
                    {
                        if (order.SelectedItem is not string key) return;
                        var field = new PayloadField { Type = Enum.Parse<ValueTypeCode>((string)type.SelectedItem), Order = key };
                        var cmd = RegisterWriter.Prepare(new(), field, value, "", ModbusMode.Rtu);
                        words.AddRange(cmd.Argument.Split(' ').Select(s => (ushort)PollGroup.Parse(s, "值")));
                    }
                }
                if (bits && words.Any(w => w > 1)) throw new ArgumentException("位值只能为 0 或 1。");
                if (!unit.Areas[area].Contains(start, words.Count)) throw new ArgumentException("修改范围超出数据区。");
                next = words.ToArray();
                preview.Text = $"地址 {start} – {start + words.Count - 1}   ·   {words.Count} 项\n" +
                    string.Join(" ", words.Take(16).Select(w => bits ? $"{w}" : $"{w:X4}")) + (words.Count > 16 ? " …" : "");
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (ArgumentException ex) { preview.Text = ex.Message; }
        }
        type.SelectionChanged += (_, _) =>
        {
            order.IsEnabled = type.SelectedIndex != 0;
            order.ItemsSource = PayloadField.Orders(type.SelectedIndex == 4 ? 8 : 4);
            order.SelectedIndex = 0;
            input.Text = "";
            Preview();
        };
        order.SelectionChanged += (_, _) => Preview();
        input.TextChanged += (_, _) => Preview();
        Preview();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || next == null) return;
        _bank.Edit(unit.Unit, area, start, next);
        SaveSlave();
        RenderSlave();
    }

    private void RenderSlaveFrames()
    {
        if (FreezeSlave.IsChecked == true) return;
        _refreshingSlaveFrames = true;
        try
        {
            var frames = _lastSlave?.Recent() ?? [];
            SlaveFrames.ItemsSource = frames;
            if (frames.Length > 0) SlaveFrames.SelectedIndex = 0;
            SlaveFrameText.Text = frames.Length == 0 ? "等待主站请求…" : frames[0].Detail;
        }
        finally { _refreshingSlaveFrames = false; }
    }

    private void SelectSlaveFrame(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshingSlaveFrames || SlaveFrames.SelectedItem is not SlaveTraffic frame) return;
        FreezeSlave.IsChecked = true;
        SlaveFrameText.Text = frame.Detail;
    }

    private void RefreshSlaveLog(object sender, RoutedEventArgs args) => RenderSlaveFrames();
    private void CopySlaveLog(object sender, RoutedEventArgs args) => CopyValue(SlaveFrameText.Text);
    private void ClearSlaveLog(object sender, RoutedEventArgs args)
    {
        _lastSlave?.Clear();
        FreezeSlave.IsChecked = false;
        RenderSlave();
    }
}
