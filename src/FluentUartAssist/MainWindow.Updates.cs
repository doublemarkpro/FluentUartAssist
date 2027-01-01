using System.Diagnostics;
using System.Security.Cryptography;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly string _updatePath = LocalFiles.PathFor("updates.json");
    private readonly UpdateService _updates = new();
    private UpdateSettings _checks = new();
    private ReleaseInfo? _available;
    private CancellationTokenSource? _updateTask;
    private Task _downloading = Task.CompletedTask;
    private readonly VerifiedDownload?[] _downloads = new VerifiedDownload?[2];
    private VerifiedDownload? SelectedPackage => PackageKind.SelectedIndex is 0 or 1 ? _downloads[PackageKind.SelectedIndex] : null;
    private bool _initializedUpdates;

    private void InitializeUpdates()
    {
        bool installed = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));
        PackageKind.SelectedIndex = installed ? 0 : 1;
        InstalledVersion.Text = $"{VersionLabel.Text}    ·    Windows x64    ·    {(installed ? "安装版" : "便携版")}";
        _checks = UpdateSettings.Load(_updatePath);
        AutoCheck.IsOn = _checks.Automatic;
        _initializedUpdates = true;
        ShowLastCheck();
        if (_launchFrom == null && _checks.Due(DateTimeOffset.UtcNow)) _ = CheckVersions(true);
    }

    private void OpenUpdates(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(UpdateLayout)) { NavUpdate.IsChecked = false; return; }
        HideWorkspaces();
        NavUpdate.IsChecked = true;
        Heading.Text = "关于和更新";
        UpdateLayout.Visibility = Visibility.Visible;
        SyncRail();
    }

    private void HideWorkspaces()
    {
        CancelLogicClick();
        EndChannelMove(false);
        WindowHome.Visibility = Visibility.Collapsed;
        NavTerminal.IsChecked = false;
        if (!_floating.ContainsKey(SerialWorkspace))
        {
            SerialWorkspace.Visibility = TerminalLayout.Visibility = Visibility.Collapsed;
            if (!_floating.ContainsKey(PlotLayout))
            {
                PlotLayout.Visibility = Visibility.Collapsed;
                _plotTimer.Stop();
                _onPlot = false;
            }
        }
        if (!_floating.ContainsKey(UpdateLayout)) UpdateLayout.Visibility = Visibility.Collapsed;
        NavUpdate.IsChecked = false;
        if (!_floating.ContainsKey(SettingsLayout)) SettingsLayout.Visibility = Visibility.Collapsed;
        NavSettings.IsChecked = false;
        if (!_floating.ContainsKey(BusLayout)) BusLayout.Visibility = Visibility.Collapsed;
        NavBus.IsChecked = false;
        NavNetwork.IsChecked = false;
        NavBluetooth.IsChecked = false;
        if (!_floating.ContainsKey(BluetoothLayout)) BluetoothLayout.Visibility = Visibility.Collapsed;
        if (!_floating.ContainsKey(NetLayout)) NetLayout.Visibility = Visibility.Collapsed;
        NavDataFiles.IsChecked = false;
        if (!_floating.ContainsKey(DataLayout)) DataLayout.Visibility = Visibility.Collapsed;
        NavWire.IsChecked = false;
        if (!_floating.ContainsKey(WireLayout)) WireLayout.Visibility = Visibility.Collapsed;
        NavLogic.IsChecked = false;
        if (!_floating.ContainsKey(JointLayout))
        {
            JointLayout.Visibility = Visibility.Collapsed;
            StopPlayback();
        }
        NavJoint.IsChecked = false;
        if (!_floating.ContainsKey(LogicLayout)) LogicLayout.Visibility = Visibility.Collapsed;
        NavFlash.IsChecked = false;
        if (!_floating.ContainsKey(FlashLayout)) FlashLayout.Visibility = Visibility.Collapsed;
        NavLyLink.IsChecked = false;
        if (!_floating.ContainsKey(LyLinkLayout)) LyLinkLayout.Visibility = Visibility.Collapsed;
        NavGerber.IsChecked = false;
        if (!_floating.ContainsKey(GerberLayout)) GerberLayout.Visibility = Visibility.Collapsed;
        NavPower.IsChecked = false;
        if (!_floating.ContainsKey(PowerLayout)) PowerLayout.Visibility = Visibility.Collapsed;
    }

    private void ShowLastCheck() => LastCheck.Text = _checks.LastSuccess is { } ok
        ? $"上次成功  {ok.LocalDateTime:yyyy-MM-dd HH:mm}   ·   {_checks.LastTag}"
        : _checks.LastAttempt is { } attempt ? $"上次尝试  {attempt.LocalDateTime:yyyy-MM-dd HH:mm}" : "尚未检查";

    private void SaveChecks()
    {
        foreach (var window in _windows.Members.Where(w => w._initializedUpdates && !w._closed))
        {
            window._checks = _checks;
            window._initializedUpdates = false;
            window.AutoCheck.IsOn = _checks.Automatic;
            window._initializedUpdates = true;
            window.ShowLastCheck();
        }
        try { LocalFiles.Save(_updatePath, _checks); }
        catch (Exception ex) { Notify("更新设置无法保存。" + ex.Message); }
    }

    private void AutoCheckToggled(object sender, RoutedEventArgs args)
    {
        if (!_initializedUpdates) return;
        _checks = _checks with { Automatic = AutoCheck.IsOn };
        SaveChecks();
    }

    private void SetUpdateStatus(string title, string detail, string glyph = "\uE946")
    {
        UpdateTitle.Text = title;
        UpdateDetail.Text = detail;
        UpdateGlyph.Glyph = glyph;
    }

    private void SetBusy(CancellationTokenSource? task)
    {
        _updateTask = task;
        UpdateProgress.Visibility = CancelUpdate.Visibility = task != null ? Visibility.Visible : Visibility.Collapsed;
        CheckUpdate.IsEnabled = AutoCheck.IsEnabled = task == null;
        PackageOptions.Visibility = task == null && _available != null ? Visibility.Visible : Visibility.Collapsed;
        GetPackage.IsEnabled = _available?.CanDownload(PackageKind.SelectedIndex == 1) == true;
    }

    private async void CheckClicked(object sender, RoutedEventArgs args) => await CheckVersions(false);
    private void CancelUpdateClicked(object sender, RoutedEventArgs args) => _updateTask?.Cancel();
    private void LaterClicked(object sender, RoutedEventArgs args) => OpenTerminal(sender, args);

    private async Task CheckVersions(bool background)
    {
        if (_updateTask != null) return;
        if (AnotherUpdateRunning()) return;
        using var cancel = new CancellationTokenSource();
        _available = null;
        RevealPackage.Visibility = InstallPackage.Visibility = NotesPanel.Visibility = UpdateBadge.Visibility = Visibility.Collapsed;
        SetBusy(cancel);
        SetUpdateStatus("正在检查更新…", "正在向 GitHub 请求最新正式版信息。", "\uE895");
        _checks = _checks with { LastAttempt = DateTimeOffset.UtcNow };
        try
        {
            var result = await _updates.CheckAsync(VersionLabel.Text[1..], _checks, cancel.Token);
            if (_closed) return;
            _checks = result.Settings with { Automatic = _checks.Automatic };
            if (result.Release is { } info && !string.IsNullOrWhiteSpace(info.Notes))
            {
                ReleaseNotes.Text = info.Notes;
                NotesPanel.Visibility = Visibility.Visible;
                NotesPanel.Header = $"v{info.Version} 版本说明";
            }
            string channel = result.FromPage ? "已通过 GitHub 发布页确认" : "已通过 GitHub API 确认";
            switch (result.State)
            {
                case ReleaseState.Available:
                    _available = result.Release!;
                    UpdateBadge.Visibility = Visibility.Visible;
                    ShowPackage();
                    if (result.FromPage) UpdateDetail.Text += "   ·   " + channel;
                    if (background && !Notice.IsOpen)
                        Notify($"发现 FluentBench v{_available.Version}，可从左下角「关于和更新」查看。", InfoBarSeverity.Informational);
                    break;
                case ReleaseState.Current:
                    SetUpdateStatus("无需更新", $"{channel}，最新正式版为 v{result.Release!.Version}。", "\uE73E");
                    break;
                case ReleaseState.Empty:
                    SetUpdateStatus("暂未找到正式版", "GitHub 当前没有可用的正式发布。草稿和预发布版会被忽略。");
                    break;
                case ReleaseState.Throttled:
                    SetUpdateStatus("GitHub 请求受限", $"GitHub API 暂时限流，备用发布页也无法访问。{_checks.ApiRetryAt?.LocalDateTime:MM-dd HH:mm:ss} 后恢复 API 检查，期间仍可检查发布页。", "\uE7BA");
                    break;
            }
        }
        catch (OperationCanceledException) { if (!_closed) ShowCancelled(cancel); }
        catch (Exception ex)
        {
            if (_closed) return;
            if (ex is not HttpRequestException) _checks = _checks with { Cache = null, ETag = null };
            SetUpdateStatus("检查失败", ex switch
            {
                HttpRequestException { StatusCode: { } status } => $"GitHub 发布页响应异常（HTTP {(int)status}），请从下方链接检查网络访问。",
                HttpRequestException or IOException => "无法连接 GitHub API 和发布页，请检查网络或代理设置。",
                _ => "GitHub 返回了无法识别的版本信息，未更改当前版本。"
            }, "\uE7BA");
        }
        finally { if (!_closed) { SetBusy(null); SaveChecks(); } }
    }

    private void ShowCancelled(CancellationTokenSource cancel) =>
        SetUpdateStatus(cancel.IsCancellationRequested ? "已取消" : "请求超时",
            cancel.IsCancellationRequested ? "当前版本未更改。" : "连接 GitHub 超时。请检查网络或代理设置，当前版本未更改。");

    private void PackageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_available != null && _updateTask == null) ShowPackage();
    }

    private void ShowPackage()
    {
        if (_available == null) return;
        bool portable = PackageKind.SelectedIndex == 1;
        bool ready = SelectedPackage is { } file && file.Matches(_available, portable) && File.Exists(file.FilePath);
        RevealPackage.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        InstallPackage.Visibility = ready && !portable ? Visibility.Visible : Visibility.Collapsed;
        GetPackage.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        if (ready)
        {
            string saved = SelectedPackage!.ReusedBytes > 0 ? $"已复用本地 {SelectedPackage.ReusedBytes / 1048576.0:F1} MiB。" : "";
            SetUpdateStatus($"v{_available.Version} 已下载并验证", saved + (portable
                ? "请打开文件夹，将离线 ZIP 完整解压到新目录。"
                : "安装时自动停止收发并退出。缺少运行库时需联网补齐。"), "\uE73E");
            return;
        }
        GetPackage.IsEnabled = _available.CanDownload(portable);
        SetUpdateStatus($"发现新版本 v{_available.Version}", GetPackage.IsEnabled
            ? _available.FileName(portable) + (portable ? "  ·  含运行库，可离线使用。" : "  ·  轻量安装，缺少运行库时需联网。") + "优先复用已下载的包。"
            : "暂时无法确认该包或清单签名。下载已禁用，可重新检查或查看 GitHub 发布页。", "\uE895");
    }

    private void DownloadClicked(object sender, RoutedEventArgs args)
    {
        if (_updateTask == null && _available is { } release && !AnotherUpdateRunning())
            _downloading = DownloadPackage(release, PackageKind.SelectedIndex == 1);
    }

    private bool AnotherUpdateRunning()
    {
        var active = _windows.Members.FirstOrDefault(w => w != this && !w._closed && w._updateTask != null);
        if (active == null) return false;
        Notify($"{active.SessionTitle} 正在检查或下载更新，请等待完成。", InfoBarSeverity.Informational);
        return true;
    }

    private async Task DownloadPackage(ReleaseInfo release, bool portable)
    {
        using var cancel = new CancellationTokenSource();
        SetBusy(cancel);
        RevealPackage.Visibility = Visibility.Collapsed;
        SetUpdateStatus("正在验证签名并下载…", release.FileName(portable), "\uE896");
        var progress = new Progress<long>(size =>
        {
            if (!_closed && _updateTask == cancel) UpdateDetail.Text = $"{release.FileName(portable)}    ·    {size / 1048576.0:F1} MiB";
        });
        try
        {
            var result = await _updates.DownloadVerifiedAsync(release, portable, LocalFiles.PathFor("Updates"), progress, cancel.Token);
            if (_closed || _exiting) return;
            _downloads[portable ? 1 : 0] = result;
            ShowPackage();
        }
        catch (OperationCanceledException) { if (!_closed) ShowCancelled(cancel); }
        catch (Exception ex)
        {
            if (!_closed) SetUpdateStatus("下载或验证失败",
                ex is CryptographicException or InvalidDataException ? ex.Message :
                    "请检查网络连接和磁盘空间。当前版本未更改。", "\uE7BA");
        }
        finally { if (!_closed) SetBusy(null); }
    }

    private bool NeedsInstallConfirmation => _unsavedReplay || _benchRecording || _windows.Count > 1 || _vm.HasRecords || Draft.Text.Length > 0 ||
        _drafts.Any(d => d.Length > 0) || _session != null || _job != null || _sending || _record != null ||
        _slave != null || _busCancel != null || _tcp != null || _csv != null || _netCancel != null ||
        _floating.Count > 0 || _networkWindow != null || _networkLog.Count > 0 || NetInput.Text.Length > 0 || _wireRun != null ||
        _capture != null || _power != null || _bluetooth?.HasContent == true || _lyLink?.HasContent == true;

    private bool CanExitForInstall()
    {
        if (_closed || _exiting) return false;
        foreach (var window in _windows.Members)
        {
            string? reason = window._dataWork != null ? "正在处理数据文件" :
                window._benchRecording ? "正在联合记录，请先停止并保存日志" :
                window._changingReplay ? "正在处理工程或联合日志" :
                window._saving ? "正在保存日志" :
                window._flashTask != null || window._lyLink?.FlashRunning == true ? "正在处理烧录任务" :
                window._lyLink?.RequiresWait == true ? "正在导出 LY-Link 数据或有未完成的对话框" :
                window._nBusy || window._nStop != null ? "正在操作电源分析仪" :
                window.AnalysisBusy ? "正在处理分析文件" :
                window._busy || window._exiting || window._closed ? "正在切换连接或关闭" :
                window._bluetooth?.RequiresWait == true ? "正在导出蓝牙日志或有未完成的对话框" :
                window._networkDialog != null || window._commandDialogOpen ? "有未完成的对话框" :
                window != this && window._updateTask != null ? "正在更新" : null;
            if (reason == null) continue;
            SetUpdateStatus("安装包已就绪", $"{window.SessionTitle} {reason}，完成后可继续安装。");
            return false;
        }
        return true;
    }

    private async void InstallClicked(object sender, RoutedEventArgs args)
    {
        if (_updateTask != null || _available is not { } release || SelectedPackage is not { Portable: false } package ||
            !package.Matches(release, false) || !CanExitForInstall()) return;

        var sessions = _windows.Members.ToArray();
        bool confirmed = NeedsInstallConfirmation;
        if (confirmed)
        {
            var confirm = Dialog($"安装 FluentBench v{release.Version}？",
                $"将自动停止收发、完成文件记录并退出全部 {sessions.Length} 个会话。未保存的日志和输入内容将丢失。", "退出并安装");
            confirm.CloseButtonText = "稍后";
            confirm.DefaultButton = ContentDialogButton.Close;
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || !CanExitForInstall() ||
                _updateTask != null || _available != release || SelectedPackage != package) return;
        }

        using var cancel = new CancellationTokenSource();
        SetBusy(cancel);
        SetUpdateStatus("正在核对安装包…", Path.GetFileName(package.FilePath), "\uE896");
        try
        {
            using var locked = await package.LockInstallerAsync(release, VersionLabel.Text[1..], cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (!CanExitForInstall() || _available != release || SelectedPackage != package) return;
            if (!_windows.Members.SequenceEqual(sessions) || (!confirmed && NeedsInstallConfirmation))
            {
                SetUpdateStatus("安装包已就绪", "会话状态已变更，请重新点击「立即安装」。");
                return;
            }
            // Keep all sessions running until the verified installer has actually started.
            using var process = Process.Start(new ProcessStartInfo(package.FilePath)
            {
                Arguments = "/FUAUPDATE=1",
                WorkingDirectory = Path.GetDirectoryName(package.FilePath)!,
                UseShellExecute = true
            }) ?? throw new InvalidOperationException("Windows 未启动安装向导。");
            _updateTask = null;
            foreach (var window in sessions) window.BeginExit();
        }
        catch (OperationCanceledException) { if (!_closed && !_exiting) ShowPackage(); }
        catch (Exception ex)
        {
            if (_closed || _exiting) return;
            if (ex is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException)
            {
                _downloads[0] = null;
                ShowPackage();
                SetUpdateStatus("安装包校验失败", "请重新下载。" + ex.Message, "\uE7BA");
            }
            else SetUpdateStatus("未启动安装向导", ex.Message + " 可重试或打开文件夹。", "\uE7BA");
        }
        finally { if (!_closed && !_exiting) SetBusy(null); }
    }

    private void RevealClicked(object sender, RoutedEventArgs args)
    {
        try
        {
            if (SelectedPackage is not { } package || !File.Exists(package.FilePath)) { ShowPackage(); return; }
            Process.Start(new ProcessStartInfo(Path.GetDirectoryName(package.FilePath)!) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify("无法打开更新目录。" + ex.Message); }
    }
}
