using System.Net;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void UseProfile(SlaveProfile profile, int selected)
    {
        _bank = new(profile);
        _lastSlave = null;
        FreezeSlave.IsChecked = false;
        LoadUnits(selected);
        SelectArea();
        UpdateSlaveControls();
        SaveSlave();
    }

    private void EditStation(object sender, RoutedEventArgs args) => ConfigureStation(false);
    private void NewStation(object sender, RoutedEventArgs args) => ConfigureStation(true);

    private async void ConfigureStation(bool add)
    {
        if (_slave != null || add && _units.Length >= 247) return;
        var profile = _bank.Snapshot();
        var old = add ? SlaveStation.Create(Enumerable.Range(1, 247).First(i => !_units.Any(u => u.Unit == i))) :
            profile.Stations[SlaveUnits.SelectedIndex];
        var id = InputBox("站号 (1–247)", old.Unit);
        var name = InputBox("名称", old.Name, 40);
        var vendor = InputBox("厂商 (ASCII)", old.Vendor, 48);
        var product = InputBox("产品", old.Product, 48);
        var revision = InputBox("版本", old.Revision, 48);
        var delay = InputBox("应答延时 (ms)", old.Delay);
        var drop = InputBox("每 N 次不应答 (0 关闭)", old.DropEvery);
        var corrupt = InputBox("每 N 次错校验 (串口)", old.CorruptEvery);
        byte[] codes = [0, 1, 2, 3, 4, 6];
        var fault = OptionsBox("异常模拟", ["正常响应", "01 非法功能", "02 非法地址", "03 非法数据值", "04 设备故障", "06 设备忙"],
            Array.IndexOf(codes, old.ExceptionCode));
        var starts = old.Areas.Select((a,i) => InputBox(AreaNames[i] + "起始地址", a.Start)).ToArray();
        var counts = old.Areas.Select(a => InputBox("数量", a.Count)).ToArray();
        var form = new StackPanel { Width = 410, Spacing = 9, Children =
        {
            FormLine(id, name), FormLine(vendor, product, revision), FormLine(delay, fault), FormLine(drop, corrupt),
            new TextBlock { Text = "地址从 0 开始，支持 0x 前缀。缩小或移动范围会移除范围外的模拟值。", TextWrapping = TextWrapping.Wrap, FontSize = 12 }
        } };
        for (int i = 0; i < 4; i++) form.Children.Add(FormLine(starts[i], counts[i]));
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        form.Children.Add(error);
        var dialog = Dialog(add ? "新增模拟站" : "配置模拟站", new ScrollViewer { Content = form }, "保存");
        SlaveProfile? changed = null;
        int selected = old.Unit;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try
            {
                selected = PollGroup.Parse(id.Text, "站号");
                var station = old with
                {
                    Vendor = vendor.Text.Trim(), Product = product.Text.Trim(), Revision = revision.Text.Trim(),
                    Name = name.Text.Trim(), Unit = selected, Delay = PollGroup.Parse(delay.Text, "应答延时"),
                    ExceptionCode = codes[fault.SelectedIndex], DropEvery = PollGroup.Parse(drop.Text, "离线间隔"),
                    CorruptEvery = PollGroup.Parse(corrupt.Text, "校验错误间隔"),
                    Areas = old.Areas.Select((a,i) => a.Resize(PollGroup.Parse(starts[i].Text, "起始地址"),
                        PollGroup.Parse(counts[i].Text, "数量"))).ToArray()
                };
                changed = new(1, profile.Stations.Where(u => add || u.Unit != old.Unit).Append(station).ToArray());
                changed.Validate();
            }
            catch (ArgumentException ex) { e.Cancel = true; error.Text = ex.Message; }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !_closed && changed != null && _slave == null)
            UseProfile(changed, selected);
    }

    private async void RemoveStation(object sender, RoutedEventArgs args)
    {
        if (_slave != null || _units.Length < 2) return;
        int unit = CurrentUnit.Unit;
        var dialog = Dialog("删除模拟站", $"确认删除站 {unit} 及其四个数据区？", "删除");
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !_closed && _slave == null)
            UseProfile(new(1, _bank.Snapshot().Stations.Where(u => u.Unit != unit).ToArray()), 0);
    }

    private void StationMenu(object sender, RoutedEventArgs args)
    {
        var menu = ButtonMenu.Create();
        void Item(string text, Action action, bool enabled)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Item("模拟重启当前站…", RestartSimulated, _slave != null);
        Item("导出从站快照…", ExportStations, true);
        Item("导入从站模板…", () => ImportStations(false), _slave == null);
        Item("恢复三站示例…", () => ImportStations(true), _slave == null);
        menu.ShowAt((FrameworkElement)sender);
    }

    private async void ExportStations()
    {
        try
        {
            if (await PickSave("Modbus-Slave", ".json", "从站快照") is not string path || _closed) return;
            var copy = _bank.Snapshot();
            await Task.Run(() => copy.Save(path));
            if (!_closed) Notify("从站快照已导出。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { if (!_closed) Notify("导出从站快照失败。" + ex.Message); }
    }

    private async void ImportStations(bool example)
    {
        try
        {
            var profile = SlaveProfile.Example();
            if (!example)
            {
                if (await PickOpen(".json") is not string path || _closed) return;
                profile = await Task.Run(() => SlaveProfile.Load(path));
            }
            if (_closed || _exiting || _slave != null) return;
            var dialog = Dialog("替换模拟站", $"将用 {profile.Stations.Length} 个站点替换已有站点及数据。主站模板不变。", "替换");
            dialog.DefaultButton = ContentDialogButton.Close;
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !_closed && _slave == null) UseProfile(profile, 0);
        }
        catch (Exception ex) { if (!_closed) Notify("从站模板加载失败。" + ex.Message); }
    }

    private async void LinkMaster(object sender, RoutedEventArgs args)
    {
        int area = AreaIndex;
        if (_slave?.Endpoint is not { } endpoint || _busCancel != null || area >= 4 || _tcp != null && !_linkedSlave) return;
        string ip = endpoint.Address.Equals(IPAddress.Any) ? "127.0.0.1" : endpoint.Address.ToString();
        var all = new CheckBox { Content = "同时添加其他在线站的同类数据区", IsChecked = _units.Count(s => s.Online) <= 32 };
        var text = new TextBlock { Width = 395, TextWrapping = TextWrapping.Wrap,
            Text = $"主站将连接 {ip}:{endpoint.Port}，从「{AreaNames[area]}」起始地址读取。复用匹配的读取组，缺少时追加最多 8 个地址的读取组。保留已有配置，重置主站本次通信数据。连接后读取一次，点「开始轮询」运行所有启用组。" };
        var confirm = Dialog("连接本机从站", new StackPanel { Spacing = 10, Children = { text, all } }, "连接并读取");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closed || _exiting || _slave == null ||
            !_slaveDrain.IsCompleted || _busCancel != null) return;
        var stations = _units.Where(s => s.Online && (all.IsChecked == true || s.Unit == CurrentUnit.Unit))
            .OrderByDescending(s => s.Unit == CurrentUnit.Unit).ToArray();
        if (stations.Length == 0) { Notify("请先启用选中的站点。"); return; }
        var next = _groups.ToList();
        int selected = -1;
        foreach (var station in stations)
        {
            var block = station.Areas[area];
            int match = next.FindIndex(g => g.Group.Enabled && g.Group.Unit == station.Unit && g.Group.Function == area + 1 &&
                g.Group.Address == block.Start && g.Group.Count <= block.Count);
            if (match < 0)
            {
                string basis = $"站 {station.Unit} · {AreaNames[area]}";
                string name = basis;
                for (int i = 2; next.Any(g => string.Equals(g.Group.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
                    name = $"{basis} ({i})";
                int count = Math.Min(8, block.Count);
                var fields = Enumerable.Range(0, count).Select(i => new PayloadField
                {
                    Name = $"地址 {block.Start + i}", Type = area < 2 ? ValueTypeCode.Bool : ValueTypeCode.UInt16,
                    ByteOffset = area < 2 ? 0 : i * 2, Bit = area < 2 ? i : 0, Length = area < 2 ? 1 : 2, Watched = i == 0
                }).ToArray();
                match = next.Count;
                next.Add(new(new PollGroup { Name = name, Function = (byte)(area + 1), Unit = station.Unit,
                    Address = block.Start, Count = count, Fields = fields }));
            }
            if (selected < 0) selected = match;
        }
        try { new DeviceTemplate(1, next.Select(g => g.Group).ToArray()).Validate(); }
        catch (ArgumentException ex) { Notify(ex.Message + "可取消同时添加其他站点，或在主站手动配置。"); return; }
        if (_tcp == null)
        {
            BusSource.SelectedIndex = 3;
            TcpHost.Text = ip;
            TcpPort.Text = endpoint.Port.ToString();
            _linkedSlave = true;
            ToggleTcp(this, new());
            await _busTask;
            if (_tcp == null || _exiting || _closed) { _linkedSlave = false; return; }
        }
        if (_slave == null || !_slaveDrain.IsCompleted) return;
        if (next.Count > _groups.Count)
        {
            _groups.AddRange(next.Skip(_groups.Count));
            SaveTemplate();
        }
        SelectGroup(selected);
        BusRole.SelectedItem = MasterRole;
        BusViews.SelectedItem = OverviewTab;
        StartBus(false);
    }
}
