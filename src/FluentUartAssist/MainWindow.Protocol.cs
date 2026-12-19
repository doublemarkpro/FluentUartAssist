using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private string PreviousWirePath => LocalFiles.PathFor($"protocol-{_slot}.previous.json");
    private static readonly string[] WireDisplays = ["按字段", "十进制", "十六进制", "浮点数"];
    private bool _wireChoosing;

    private void ImportProtocol(object sender, RoutedEventArgs args) => LoadProtocol(false);
    private void RestoreProtocol(object sender, RoutedEventArgs args) => LoadProtocol(true);

    private async void LoadProtocol(bool restore)
    {
        if (_wireChoosing || _wireRun != null) return;
        _wireChoosing = true;
        EnableProtocolActions(false);
        try
        {
            if (restore && !File.Exists(PreviousWirePath))
            {
                Notify("当前会话还没有导入前的备份。", InfoBarSeverity.Informational);
                return;
            }
            var path = restore ? PreviousWirePath : await PickOpen(".fuaprotocol", ".json");
            if (path == null || _closed || _exiting) return;
            var next = await Task.Run(() =>
            {
                if (!restore) return WirePackage.Read(path);
                var backup = JsonSerializer.Deserialize<FrameSpec>(File.ReadAllBytes(path)) ?? throw new InvalidDataException();
                backup.Validate();
                return backup;
            });
            if (_closed || _exiting) return;
            string title = restore ? "恢复协议" : "导入协议";
            string name = next.Name.Length > 0 ? next.Name : Path.GetFileName(path);
            string preview = $"{name}\n{Packet.FormatHex(next.Header)}  ·  {CheckLabel(next)}\n" +
                $"{next.Fields.Length} 个公共字段，{next.Layouts.Length} 个分支\n\n" +
                "将替换本会话的解析规则并清空解析结果。当前规则会备份到本机，" +
                "可从「…」恢复。不会发送数据或自动开始监听。";
            if (await Dialog(title, preview, restore ? "恢复" : "导入").ShowAsync() != ContentDialogResult.Primary ||
                _closed || _exiting) return;
            ReplaceProtocol(next);
            Notify($"{title}成功。可粘贴 HEX 解析或开始监听串口。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("无法加载协议。" + ex.Message); }
        finally
        {
            _wireChoosing = false;
            if (!_closed) EnableProtocolActions(true);
        }
    }

    private void EnableProtocolActions(bool enabled)
    {
        WireToggle.IsEnabled = WireRule.IsEnabled = enabled;
        foreach (var control in WireManual.Children.Concat(WireTools.Children).OfType<Control>())
            control.IsEnabled = enabled;
    }

    private void ReplaceProtocol(FrameSpec next)
    {
        next.Validate();
        LocalFiles.Save(PreviousWirePath, _wireSpec);
        ApplyWire(next);
        WireView.SelectedIndex = 0;
        WireInput.Text = "";
    }

    private static string CheckLabel(FrameSpec spec) =>
        spec.WordCheck != null ? $"帧内字校验 @{spec.WordCheck.Offset}" : spec.Check == "" ? "无校验" : spec.Check;

    private async void ExportProtocol(object sender, RoutedEventArgs args)
    {
        if (_wireRun != null || _wireChoosing) return;
        try
        {
            if (await Dialog("导出协议", "文件包含明文帧规则、分支条件和字段定义，不含收发数据。请只与获授权的人员共享。",
                "选择保存位置").ShowAsync() != ContentDialogResult.Primary || _closed) return;
            var path = await PickSave($"Protocol-{_slot}", ".fuaprotocol", "协议包");
            if (path == null || _closed) return;
            var spec = _wireSpec;
            await Task.Run(() => File.WriteAllBytes(path, WirePackage.Export(spec)));
            Notify("已导出协议到 " + Path.GetFileName(path), InfoBarSeverity.Success);
        }
        catch (Exception ex) { Notify("协议导出失败。" + ex.Message); }
    }
}
