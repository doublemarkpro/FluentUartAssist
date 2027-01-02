using System.Text.Json;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _flashTask;
    private FlashBackend? _flashKind;
    private bool _flashPortReserved, _flashUpdating;
    private readonly Dictionary<FlashBackend, FlashOptions> _flashProfiles = [];
    private string FlashProfilePath => Path.ChangeExtension(_settingsPath, ".fbflash");
    private static Visibility ShowFlash(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    private string _bootPath = "", _appPath = "", _customFrom = "", _customTo = "";
    private int _previewStamp;
    private bool _previewPending;
    private MspDevice? _lastFet;
    private bool IsMsp => _flashKind == FlashBackend.Msp430;
    private bool IsDsp => _flashKind == FlashBackend.C2000;
    private int SelectedSlots => UseBoot.IsChecked == true ? UseApp.IsChecked == true ? 2 : 1 : UseApp.IsChecked == true ? 0 : -1;
    private MspScope SelectedArea => (MspScope)FlashScope.SelectedIndex;

    private void OpenFlash(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(FlashLayout)) { NavFlash.IsChecked = false; return; }
        HideWorkspaces();
        NavFlash.IsChecked = true;
        FlashLayout.Visibility = Visibility.Visible;
        EnsureFlash();
        if (_flashTask == null) { RefreshFlash(); SaveFlashProfiles(); }
        SyncRail();
    }

    private void EnsureFlash()
    {
        if (_flashKind != null) return;
        try
        {
            if (File.Exists(FlashProfilePath))
                foreach (var item in JsonSerializer.Deserialize<FlashOptions[]>(File.ReadAllText(FlashProfilePath)) ?? [])
                    if (item != null && Enum.IsDefined(item.Backend)) _flashProfiles[item.Backend] = item;
        }
        catch (Exception ex) { FlashLine("无法恢复烧录设置 · " + ex.Message, "错误"); }
        BuildFlashSteps();
        FlashSupply.SelectionChanged += (_, _) =>
        {
            FlashSupplyHint.Visibility = ShowFlash(FlashSupply.SelectedIndex == 1);
            if (IsMsp) RefreshFlash();
        };
        FlashLog.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed) FlashScroll.ChangeView(null, FlashScroll.ScrollableHeight, null, true);
        });
        FlashPageLayout.ItemsSource = StmFlash.LayoutNames;
        StModeSettings.ItemsSource = StModeQuick.ItemsSource = StLinkConnection.Modes;
        StRateSettings.ItemsSource = StRateQuick.ItemsSource = StLinkConnection.Rates.Select(StLinkConnection.RateLabel).ToArray();
        FlashPageLayout.SelectionChanged += (_, _) => ClearStmCheck();
        // A detached flash page can stay visible while its project is changed in Settings.
        FlashConfig.RegisterPropertyChangedCallback(TextBox.TextProperty, (_, _) =>
        {
            ClearStmCheck();
            if (!_flashUpdating && _flashKind == FlashBackend.JFlash) ConfigureStepNames(FlashBackend.JFlash);
            RefreshFlash();
        });
        FlashTool.RegisterPropertyChangedCallback(TextBox.TextProperty, (_, _) =>
        {
            ClearStmCheck();
            ResetJLinkCatalog();
        });
        DspChip.ItemsSource = FlashDsp.ItemsSource = new[] { "F2806", "F28035" };
        DspAdapter.ItemsSource = FlashDspProbe.ItemsSource = Enum.GetValues<C2000Probe>()
            .Select(p => p == C2000Probe.Custom ? "自定义配置" : p.ToString()).ToArray();
        FlashSettingsKind.ItemsSource = FlashKind.Items.Cast<ComboBoxItem>().Select(c => (string)c.Content).ToArray();
        FlashKind.SelectedIndex = (int)_flashProfiles.Keys.FirstOrDefault();
    }

    private void FlashGoSettings(object sender, RoutedEventArgs args)
    {
        OpenSettings(sender, args);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || SettingsLayout.Visibility != Visibility.Visible) return;
            SettingsLayout.UpdateLayout();
            var offset = FlashSettings.TransformToVisual((UIElement)SettingsLayout.Content).TransformPoint(new Windows.Foundation.Point()).Y;
            SettingsLayout.ChangeView(null, Math.Max(0, offset - 8), null, true);
        });
    }

    private void SelectFlashSettings(object sender, SelectionChangedEventArgs e)
    {
        if (!_flashUpdating && FlashSettingsKind.SelectedIndex >= 0) FlashKind.SelectedIndex = FlashSettingsKind.SelectedIndex;
    }

    private void SaveFlashClicked(object sender, RoutedEventArgs args) => SaveFlashProfiles();

    private void SaveFlashProfiles()
    {
        if (_flashKind is not { } kind || _flashUpdating) return;
        try
        {
            _flashProfiles[kind] = FlashProfile();
            LocalFiles.Save(FlashProfilePath, _flashProfiles.Values.OrderByDescending(x => x.Backend == kind).ToArray());
            FlashSaved.Text = $"已保存到本机 · {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex) { FlashSaved.Text = "保存失败 · " + ex.Message; }
    }

    private FlashOptions FlashProfile()
    {
        var options = CurrentFlash();
        // A search fragment is not a device to restore for the next connection.
        if (options.Backend == FlashBackend.JFlash && options.Config.Length == 0 &&
            (_jlinkQuery != null || JLinkCatalog.IsPartial(_jlinkTargets, options.Model)))
            return options with { Model = "" };
        return options;
    }

    private FlashOptions CurrentFlash() => new(_flashKind!.Value, FlashTool.Text.Trim(), FlashConfig.Text.Trim(),
        FlashProbe.Text.Trim(), IsDsp ? (string)DspChip.SelectedItem :
            _flashKind == FlashBackend.JFlash ? JLinkDevice.Text.Trim() : FlashExpected.Text.Trim(),
        _appPath, FlashAddress.Text.Trim(), _bootPath, FlashBootAddress.Text.Trim(), IsDsp ? 0 : SelectedSlots,
        FlashInterface.SelectedIndex switch { 1 => 0, 2 => 1, _ => 3 },
        FlashSupply.SelectedIndex == 1 ? 3300 : 0, FlashSpeed.SelectedIndex - 1, SelectedSteps.HasFlag(MspStep.Reset))
    {
        DspProbe = IsDsp ? (C2000Probe)DspAdapter.SelectedIndex : null,
        RecentModels = _flashKind == FlashBackend.JFlash ? _recentModels : [],
        StMode = (StLinkMode)StModeSettings.SelectedIndex,
        SwdKHz = StLinkConnection.Rates[Math.Max(0, StRateSettings.SelectedIndex)],
        StepWorkflow = true, Layout = (StmLayout)Math.Max(0, FlashPageLayout.SelectedIndex),
        Steps = SelectedSteps, Scope = SelectedArea, RangeStart = _customFrom, RangeEnd = _customTo,
        SerialCheck = FlashSerial.IsChecked == true, Query = FlashQuery.Text, Match = FlashMatch.Text, Timeout = FlashTimeout.Text
    };

    private void SetDspSelection(int chip, int probe)
    {
        DspChip.SelectedIndex = FlashDsp.SelectedIndex = chip;
        DspAdapter.SelectedIndex = FlashDspProbe.SelectedIndex = probe;
        FlashConfigRow.Visibility = ShowFlash(_flashKind == FlashBackend.JFlash || IsDsp && probe == (int)C2000Probe.Custom);
    }

    private void ChangeDsp(object sender, SelectionChangedEventArgs e)
    {
        if (_flashUpdating || !IsDsp || _flashTask != null || sender is not ComboBox { SelectedIndex: >= 0 } source) return;
        _flashUpdating = true;
        try
        {
            bool chip = source == DspChip || source == FlashDsp;
            SetDspSelection(chip ? source.SelectedIndex : DspChip.SelectedIndex,
                chip ? DspAdapter.SelectedIndex : source.SelectedIndex);
        }
        finally { _flashUpdating = false; }
        RefreshFlash();
        SaveFlashProfiles();
    }

    private void SwitchFlash(object sender, SelectionChangedEventArgs e)
    {
        if (FlashKind.SelectedIndex < 0 || _flashUpdating) return;
        if (_flashKind is { } old) _flashProfiles[old] = FlashProfile();
        _flashUpdating = true;
        var kind = (FlashBackend)FlashKind.SelectedIndex;
        _fileDrops.GetValueOrDefault(FlashLayout)?.CancelPending();
        _flashKind = kind;
        FlashSettingsKind.SelectedIndex = FlashKind.SelectedIndex;
        FlashSaved.Text = "按当前会话保存在本机。";
        bool msp = IsMsp, dsp = kind == FlashBackend.C2000, j = kind == FlashBackend.JFlash;
        var p = _flashProfiles.GetValueOrDefault(kind);
        FlashToolTitle.Text = msp ? "TI MSPDebugStack · 32 位" : j ? "JLink.exe / JFlash.exe" : FlashPlan.Exe(kind);
        FlashTool.Text = p?.Tool ?? "";
        FlashConfig.Text = p?.Config ?? "";
        FlashConfig.PlaceholderText = j ? "可选 .jflash 工程，留空时按芯片型号直烧" : "自定义目标配置 (.ccxml)";
        _recentModels = j ? p?.RecentModels ?? [] : [];
        JLinkDevice.Text = j ? p?.Model ?? "" : "";
        ClearStmCheck();
        CheckStmSetup.Visibility = StmSetupPane.Visibility = ShowFlash(!msp && !dsp);
        CubeDownload.Visibility = ShowFlash(!j);
        StDriverDownload.Visibility = ShowFlash(kind == FlashBackend.CubeStLink);
        bool st = kind == FlashBackend.CubeStLink;
        StLinkBar.Visibility = StLinkSettings.Visibility = ShowFlash(st);
        FlashSummary.Visibility = ShowFlash(!st);
        SetStConnection(st && p != null && Enum.IsDefined(p.StMode) ? (int)p.StMode : (int)StLinkMode.HotPlug,
            st && p != null ? Math.Max(0, Array.IndexOf(StLinkConnection.Rates, p.SwdKHz)) : 0);
        JLinkDownload.Visibility = ShowFlash(kind != FlashBackend.CubeStLink);
        FlashMsp.Visibility = FlashExpected.Visibility = FlashArea.Visibility = FlashRead.Visibility = ShowFlash(msp);
        FlashModes.Visibility = FlashBootCard.Visibility = UseApp.Visibility = FlashMerge.Visibility = ShowFlash(!dsp);
        DspMap.Visibility = ShowFlash(dsp);
        FlashPageLayout.Visibility = ShowFlash(j || kind == FlashBackend.CubeJLink);
        FlashPageLayout.SelectedIndex = kind != FlashBackend.CubeStLink && p != null && Enum.IsDefined(p.Layout) ? (int)p.Layout : 0;
        FlashVendor.Visibility = ShowFlash(!msp);
        FlashId.Visibility = ShowFlash(!dsp);
        FlashId.Content = j ? "连接" : "识别";
        if (!st) ToolTipService.SetToolTip(FlashId, j ? "测试 SWD 连接，无需固件。连接可能暂停或复位目标，测试后释放调试器。" : "识别芯片");
        FlashFetTools.Visibility = ShowFlash(msp);
        FetStatus.Visibility = Visibility.Collapsed;
        DspSettings.Visibility = ShowFlash(dsp);
        var probe = p?.EffectiveDspProbe ?? C2000Probe.XDS200;
        SetDspSelection(p?.Model == "F28035" ? 1 : 0, (int)(Enum.IsDefined(probe) ? probe : C2000Probe.Custom));
        FlashProbeRow.Visibility = ShowFlash(!dsp && kind != FlashBackend.CubeJLink);
        Grid.SetColumnSpan(FlashProbe, msp ? 1 : 2);
        FlashProbe.PlaceholderText = msp ? "FET 端口（自动）" : "调试器序列号（只有一台时可留空）";
        FlashProbe.Text = p?.Probe ?? "";
        FlashExpected.Text = msp ? p?.Model ?? "" : "";
        FlashHint.Text = kind switch
        {
            FlashBackend.Msp430 => "识别会复位并暂停芯片。外部供电时请连接电压检测线。仅操作主存储区。",
            FlashBackend.JFlash => "安装 SEGGER 软件包和驱动。留空工程，在烧录页选择完整型号，用 JLink.exe 直烧 BIN / HEX。使用 .jflash 工程时请选择 JFlash.exe 并确认授权。无法自动确定擦除布局时请手动核对。",
            FlashBackend.C2000 => "使用 CCS 或 UniFlash 的 DSLite。选 XDS 调试器后自动生成单芯片配置，请仅连接一台调试器。特殊接线或多台调试器请使用自定义配置。",
            FlashBackend.CubeJLink => "安装 STM32CubeProgrammer x64 和 J-Link USB 驱动。仅连接一台调试器，通过 SWD 操作，无需 .jflash 工程。",
            _ => StConnectionHint()
        };
        if (kind == FlashBackend.CubeJLink)
            FlashHint.Text += " 请对照 CubeProgrammer 的扇区表选择布局。仅支持从 0 连续编号的内部 Flash，擦除前请复核扇区。";
        FlashInterface.SelectedIndex = p?.Interface switch { 0 => 1, 1 => 2, _ => 0 };
        FlashSpeed.SelectedIndex = Math.Clamp((p?.Speed ?? -1) + 1, 0, 3);
        FlashSupply.SelectedIndex = p?.Millivolts == 3300 ? 1 : 0;
        _appPath = p?.File ?? "";
        _bootPath = p?.Boot ?? "";
        FlashAddress.Text = !string.IsNullOrWhiteSpace(p?.Address) ? p.Address : msp ? MspImage.AppBase : dsp ? "" : "0x08004000";
        FlashBootAddress.Text = !string.IsNullOrWhiteSpace(p?.BootAddress) ? p.BootAddress : msp ? MspImage.BootBase : "0x08000000";
        FlashSerial.IsChecked = p?.SerialCheck ?? false;
        FlashQuery.Text = p?.Query ?? "";
        FlashMatch.Text = p?.Match ?? "";
        FlashTimeout.Text = p?.Timeout ?? "10";
        ToggleFlashSerial(this, new());
        // Older vendor profiles stored stale hidden MSP430 checkboxes. Migrate only the Run option.
        bool restore = msp || p?.StepWorkflow == true;
        UseBoot.IsChecked = !dsp && (p == null || restore && p.Slots is 1 or 2);
        UseApp.IsChecked = dsp || p == null || !restore || p.Slots is 0 or 2;
        _customFrom = string.IsNullOrEmpty(p?.RangeStart) ? MspImage.BootBase : p.RangeStart;
        _customTo = string.IsNullOrEmpty(p?.RangeEnd) ? "0x8BFFF" : p.RangeEnd;
        SetSteps(restore && p?.Steps != null ? p.Steps.Value : p?.Run == false ? MspStep.All & ~MspStep.Reset : MspStep.All);
        FlashScope.SelectedIndex = msp && p != null && Enum.IsDefined(p.Scope) ? (int)p.Scope : 0;
        ConfigureStepNames(kind);
        if (FlashTool.Text.Length == 0) FlashTool.Text = LocateFlashTool(kind).FirstOrDefault() ?? "";
        _flashUpdating = false;
        RefreshFlash();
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
                .Concat(Find(ti, "uniflash*", @"deskdb\content\TICloudAgent\win\ccs_base\DebugServer\bin\DSLite.exe"))
                .Concat(Find(ti, "ccs*", @"ccs\ccs_base\DebugServer\bin\DSLite.exe")),
            FlashBackend.JFlash => Find(Path.Combine(pf, "SEGGER"), "JLink*", "JFlash.exe")
                .Concat(Find(Path.Combine(x86, "SEGGER"), "JLink*", "JFlash.exe"))
                .Concat(Find(Path.Combine(pf, "SEGGER"), "JLink*", "JLink.exe"))
                .Concat(Find(Path.Combine(x86, "SEGGER"), "JLink*", "JLink.exe")),
            _ => DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed).Select(d => Path.Combine(d.RootDirectory.FullName, @"Program Files\STMicroelectronics\STM32Cube\STM32CubeProgrammer\bin\STM32_Programmer_CLI.exe")).Where(File.Exists)
        };
    }

    private void FindFlash(object sender, RoutedEventArgs args)
    {
        var paths = LocateFlashTool(_flashKind!.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) { FlashSaved.Text = "未在默认位置找到工具，请浏览选择。"; return; }
        if (paths.Length == 1) { FlashTool.Text = paths[0]; FlashSaved.Text = "已找到本机工具。"; return; }
        var menu = ButtonMenu.Create();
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
        if (_flashTask != null) return;
        var kind = _flashKind;
        string tag = (string)((Button)sender).Tag;
        try
        {
            string[] types = tag switch
            {
                "tool" => [IsMsp ? ".dll" : ".exe"],
                "config" => [kind == FlashBackend.C2000 ? ".ccxml" : ".jflash"],
                _ => FileTypes()
            };
            if (await PickOpen(types) is not string path || _closed || _flashTask != null || kind != _flashKind) return;
            if (tag == "tool") FlashTool.Text = path;
            else if (tag == "config") FlashConfig.Text = path;
            else ImportFlash(tag == "boot", path);
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private string[] FileTypes() => _flashKind == FlashBackend.C2000 ? [".out", ".elf"] :
        IsMsp ? [".hex", ".bin", ".a43", ".ihex"] : [".hex", ".bin"];

    private void ImportFlash(bool boot, string path)
    {
        if (_flashTask != null || (boot && IsDsp)) return;
        if (!FileTypes().Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) || !File.Exists(path))
        {
            FlashLine("请选择一个有效文件 · " + string.Join(" / ", FileTypes()), "错误");
            return;
        }
        if (boot) { _bootPath = path; UseBoot.IsChecked = true; }
        else { _appPath = path; UseApp.IsChecked = true; }
        FlashLine($"{(boot ? "BOOT" : IsDsp ? "固件" : "APP")}  ·  {path}");
        RefreshFlash();
    }

    private void RemoveFlashFile(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, BootRemove)) { _bootPath = ""; UseBoot.IsChecked = false; }
        else { _appPath = ""; UseApp.IsChecked = false; }
        RefreshFlash();
    }

    private void FlashPreset(object sender, RoutedEventArgs args)
    {
        _flashUpdating = true;
        UseBoot.IsChecked = !ReferenceEquals(sender, FlashJustApp);
        UseApp.IsChecked = !ReferenceEquals(sender, FlashJustBoot);
        FlashScope.SelectedIndex = 0;
        SetSteps(MspStep.All);
        _flashUpdating = false;
        RefreshFlash();
    }

    private void FlashOption(object sender, RoutedEventArgs args) => RefreshFlash();
    private void FlashBaseChanged(object sender, TextChangedEventArgs args) => RefreshFlash();
    private void ChangeFlashScope(object sender, SelectionChangedEventArgs e) => RefreshFlash();
    private void CustomFlashRange(object sender, TextChangedEventArgs e)
    {
        if (_flashUpdating || !IsMsp || SelectedArea != MspScope.Custom) return;
        _customFrom = FlashFrom.Text;
        _customTo = FlashTo.Text;
        ResetStepStatus();
    }

    private void ResizeFlash(object sender, SizeChangedEventArgs args)
    {
        if (FlashBody != null) LayoutFlash();
    }

    private void LayoutFlash()
    {
        double width = FlashLayout.ActualWidth;
        bool small = width < 795;
        FlashTitle.Visibility = ShowFlash(!_floating.ContainsKey(FlashLayout) && width > 680);
        bool enterDevice = _flashKind == FlashBackend.JFlash && string.IsNullOrWhiteSpace(FlashConfig.Text);
        bool wrapSt = width < 735;
        Grid.SetRow(StLinkBar, wrapSt ? 1 : 0);
        Grid.SetColumn(StLinkBar, wrapSt ? 0 : 1);
        Grid.SetColumnSpan(StLinkBar, wrapSt ? 2 : 1);
        StLinkBar.Margin = new Thickness(0, wrapSt ? 7 : 0, 0, 0);
        StLinkBar.HorizontalAlignment = wrapSt ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        JLinkDevice.Visibility = ShowFlash(enterDevice);
        if (enterDevice) JLinkDevice.Width = Math.Clamp(width - (width > 680 ? 535 : 425), 110, 280);
        FlashTarget.Visibility = ShowFlash(!enterDevice && width > 690);
        DspHeading.Visibility = ShowFlash(width > 725);
        FlashKind.Width = small ? 196 : 216;
        FlashFiles.Height = Math.Clamp(FlashLayout.ActualHeight * .255, 135, 228);
        FlashBody.Height = Math.Max(FlashLayout.ActualHeight - 96, (IsDsp ? 270 : 315) + FlashFiles.Height);
        BootHeading.Text = small ? "BOOT" : "BOOT  引导程序";
        AppHeading.Text = IsDsp ? "固件映像" : small ? "APP" : "APP  应用程序";
        BootBaseHint.Visibility = ShowFlash(!small);
        AppBaseHint.Visibility = ShowFlash(!small && _flashKind != FlashBackend.C2000);
        WorkflowTitle.Visibility = ShowFlash(!small);
        BootName.MaxWidth = AppName.MaxWidth = Math.Max(130, width / 2 - 105);
        AppDetail.MaxWidth = BootDetail.MaxWidth = Math.Max(140, width / 2 - 70);
        FlashSteps.ColumnSpacing = small ? 4 : 8;
    }

    private void SetFlashRange(int? start, int? end)
    {
        _flashUpdating = true;
        bool custom = SelectedArea == MspScope.Custom;
        FlashFrom.IsReadOnly = FlashTo.IsReadOnly = !custom;
        FlashFrom.Text = custom ? _customFrom : start == null ? "" : $"0x{start:X5}";
        FlashTo.Text = custom ? _customTo : end == null ? "" : $"0x{end:X5}";
        _flashUpdating = false;
    }

    private async void RefreshFlash()
    {
        if (_flashUpdating || _flashKind == null || _flashTask != null) return;
        LayoutFlash();
        ResetStepStatus();
        var o = CurrentFlash();
        FlashTarget.Text = IsMsp ? $"{((ComboBoxItem)FlashInterface.SelectedItem).Content}  ·  {((ComboBoxItem)FlashSupply.SelectedItem).Content}" :
            o.Tool.Length == 0 ? "请在设置中选择工具" :
            IsDsp && o.EffectiveDspProbe != C2000Probe.Custom ? "DSLite  ·  USB 自动配置" :
            o.Config.Length > 0 ? Path.GetFileName(o.Config) : IsDsp ? "请在设置中选择 .ccxml" : "SWD";
        ToolTipService.SetToolTip(FlashTarget, FlashTarget.Text);
        bool standard = SelectedArea == MspScope.Image && SelectedSteps == MspStep.All;
        FlashBoth.IsChecked = standard && o.Slots == 2;
        FlashJustBoot.IsChecked = standard && o.Slots == 1;
        FlashJustApp.IsChecked = standard && o.Slots == 0;
        FlashSummary.Text = IsMsp && o.Millivolts != 0 ? "FET 3.3 V 供电，请确认板卡允许且无外部供电" :
            $"{(standard && o.Slots >= 0 ? "" : "自定义  ·  ")}勾选后按顺序执行，点击卡片单独执行";
        FlashActivity.Text = "";
        FlashStatus.Text = "就绪";
        if (IsMsp)
        {
            var device = SelectedArea == MspScope.Main ? _lastFet : null;
            SetFlashRange(device?.Start, device?.End - 1);
        }
        bool dsp = o.Backend == FlashBackend.C2000;
        if (!IsMsp)
        {
            string selection = o.Slots switch { 2 => "BOOT → APP", 1 => "仅 BOOT", 0 => "仅 APP", _ => "未选择" };
            FlashVendor.Text = dsp ? "选中步骤顺序执行，单击卡片执行单项" : selection + "  ·  " + (o.Backend == FlashBackend.JFlash ?
                o.Config.Length == 0 ? "Commander · 按型号直烧" : "J-Flash · 工程烧录" :
                o.Backend == FlashBackend.CubeStLink ? StConnectionNote(o.StMode) :
                o.Layout == StmLayout.Unset ? "请在设置中选择 Flash 布局" : StmFlash.LayoutNames[(int)o.Layout]);
            ToolTipService.SetToolTip(FlashVendor, FlashVendor.Text);
            if (dsp) RenderDspMap(o.Model, null);
        }
        void FileCard(bool boot, string path, TextBox address, TextBlock caption, TextBlock name, TextBlock detail,
            Button remove, Button browse, FontIcon icon, bool included)
        {
            bool empty = path.Length == 0;
            bool hex = !empty && !path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
            name.Text = empty ? "浏览或拖入文件" : Path.GetFileName(path);
            detail.Text = empty ? dsp ? "C28x OUT  /  ELF" : "Intel HEX  /  BIN" : "正在检查文件…";
            icon.Glyph = empty ? "\uE8E5" : "\uE8A5";
            remove.Visibility = ShowFlash(!empty);
            browse.Opacity = included ? 1 : .55;
            var embedded = boot ? BootHexBase : AppHexBase;
            embedded.Visibility = ShowFlash(hex && !dsp);
            embedded.Text = "—";
            address.Visibility = ShowFlash(!hex && !dsp);
            address.IsEnabled = included;
            caption.Text = hex ? "文件地址" : "起始地址";
            ToolTipService.SetToolTip(browse, empty ? "点击选择，或拖入一个文件" : path);
            ToolTipService.SetToolTip(address, hex ? "HEX 使用文件内地址，忽略 BIN 基址" : "十六进制 BIN 基址");
        }
        FileCard(true, o.Boot, FlashBootAddress, BootBaseHint, BootName, BootDetail, BootRemove, BootBrowse, BootIcon, o.Slots is 1 or 2);
        FileCard(false, o.File, FlashAddress, AppBaseHint, AppName, AppDetail, AppRemove, AppBrowse, AppIcon, dsp || o.Slots is 0 or 2);
        await PreviewFlashFiles(o);
    }

    private async Task PreviewFlashFiles(FlashOptions o)
    {
        bool dsp = o.Backend == FlashBackend.C2000;
        _previewPending = true;
        int request = ++_previewStamp;
        await Task.Delay(175);
        if (_closed || request != _previewStamp || _flashTask != null) return;
        var list = new List<FlashBlock>();
        bool valid = true;
        foreach (bool boot in dsp ? new[] { false } : new[] { true, false })
        {
            string path = boot ? o.Boot : o.File;
            bool use = boot ? o.Slots is 1 or 2 : o.Slots is 0 or 2;
            if (path.Length == 0) { if (use) valid = false; continue; }
            var detail = boot ? BootDetail : AppDetail;
            try
            {
                if (dsp)
                {
                    var image = await Task.Run(() => C2000Image.Parse(FirmwareFile.ReadLimited(path), o.Model));
                    if (_closed || request != _previewStamp || _flashTask != null) return;
                    RenderDspMap(o.Model, image);
                    detail.Text = $"{o.Model}  ·  {image.Format}  ·  {image.WordCount:N0} 字";
                    FlashActivity.Text = $"映像  ·  扇区 {image.Sectors}";
                }
                else
                {
                    string address = boot ? o.BootAddress : o.Address;
                    var data = await Task.Run(() => o.Backend == FlashBackend.Msp430 ?
                        FirmwareFile.Load(path, address, MspImage.Limit) : StmFlash.Load(path, address));
                    if (_closed || request != _previewStamp || _flashTask != null) return;
                    var blocks = data.Blocks;
                    string Format(int n) => IsMsp ? $"0x{n:X}" : $"0x{n:X8}";
                    (boot ? BootHexBase : AppHexBase).Text = Format(blocks[0].Address);
                    detail.Text = $"{Format(blocks[0].Address)} – {Format(blocks[^1].End - 1)}   ·   {blocks.Sum(b => b.Data.Length):N0} B";
                    if (use) list.AddRange(blocks);
                }
                ToolTipService.SetToolTip(detail, detail.Text);
            }
            catch (Exception ex)
            {
                if (_closed || request != _previewStamp || _flashTask != null) return;
                detail.Text = ex.Message;
                ToolTipService.SetToolTip(detail, ex.Message);
                if (use) { valid = false; FlashActivity.Text = ex.Message; }
            }
        }
        _previewPending = false;
        if (valid && list.Count > 0)
        {
            try
            {
                var blocks = IsMsp ? MspImage.Merge(list) : FirmwareFile.Validate(list, StmFlash.End);
                if (IsMsp && SelectedArea == MspScope.Image) SetFlashRange(blocks[0].Address, blocks[^1].End - 1);
                FlashActivity.Text = $"映像  ·  {blocks.Sum(b => b.Data.Length):N0} B";
                if (o.Backend is FlashBackend.CubeStLink or FlashBackend.CubeJLink && o.Layout != StmLayout.Unset)
                    FlashActivity.Text += "  ·  扇区 " + StmFlash.Describe(StmFlash.Sectors(o.Layout, blocks));
            }
            catch (Exception ex) { FlashActivity.Text = ex.Message; }
        }
    }

    private void ToggleFlashSerial(object sender, RoutedEventArgs args) =>
        FlashSerialOptions.Visibility = ShowFlash(FlashSerial.IsChecked == true);

    private void SizeFlashLog(object sender, SizeChangedEventArgs args)
    {
        bool compact = args.NewSize.Height < 86;
        FlashEmpty.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        FlashArtView.MaxHeight = compact ? 32 : 48;
    }

    private void FlashLine(string message, string level = "信息")
    {
        if (_closed) return;
        FlashEmpty.Visibility = Visibility.Collapsed;
        string stamp = DateTime.Now.ToString("HH:mm:ss");
        _flashReport.AppendLine($"{stamp}\t{level}\t{message.TrimEnd()}");
        if (_flashReport.Length > 2_000_000) _flashReport.Remove(0, 100_000);
        int hash = message.IndexOf("\nSHA-256  ", StringComparison.Ordinal);
        if (hash >= 0 && message.Length >= hash + 22) message = message[..hash] + "  ·  SHA-256 " + message.Substring(hash + 10, 12) + "…";
        var row = new Grid();
        foreach (int width in new[] { 90, 62, 0 })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        void Cell(int col, string value)
        {
            var text = new TextBlock { Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = col == 2, VerticalAlignment = VerticalAlignment.Top };
            if (col == 0) { text.Opacity = .72; text.FontFamily = new FontFamily("Consolas"); }
            if (col == 1) text.Foreground = FlashInk(level);
            Grid.SetColumn(text, col);
            row.Children.Add(text);
        }
        Cell(0, stamp); Cell(1, level); Cell(2, message.TrimEnd());
        if (FlashLog.Children.Count >= 300) FlashLog.Children.RemoveAt(0);
        FlashLog.Children.Add(row);
        ToolTipService.SetToolTip(row, message);
    }

    private readonly System.Text.StringBuilder _flashReport = new();

    private void ClearFlash(object sender, RoutedEventArgs args)
    {
        _flashReport.Clear();
        FlashLog.Children.Clear();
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
