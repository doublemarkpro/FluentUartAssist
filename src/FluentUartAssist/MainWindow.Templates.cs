using FluentUartAssist.Core;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private string TemplatePath => LocalFiles.PathFor($"modbus-{_slot}.json");
    private DeviceTemplate Template => new(1, _groups.Select(g => g.Group).ToArray());

    private void SaveTemplate()
    {
        _boardDirty = true;
        try { Template.Save(TemplatePath); }
        catch (Exception ex) { Notify("无法保存设备模板。" + ex.Message); }
    }

    private void ApplyTemplate(DeviceTemplate template)
    {
        template.Validate();
        ResetFrames();
        _boardDirty = true;
        _groups.Clear();
        _groups.AddRange(template.Groups.Select(group => new GroupState(group)));
        SelectGroup(0);
        BusViews.SelectedItem = SelectedGroup.Group.Fields.Length > 0 ? FieldTab : RawTab;
    }

    private async Task<bool> ReplaceTemplate(DeviceTemplate data, bool demo)
    {
        var confirm = Dialog("替换当前模板",
            $"载入 {data.Groups.Length} 个读取组，共 {data.Groups.Sum(g => g.Fields.Length)} 个字段。当前配置及历史将被替换，连接方式切回模拟设备。", "载入");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || _busCancel != null || _closed) return false;
        BusSource.SelectedIndex = 0;
        if (demo) _demoBus = new();
        ApplyTemplate(data);
        SaveTemplate();
        RenderBus();
        return true;
    }

    private async void RestoreDemo() => await ReplaceTemplate(new(1, [PollGroup.Demo()]), true);

    private async void ImportTemplate()
    {
        try
        {
            if (await PickOpen(".json") is not string path || _busCancel != null || _closed) return;
            var template = await Task.Run(() => DeviceTemplate.Load(path));
            if (!_closed && _busCancel == null) await ReplaceTemplate(template, false);
        }
        catch (Exception ex) { if (!_closed) Notify("无法载入设备模板。" + ex.Message); }
    }

    private async void ExportTemplate()
    {
        try
        {
            if (await PickSave("Modbus", ".json", "设备模板") is not string path || _closed) return;
            var data = Template;
            await Task.Run(() => data.Save(path));
            if (!_closed) Notify("设备模板已导出。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { if (!_closed) Notify("导出模板失败。" + ex.Message); }
    }
}
