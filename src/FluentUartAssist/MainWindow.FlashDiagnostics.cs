using System.Diagnostics;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private async void CheckFlashConnection(object sender, RoutedEventArgs args)
    {
        if (!IsMsp || _flashTask != null || _closed || _exiting) return;
        if (!FlashLease.Wait(0)) { FlashSaved.Text = "另一个会话正在使用烧录工具。"; return; }
        using var cancel = new CancellationTokenSource();
        _flashTask = cancel;
        bool scan = ReferenceEquals(sender, ScanFet);
        EnableFlash(false);
        FlashSettings.IsHitTestVisible = true;
        foreach (var input in FlashConnectionInputs()) input.IsEnabled = false;
        FetStatus.Visibility = Visibility.Visible;
        EndFetTest.Visibility = ShowFlash(!scan);
        EndFetTest.IsEnabled = true;
        try
        {
            var o = CurrentFlash();
            using var locked = FlashPlan.Prepare(o, FlashOperation.Identify);
            if (scan)
            {
                FetStatus.Text = "查找 USB 调试器…";
                var probes = await FetSession.PortsAsync(o.Tool);
                FetStatus.Text = probes.Count == 0 ? "未发现 FET。" : $"检测到 {probes.Count} 个 FET。";
                var menu = ButtonMenu.Create();
                foreach (var (port, busy) in probes.Prepend((Port:"", Busy:false)))
                {
                    var item = new MenuFlyoutItem { Text = port == "" ? "自动选择唯一可用的 FET" :
                        port + (busy ? " · 已占用" : ""), IsEnabled = !busy };
                    item.Click += (_, _) => FlashProbe.Text = port;
                    menu.Items.Add(item);
                }
                ScanFet.IsEnabled = true;
                if (SettingsLayout.Visibility == Visibility.Visible) menu.ShowAt(ScanFet);
                return;
            }
            if (!await ConfirmFlash("连接诊断", $"将连续连接 20 次并读取型号，每次识别会使 CPU 复位并暂停。诊断不执行擦写。\n\n{(o.Millivolts == 0 ? "板卡外部供电" : "FET 供电 3.3 V，请确认目标允许且没有外部供电。")}\n{o.Tool}", "开始诊断"))
            {
                FetStatus.Visibility = Visibility.Collapsed;
                return;
            }

            var times = new List<double>();
            int count = 0;
            for (int i = 1; i <= 20 && !cancel.IsCancellationRequested; i++)
            {
                var watch = Stopwatch.StartNew();
                FetStatus.Text = $"正在识别 {i} / 20 · 成功 {times.Count} 次";
                try
                {
                    await using var session = await Task.Run(() =>
                        new FetSession(o.Tool, o.Probe, o.Interface, o.Millivolts, o.Speed, _ => { }));
                    double elapsed = watch.Elapsed.TotalMilliseconds;
                    var device = session.Device;
                    await Task.Run(session.Finish);
                    if (o.Model.Length > 0 && !o.Model.Equals(device.Name, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"期望 {o.Model}，实际 {device.Name}，已停止。");
                    times.Add(elapsed);
                    FlashLine($"连接诊断 {i}/20 · {device.Name} · {device.Port} · {device.Millivolts} mV · {elapsed:F0} ms", "成功");
                }
                catch (IOException ex) { FlashLine($"连接诊断 {i}/20 · {ex.Message}", "错误"); }
                count++;
            }
            FetStatus.Text = $"{(cancel.IsCancellationRequested ? "已停止" : "诊断完成")} · 成功 {times.Count}/{count}" +
                (times.Count > 0 ? $" · 含进程启动，平均 {times.Average():F0} ms，最快 {times.Min():F0} ms，最慢 {times.Max():F0} ms" : "") +
                "。逐轮结果见烧录页执行记录。";
        }
        catch (Exception ex) { FetStatus.Text = ex.Message; }
        finally
        {
            EndFetTest.Visibility = Visibility.Collapsed;
            foreach (var input in FlashConnectionInputs()) input.IsEnabled = true;
            _flashTask = null;
            EnableFlash(true);
            FlashLease.Release();
        }
    }

    private Control[] FlashConnectionInputs() => [ScanFet, TestFet, FlashTool, FindFlashTool,
        FlashInterface, FlashSupply, FlashSpeed, FlashProbe, FlashExpected];
}
