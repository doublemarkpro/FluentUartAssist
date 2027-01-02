using System.Diagnostics;
using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    internal static readonly SemaphoreSlim FlashLease = new(1, 1);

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
        string tag = (string)((FrameworkElement)sender).Tag;
        await ExecuteFlash(tag);
    }

    private async Task ExecuteFlash(string tag, (int Start, int End)? read = null)
    {
        if (_closed || _exiting || _flashTask != null) return;
        if (tag != "preview" && Searchable)
        {
            string model = JLinkDevice.Text.Trim();
            if (_jlinkQuery != null || model.Length == 0 || JLinkCatalog.IsPartial(_jlinkTargets, model))
            {
                JLinkDevice.Focus(FocusState.Programmatic);
                SuggestJLinkDevices();
                FlashLine("请先选定完整 STM32 型号。连接测试无需 BIN / HEX。", "提示");
                return;
            }
            JLinkDevice.IsSuggestionListOpen = false;
        }
        if (!FlashLease.Wait(0)) { FlashLine("其他会话正在使用烧录工具。", "错误"); return; }
        using var task = new CancellationTokenSource();
        _flashTask = task;
        _previewStamp++;
        ResetStepStatus();
        EnableFlash(false);
        var timer = Stopwatch.StartNew();
        bool verified = false;
        try
        {
            bool offline = tag == "preview";
            var o = CurrentFlash();
            SaveFlashProfiles();
            var token = task.Token;
            MspWorkflow? flow = null;
            FlashOperation op;
            if (tag is not ("preview" or "Read" or "Identify"))
            {
                var steps = tag == "Program" ? SelectedSteps : Enum.Parse<MspStep>(tag);
                flow = MspWorkflow.Create(steps, o.Scope, o.RangeStart, o.RangeEnd);
                foreach (var step in MspWorkflow.Order)
                    ShowStep(step, "", flow.Has(step) ? "等待" : "跳过");
                o = o with { Steps = steps, Run = flow.Has(MspStep.Reset) };
                op = !IsMsp || flow.NeedsImage ? FlashOperation.Program : FlashOperation.Identify;
            }
            else op = offline ? FlashOperation.Preview : Enum.Parse<FlashOperation>(tag);
            FlashStatus.Text = "检查中…";
            string verb = flow != null ? string.Join(" → ", MspWorkflow.Order.Where(flow.Has).Select(StepName)) : (offline ? "离线预检" : op switch
            {
                FlashOperation.Program => "烧录并校验", FlashOperation.Verify => "仅校验",
                FlashOperation.Identify when o.Backend == FlashBackend.JFlash => "测试 SWD 连接",
                FlashOperation.Read => "读取主存储区", _ => "识别芯片"
            });
            FlashLine($"{FlashKind.SelectionBoxItem} · {verb} · {DateTime.Now:yyyy-MM-dd}");
            if (o.Backend == FlashBackend.CubeStLink && !offline)
            {
                FlashLine($"SWD · {StLinkConnection.Modes[(int)o.StMode]} · {StLinkConnection.RateLabel(o.SwdKHz)} · {StConnectionNote(o.StMode)}");
                FlashStatus.Text = "读取芯片与扇区…";
                var detected = await StmDevice.Inspect(o, token);
                if (detected.SelectedKHz is int khz) FlashLine($"调试器所选 SWD 频率 · {khz} kHz");
                FlashTarget.Text = detected.Label;
                ToolTipService.SetToolTip(FlashTarget,detected.Label);
                FlashLine(detected.Label, "成功");
                if (op == FlashOperation.Identify)
                {
                    FlashProgress.Value = 100;
                    FlashPercent.Text = "100%";
                    FlashStatus.Text = "已识别";
                    return;
                }
                o = o with { Detected = detected, Probe = detected.Probe };
            }
            if (o.Backend == FlashBackend.JFlash && o.Config.Length == 0 && !offline && op != FlashOperation.Identify)
            {
                // A restored profile or a manually typed name is only a search term
                // until matched against this installation's current Commander list.
                FlashStatus.Text = "核对 J-Link 型号…";
                var devices = await Task.Run(() => JLinkCatalog.ReadAsync(o.Tool, token), token);
                var device = devices.FirstOrDefault(d => d.Name.Equals(o.Model, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("本机 J-Link 型号库未找到该完整型号，请重新选择。");
                _jlinkTargets = devices;
                o = o with { DirectTarget = device, Tool = Path.Combine(Path.GetDirectoryName(o.Tool)!, "JLink.exe") };
                FlashLine($"J-Link Commander · {device.Name} · {device.Detail} · SWD 1000 kHz");
            }
            using var plan = await Task.Run(() => FlashPlan.Prepare(o, op, offline), token);
            if (IsMsp) flow?.CheckImage(plan.Blocks);
            foreach (var line in plan.Details) FlashLine(line);
            token.ThrowIfCancellationRequested();
            if (offline)
            {
                if (IsMsp && o.Scope == MspScope.Custom)
                    MspWorkflow.Create(MspStep.Verify, o.Scope, o.RangeStart, o.RangeEnd).CheckImage(plan.Blocks);
                FlashStatus.Text = "离线预检通过";
                FlashLine("文件预检通过，未访问硬件。", "成功");
                await ShowFlashDetails(plan);
                return;
            }
            bool msp = o.Backend == FlashBackend.Msp430;
            bool selfTest = o.SerialCheck && tag == "Program" && flow!.Has(MspStep.Write);
            var serial = _session;
            int seconds = 0;
            string expected = o.Match, query = o.Query;
            if (selfTest)
            {
                if (!o.Run || !CanSend || serial == null || serial.Options.IsLocal || _answer != null)
                    throw new InvalidOperationException("串口检查需要勾选校验后复位，在串口终端连接未占用的实际串口并停止自动应答。");
                if (string.IsNullOrWhiteSpace(expected) || !int.TryParse(o.Timeout, out seconds) || seconds is < 1 or > 120)
                    throw new InvalidOperationException("请输入串口预期文本及 1 – 120 秒超时。");
                _flashPortReserved = true;
            }
            string files = flow?.NeedsImage == true
                ? string.Join("\n", new[] { o.Slots > 0 ? o.Boot : "", o.Slots != 1 ? o.File : "" }.Where(x => x != ""))
                : "";
            if (!msp && plan.Blocks.Length > 0)
                files = string.Join("\n", plan.Details.Where(x => x.StartsWith("BOOT ·") || x.StartsWith("APP ·") || x.StartsWith("0x"))
                    .Select(line => line.Split('\n')[0]));
            if (selfTest) files += $"\n串口  {serial!.Options.PortName}  ·  {(query == "" ? "监听" : "发送 " + query)}";
            if (!msp && flow?.Has(MspStep.Erase | MspStep.Write) == true)
            {
                string connection = IsDsp ? plan.ConnectionInfo : string.Join("\n",
                    new[] { plan.ConnectionInfo, o.Config, o.Probe.Length > 0 ? "SN " + o.Probe : "请只连接一台调试器" }
                        .Where(s => s.Length > 0));
                if (IsDsp) connection += "\n使用当前 TI 工具的默认 Flash 时钟设置，请确认与板卡相符。";
                string caution = $"请核对实际芯片与调试器。{(plan.Warning.Length > 0 ? plan.Warning : "仅执行所选步骤，写入前不会自动擦除。")}\n{connection}";
                if (!await ConfirmFlash($"{verb} · {plan.Target}", $"{caution.Trim()}\n\n{files}\n\n工具  {o.Tool}", "确认执行"))
                    throw new OperationCanceledException();
            }
            token.ThrowIfCancellationRequested();
            if (selfTest && serial != _session) throw new InvalidOperationException("串口连接已变化，请重新操作。");
            FlashStatus.Text = verb + "…";
            void Report(string s) => DispatcherQueue.TryEnqueue(() => FlashLine(s));
            long after = _vm.Log.State.LastId;
            if (msp)
            {
                FlashLine("正在连接 FET，识别会复位并暂停 CPU。");
                await using var fet = await Task.Run(() => new FetSession(o.Tool, o.Probe, o.Interface, o.Millivolts, o.Speed, Report), token);
                var d = fet.Device;
                FlashLine(d.ToString(), "成功");
                FlashTarget.Text = $"{d.Name} · {d.Port} · {d.Millivolts} mV";
                if (o.Model.Length > 0 && !o.Model.Equals(d.Name, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("与预期型号不一致，已停止。");
                _lastFet = d;
                if (SelectedArea == MspScope.Main) SetFlashRange(d.Start, d.End - 1);
                token.ThrowIfCancellationRequested();
                if (op == FlashOperation.Read)
                {
                    var range = read ?? (d.Start, d.End);
                    var bytes = await Task.Run(() => MspWorkflow.Read(fet, d, range.Start, range.End, token), token);
                    _flashReadback = new(range.Start, bytes);
                    FlashLine($"读回 {_flashReadback}，结果仅保存在内存中。", "成功");
                    await Task.Run(fet.Reset, token);
                }
                else if (flow != null)
                {
                    string scope = flow.Describe(d, plan.Blocks);
                    FlashLine(scope);
                    if (flow.Has(MspStep.Erase) && flow.Scope != MspScope.Image &&
                        !await ConfirmFlash("确认擦除范围", $"{d}\n\n{scope}\n{files}\n\n请勿在写入期间断电。", "确认执行"))
                        throw new OperationCanceledException();
                    var progress = new Progress<MspProgress>(p =>
                    {
                        if (_flashTask == task) UpdateFlashProgress(flow, p);
                    });
                    await Task.Run(() => flow.Execute(fet, d, plan.Blocks, ((IProgress<MspProgress>)progress).Report,
                        token, () => after = _vm.Log.State.LastId), token);
                }
                await Task.Run(fet.Finish);
            }
            else
            {
                await plan.RunStepsAsync(async command =>
                {
                    FlashLine(command.Label);
                    if (command.Step == MspStep.Reset) after = _vm.Log.State.LastId;
                    await command.RunAsync(o.Tool, Report);
                }, p => UpdateFlashProgress(flow!, p), token);
            }
            verified = flow?.Has(MspStep.Verify) == true;
            if (o.Backend == FlashBackend.JFlash && o.Config.Length == 0)
                RememberJLinkModel(o.Model.ToUpperInvariant());
            FlashProgress.Value = 100;
            FlashPercent.Text = "100%";
            string result = op == FlashOperation.Identify && o.Backend == FlashBackend.JFlash
                ? "连接测试通过 · 已释放调试器" : verb + "完成";
            FlashStatus.Text = flow != null && MspWorkflow.Order.Count(flow.Has) > 1 ? $"已完成 · {MspWorkflow.Order.Count(flow.Has)} 步" : result;
            FlashLine($"{result} · {timer.Elapsed.TotalSeconds:F2} s", "成功");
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
            if (_activeStep != MspStep.None) ShowStep(_activeStep, "", "已停止");
            FlashLine(FlashStatus.Text + "。已执行的写入不会回滚。");
        }
        catch (Exception ex)
        {
            FlashStatus.Text = verified ? "烧录完成，串口检查失败" : "操作未完成";
            if (_activeStep != MspStep.None) ShowStep(_activeStep, "错误", "失败");
            FlashLine(FlashStatus.Text + " · " + ex.Message, "错误");
        }
        finally
        {
            _flashTask = null;
            _flashPortReserved = false;
            FlashLease.Release();
            FlashProgress.IsIndeterminate = false;
            FlashStop.IsEnabled = false;
            EnableFlash(true);
            foreach (var (step, card) in _stepCards)
                if (card.Caption.Text == "等待") ShowStep(step, "", "未执行");
            // A quick start invalidates any debounced preview. Restore the file details without clearing the result.
            if (!_closed && !_exiting && _previewPending) await PreviewFlashFiles(CurrentFlash());
        }
    }
}
