using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _flashTask;
    private FlashBackend? _flashKind;
    private bool _flashPortReserved;
    private readonly Dictionary<FlashBackend, FlashOptions> _flashProfiles = [];
    private string FlashProfilePath => Path.ChangeExtension(_settingsPath, ".fbflash");
    private static Visibility ShowFlash(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void OpenFlash(object sender, RoutedEventArgs args)
    {
        HideWorkspaces();
        NavFlash.IsChecked = true;
        FlashLayout.Visibility = Visibility.Visible;
        Heading.Text = "固件烧录";
        if (_flashKind == null)
        {
            try
            {
                if (File.Exists(FlashProfilePath))
                    foreach (var item in JsonSerializer.Deserialize<FlashOptions[]>(File.ReadAllText(FlashProfilePath)) ?? [])
                        if (item != null && Enum.IsDefined(item.Backend)) _flashProfiles[item.Backend] = item;
            }
            catch (Exception ex) { FlashLine("无法恢复烧录设置 · " + ex.Message); }
            FlashLog.SizeChanged += (_, _) => FlashScroll.ChangeView(null, FlashScroll.ScrollableHeight, null, true);
            FlashKind.SelectedIndex = 0;
        }
        SyncRail();
    }

    private void ResizeFlash(object sender, SizeChangedEventArgs e)
    {
        if (FlashResult == null) return;
        bool narrow = e.NewSize.Width < 755;
        Grid.SetRow(FlashResult, narrow ? 1 : 0);
        Grid.SetColumn(FlashResult, narrow ? 0 : 1);
        Grid.SetColumnSpan(FlashResult, narrow ? 2 : 1);
        Grid.SetColumnSpan(FlashForm, narrow ? 2 : 1);
        FlashResult.Height = narrow ? Math.Clamp(e.NewSize.Height * .32, 112, 220) : double.NaN;
        FlashResult.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
    }

    private FlashOptions CurrentFlash() => new(_flashKind!.Value, FlashTool.Text.Trim(), FlashConfig.Text.Trim(),
        FlashProbe.Text.Trim(), _flashKind == FlashBackend.C2000 ? (FlashDsp.SelectedIndex == 1 ? "F28035" : "F2806") : FlashExpected.Text.Trim(),
        FlashFile.Text.Trim(), FlashAddress.Text.Trim(), FlashBoot.Text.Trim(), FlashBootAddress.Text.Trim(),
        FlashSlots.SelectedIndex, FlashInterface.SelectedIndex switch { 1 => 0, 2 => 1, _ => 3 },
        FlashSupply.SelectedIndex == 1 ? 3300 : 0, FlashSpeed.SelectedIndex - 1, FlashRun.IsChecked == true);

    private void SwitchFlash(object sender, SelectionChangedEventArgs e)
    {
        if (FlashKind.SelectedIndex < 0) return;
        if (_flashKind is { } old) _flashProfiles[old] = CurrentFlash();
        var kind = (FlashBackend)FlashKind.SelectedIndex;
        _flashKind = kind;
        bool msp = kind == FlashBackend.Msp430, dsp = kind == FlashBackend.C2000, j = kind == FlashBackend.JFlash;
        var p = _flashProfiles.GetValueOrDefault(kind);
        FlashToolTitle.Text = msp ? "TI MSPDebugStack · 32 位" : FlashPlan.Exe(kind);
        FlashTool.Text = p?.Tool ?? "";
        FlashConfig.Text = p?.Config ?? "";
        FlashConfig.PlaceholderText = j ? "本地 J-Flash 工程 (.jflash)" : "目标配置 (.ccxml)";
        FlashMsp.Visibility = FlashSlots.Visibility = FlashExpected.Visibility =
            FlashRead.Visibility = FlashReset.Visibility = ShowFlash(msp);
        FlashId.Visibility = ShowFlash(!dsp && !j);
        FlashVerify.Visibility = ShowFlash(msp || dsp || j);
        FlashConfigRow.Visibility = ShowFlash(j || dsp);
        FlashDsp.Visibility = ShowFlash(dsp);
        FlashDsp.SelectedIndex = p?.Model == "F28035" ? 1 : 0;
        FlashProbeRow.Visibility = ShowFlash(!dsp && kind != FlashBackend.CubeJLink);
        Grid.SetColumnSpan(FlashProbe, msp ? 1 : 2);
        FlashProbe.PlaceholderText = msp ? "FET 端口（自动）" : "探针序列号（单探针可留空）";
        FlashProbe.Text = p?.Probe ?? "";
        FlashExpected.Text = msp ? p?.Model ?? "" : "";
        FlashFile.PlaceholderText = dsp ? "C28x · OUT / ELF" : msp ? "APP · HEX / BIN" : "内部 Flash · HEX / BIN";
        FlashHint.Text = kind switch
        {
            FlashBackend.Msp430 => "识别可能复位并暂停芯片。外部供电时请连接电压检测线。仅改写主存储区，保留映像空洞。",
            FlashBackend.JFlash => "使用已授权的 J-Flash。仅选可信的内部 Flash 工程，烧录前请在工程内核对擦除扇区。",
            FlashBackend.C2000 => "使用 CCS 或 UniFlash 的 DSLite。请选择匹配的单芯片配置，按 C28x 字地址检查 Flash 映像。",
            FlashBackend.CubeJLink => "CubeProgrammer · SWD。请安装 J-Link 软件并仅连接一支探针。",
            _ => "CubeProgrammer · SWD。多探针时请指定 ST-LINK 序列号。"
        };
        FlashInterface.SelectedIndex = p?.Interface switch { 0 => 1, 1 => 2, _ => 0 };
        FlashSpeed.SelectedIndex = Math.Clamp((p?.Speed ?? -1) + 1, 0, 3);
        FlashSupply.SelectedIndex = 0;
        FlashSlots.SelectedIndex = Math.Clamp(p?.Slots ?? 0, 0, 2);
        FlashFile.Text = p?.File ?? "";
        FlashAddress.Text = p?.Address ?? "";
        FlashBoot.Text = p?.Boot ?? "";
        FlashBootAddress.Text = p?.BootAddress ?? "";
        FlashRun.IsChecked = p?.Run ?? true;
        FlashSerial.IsChecked = false;
        ToggleFlashSerial(this, new());
        UpdateFlashRows();
        FlashStatus.Text = "就绪";
        if (FlashTool.Text.Length == 0) FlashTool.Text = LocateFlashTool(kind).FirstOrDefault() ?? "";
    }

    private static IEnumerable<string> LocateFlashTool(FlashBackend kind)
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        static IEnumerable<string> Find(string folder, string mask, string tail)
        {
            if (!Directory.Exists(folder)) return [];
            try { return Directory.GetDirectories(folder, mask).OrderDescending().Select(p => Path.Combine(p, tail)).Where(File.Exists); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return []; }
        }
        string ti = Path.Combine(Path.GetPathRoot(pf)!, "ti");
        return kind switch
        {
            FlashBackend.Msp430 => new[] { Environment.GetEnvironmentVariable("MSP430_DLL") ?? "",
                Path.Combine(x86, @"Elprotronic\MSP430\FET-Pro430\MSP430-TI.dll") }.Where(File.Exists)
                .Concat(Find(Path.Combine(x86,"IAR Systems"), "*", @"430\bin\MSP430.dll")),
            FlashBackend.C2000 => Find(ti, "uniflash*", @"ccs_base\DebugServer\bin\DSLite.exe")
                .Concat(Find(ti, "ccs*", @"ccs\ccs_base\DebugServer\bin\DSLite.exe")),
            FlashBackend.JFlash => Find(Path.Combine(pf, "SEGGER"), "JLink*", "JFlash.exe")
                .Concat(Find(Path.Combine(x86, "SEGGER"), "JLink*", "JFlash.exe")),
            _ => new[] { Path.Combine(pf, @"STMicroelectronics\STM32Cube\STM32CubeProgrammer\bin\STM32_Programmer_CLI.exe") }.Where(File.Exists)
        };
    }

    private void FindFlash(object sender, RoutedEventArgs args)
    {
        var paths = LocateFlashTool(_flashKind!.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) { FlashLine("未在默认位置找到工具，请浏览选择。"); return; }
        if (paths.Length == 1) { FlashTool.Text = paths[0]; FlashLine("找到 " + paths[0]); return; }
        var menu = new MenuFlyout();
        foreach (var path in paths)
        {
            var item = new MenuFlyoutItem { Text = path };
            item.Click += (_, _) => FlashTool.Text = path;
            menu.Items.Add(item);
        }
        menu.ShowAt(FindFlashTool);
    }

    private async void PickFlash(object sender, RoutedEventArgs args)
    {
        bool msp = _flashKind == FlashBackend.Msp430, dsp = _flashKind == FlashBackend.C2000;
        var tag = (string)((Button)sender).Tag;
        var field = tag switch { "tool" => FlashTool, "config" => FlashConfig, "boot" => FlashBoot, _ => FlashFile };
        try
        {
            string[] types = tag switch
            {
                "tool" => [msp ? ".dll" : ".exe"],
                "config" => [dsp ? ".ccxml" : ".jflash"],
                _ => dsp ? [".out", ".elf"] : msp ? [".hex", ".bin", ".a43", ".ihex"] : [".hex", ".bin"]
            };
            if (await PickOpen(types) is { } path && !_closed) field.Text = path;
        }
        catch (Exception ex) { FlashLine(ex.Message); }
    }

    private void FlashPathChanged(object sender, TextChangedEventArgs args) => UpdateFlashRows();
    private void SelectFlashSlots(object sender, SelectionChangedEventArgs args) => UpdateFlashRows();
    private void UpdateFlashRows()
    {
        if (_flashKind == null || FlashAddress == null) return;
        bool msp = _flashKind == FlashBackend.Msp430;
        FlashBootRow.Visibility = ShowFlash(msp && FlashSlots.SelectedIndex > 0);
        FlashFileRow.Visibility = ShowFlash(!msp || FlashSlots.SelectedIndex != 1);
        FlashBootName.Visibility = FlashBootRow.Visibility;
        FlashFileName.Visibility = FlashFileRow.Visibility;
        string Caption(string role, TextBox field)
        {
            var path = field.Text.Trim();
            return role + (path.Length == 0 ? "  ·  未选择" : "  ·  " + Path.GetFileName(path)) +
                (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ? "  ·  基址 (HEX)" : "");
        }
        FlashBootName.Text = Caption("BOOT", FlashBoot);
        FlashFileName.Text = Caption(msp ? "APP" : "文件", FlashFile);
        FlashAddress.Visibility = ShowFlash(FlashFile.Text.Trim().EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
        FlashBootAddress.Visibility = ShowFlash(FlashBoot.Text.Trim().EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
        foreach (var field in new[] { FlashFile, FlashBoot })
            ToolTipService.SetToolTip(field, field.Text.Length > 0 ? field.Text : field.PlaceholderText);
    }

    private void ToggleFlashSerial(object sender, RoutedEventArgs args) =>
        FlashSerialOptions.Visibility = ShowFlash(FlashSerial.IsChecked == true);

    private void FlashLine(string message)
    {
        if (_closed) return;
        FlashEmpty.Visibility = Visibility.Collapsed;
        string line = $"{DateTime.Now:HH:mm:ss}  {message.TrimEnd()}\n";
        _flashReport.Append(line);
        if (_flashReport.Length > 2_000_000) _flashReport.Remove(0, 100_000);
        int hash = line.IndexOf("\nSHA-256  ", StringComparison.Ordinal);
        if (hash >= 0 && line.Length >= hash + 22) line = line[..(hash + 22)] + "…\n";
        string text = FlashLog.Text + line;
        FlashLog.Text = text.Length > 64000 ? text[^60000..] : text;
        DispatcherQueue.TryEnqueue(() => FlashScroll.ChangeView(null, FlashScroll.ScrollableHeight, null, true));
    }

    private readonly System.Text.StringBuilder _flashReport = new();

    private void ClearFlash(object sender, RoutedEventArgs args)
    {
        _flashReport.Clear();
        FlashLog.Text = "";
        FlashEmpty.Visibility = Visibility.Visible;
    }

    private async void ExportFlash(object sender, RoutedEventArgs args)
    {
        try
        {
            if (await PickSave($"FluentBench-{DateTime.Now:yyyyMMdd-HHmmss}", ".txt", "烧录记录") is string path)
                await File.WriteAllTextAsync(path, _flashReport.ToString());
        }
        catch (Exception ex) { Notify(ex.Message); }
    }
}
