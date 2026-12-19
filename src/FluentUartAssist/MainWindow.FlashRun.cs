using System.Diagnostics;
using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private static readonly SemaphoreSlim FlashLease = new(1, 1);

    private void StopFlash(object sender, RoutedEventArgs args)
    {
        FlashStop.IsEnabled = false;
        _flashTask?.Cancel();
        FlashLine("已请求停止，正在等待当前区块或厂商命令完成。");
    }

    private async Task<bool> ConfirmFlash(string title, string message, string action)
    {
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var dialog = Dialog(title, new ScrollViewer { Content = text, MaxHeight = 380 }, action);
        dialog.DefaultButton = ContentDialogButton.Close;
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void FlashAction(object sender, RoutedEventArgs args)
    {
        if (_closed || _exiting || _flashTask != null) return;
        if (!FlashLease.Wait(0)) { FlashLine("其他会话正在使用烧录工具。"); return; }
        using var task = new CancellationTokenSource();
        _flashTask = task;
        var timer = Stopwatch.StartNew();
        FlashForm.IsEnabled = FlashKind.IsEnabled = FlashPreview.IsEnabled = FlashId.IsEnabled = FlashReset.IsEnabled = FlashRead.IsEnabled = FlashVerify.IsEnabled =
            FlashStart.IsEnabled = FlashClear.IsEnabled = false;
        FlashProgress.Visibility = Visibility.Visible;
        FlashProgress.IsIndeterminate = true;
        FlashStop.IsEnabled = true;
        bool verified = false;
        try
        {
            string tag = (string)((Button)sender).Tag;
            bool offline = tag == "preview";
            FlashOperation op = offline ? FlashOperation.Program : Enum.Parse<FlashOperation>(tag);
            var o = CurrentFlash();
            _flashProfiles[o.Backend] = o with { Millivolts = 0 };
            LocalFiles.Save(FlashProfilePath, _flashProfiles.Values.ToArray());
            var token = task.Token;
            FlashStatus.Text = "检查中…";
            FlashLine($"── {FlashKind.SelectionBoxItem} · {DateTime.Now:yyyy-MM-dd} ──");
            using var plan = await Task.Run(() => FlashPlan.Prepare(o, op, offline), token);
            foreach (var line in plan.Details) FlashLine(line);
            token.ThrowIfCancellationRequested();
            if (offline)
            {
                FlashStatus.Text = "离线预检通过";
                FlashLine("文件预检通过，未访问硬件。实际器件、授权与供电仍需确认。");
                return;
            }
            bool msp = o.Backend == FlashBackend.Msp430;
            bool selfTest = FlashSerial.IsChecked == true && op == FlashOperation.Program;
            var serial = _session;
            int seconds = 0;
            string expected = FlashMatch.Text, query = FlashQuery.Text;
            if (selfTest)
            {
                if (!o.Run || !CanSend || serial == null || serial.Options.IsLocal || _answer != null)
                    throw new InvalidOperationException("串口检查需要勾选校验后运行，并连接未占用的实际串口，停止自动应答。");
                if (string.IsNullOrWhiteSpace(expected) || !int.TryParse(FlashTimeout.Text, out seconds) || seconds is < 1 or > 120)
                    throw new InvalidOperationException("请输入串口预期文本及 1 – 120 秒超时。");
                _flashPortReserved = true;
            }
            string verb = op switch
            {
                FlashOperation.Program => "烧录并校验", FlashOperation.Verify => "仅校验",
                FlashOperation.Read => "读取主存储区", FlashOperation.Reset => "复位运行", _ => "识别芯片"
            };
            string action = msp ? "连接 FET" : verb;
            string? readPath = null;
            if (op == FlashOperation.Read && (readPath = await PickSave("MSP430-Main", ".bin", "主存储区")) == null)
                throw new OperationCanceledException();
            string caution = msp
                ? $"连接会复位并暂停 CPU。{(o.Millivolts == 0 ? "使用外部供电。" : "FET 将提供 3.3 V，请先确认板卡允许且没有外部供电。")}\n端口  {(o.Probe.Length == 0 ? "自动" : o.Probe)}  ·  型号  {(o.Model.Length == 0 ? "自动识别" : o.Model)}"
                : $"请核对实际芯片与探针。{(op == FlashOperation.Program ? plan.Warning : "调试连接可能复位或暂停芯片。")}\n{o.Config}\n{o.Probe}";
            string files = op is FlashOperation.Program or FlashOperation.Verify
                ? string.Join("\n", new[] { msp && o.Slots > 0 ? o.Boot : "", !msp || o.Slots != 1 ? o.File : "" }.Where(x => x != ""))
                : "";
            if (!msp && plan.Blocks.Length > 0)
                files += $"\n0x{plan.Blocks[0].Address:X8} – 0x{plan.Blocks[^1].End - 1:X8}";
            if (selfTest) files += $"\n串口  {serial!.Options.PortName}  ·  {(query == "" ? "监听" : "发送 " + query)}";
            if (!await ConfirmFlash($"{verb} · {plan.Target}", $"{caution.Trim()}\n\n{files}\n\n工具  {o.Tool}", action))
                throw new OperationCanceledException();
            token.ThrowIfCancellationRequested();
            if (selfTest && serial != _session) throw new InvalidOperationException("串口连接已变化，请重新操作。");
            FlashStatus.Text = verb + "…";
            FlashLine(verb + " · " + o.Tool);
            void Report(string s) => DispatcherQueue.TryEnqueue(() => FlashLine(s));
            long after = _vm.Log.State.LastId;
            if (msp)
            {
                using var fet = await Task.Run(() => new FetSession(o.Tool, o.Probe, o.Interface, o.Millivolts, o.Speed, Report), token);
                var d = fet.Device;
                FlashLine(d.ToString());
                if (o.Model.Length > 0 && !o.Model.Equals(d.Name, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("与预期型号不一致，已停止。");
                token.ThrowIfCancellationRequested();
                if (op == FlashOperation.Read)
                {
                    var data = await Task.Run(() =>
                    {
                        using var bytes = new MemoryStream();
                        for (int addr = d.Start; addr < d.End; addr += 1024)
                        {
                            token.ThrowIfCancellationRequested();
                            bytes.Write(fet.Read(addr, Math.Min(1024, d.End - addr)));
                        }
                        return bytes.ToArray();
                    }, token);
                    await File.WriteAllBytesAsync(readPath!, data, token);
                    FlashLine($"读回 {data.Length:N0} B，BIN 基址 0x{d.Start:X}，请妥善保存。");
                }
                else if (op == FlashOperation.Reset) await Task.Run(fet.Reset, token);
                else if (op != FlashOperation.Identify)
                {
                    int[] pages = d.Pages(plan.Blocks);
                    if (op == FlashOperation.Program)
                    {
                        var range = $"0x{pages[0]:X} – 0x{Math.Min(d.End, pages[^1] + d.PageSize) - 1:X}";
                        string scope = $"{range} 内的 {pages.Length} 个{(d.Fram ? " FRAM 区块" : " Flash 扇区")}，共 {plan.Blocks.Sum(x => x.Data.Length):N0} B 映像数据。";
                        FlashLine(scope);
                        if (!await ConfirmFlash("确认实际目标", $"{d}\n\n{scope}\n{files}\n\n改写前会读取原内容。擦写期间请勿断电或拔出探针。", "开始烧录"))
                            throw new OperationCanceledException();
                    }
                    await Task.Run(() =>
                    {
                        MspProgrammer.Apply(fet, d, plan.Blocks, op == FlashOperation.Verify, false, Report, token);
                        if (o.Run && op == FlashOperation.Program)
                        {
                            after = _vm.Log.State.LastId;
                            fet.Reset();
                            Report("已复位运行");
                        }
                    }, token);
                }
                await Task.Run(fet.Finish);
            }
            else
            {
                FlashStop.IsEnabled = false;
                FlashLine("厂商命令执行中，请等待结束。");
                await plan.RunAsync(o.Tool, Report);
            }
            verified = op == FlashOperation.Program;
            FlashStatus.Text = verb + "完成";
            FlashLine($"{verb}完成 · {timer.Elapsed.TotalSeconds:F2} s");
            if (selfTest)
            {
                FlashStop.IsEnabled = true;
                FlashStatus.Text = "检查串口…";
                if (query.Length > 0)
                {
                    await Task.Delay(600, token);
                    if (_session != serial) throw new IOException("原串口已断开。");
                    after = _vm.Log.State.LastId;
                    await serial!.SendAsync(Encoding.UTF8.GetBytes(query.Replace(@"\r", "\r").Replace(@"\n", "\n")), token);
                }
                var match = new FlashSerialMatch(after, RxEncoding.EncodingFor(), expected);
                var until = Stopwatch.StartNew();
                bool matched = false;
                while (until.Elapsed < TimeSpan.FromSeconds(seconds))
                {
                    if (serial != _session) throw new IOException("原串口已断开。");
                    if (await Task.Run(() => match.Check(_vm.Log), token)) { matched = true; break; }
                    await Task.Delay(100, token);
                }
                if (!matched) throw new IOException("未在超时前匹配预期文本。");
                FlashLine("串口自检通过 · " + serial!.Options.PortName);
                FlashStatus.Text = "烧录及串口检查通过";
            }
        }
        catch (OperationCanceledException)
        {
            FlashStatus.Text = verified ? "烧录完成，已取消串口检查" : "已停止";
            FlashLine(FlashStatus.Text + "。已执行的写入不会回滚。");
        }
        catch (Exception ex)
        {
            FlashStatus.Text = verified ? "烧录完成，串口检查失败" : "操作未完成";
            FlashLine(FlashStatus.Text + " · " + ex.Message);
        }
        finally
        {
            _flashTask = null;
            _flashPortReserved = false;
            FlashLease.Release();
            FlashProgress.IsIndeterminate = false;
            FlashProgress.Visibility = Visibility.Collapsed;
            FlashStop.IsEnabled = false;
            FlashForm.IsEnabled = FlashKind.IsEnabled = FlashPreview.IsEnabled = FlashId.IsEnabled = FlashReset.IsEnabled = FlashRead.IsEnabled = FlashVerify.IsEnabled =
                FlashStart.IsEnabled = FlashClear.IsEnabled = true;
        }
    }
}
