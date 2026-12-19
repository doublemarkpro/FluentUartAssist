using System.Diagnostics;
using System.Globalization;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private DataFileEngine? _dataEngine;
    private CancellationTokenSource? _dataWork;
    private DataFormat[] _dataFormats = [];
    private FileReply? _dataPage;
    private string? _dataInput, _dataDestination;
    private string _dataTemplate = "";
    private bool _dataBinding;
    private long _dataOffset;
    private DataFormat SelectedFormat => _dataFormats[DataFormatBox.SelectedIndex];
    private static string DataProviderFile => LocalFiles.PathFor("file-provider.json");

    private void OpenDataFiles(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(DataLayout)) { NavDataFiles.IsChecked = false; return; }
        HideWorkspaces();
        NavDataFiles.IsChecked = true;
        DataLayout.Visibility = Visibility.Visible;
        SyncRail();
        SizeDataLayout();
        if (_dataEngine != null) return;
        foreach (var input in new[] { DataStart, DataCount, DataStep, DataSeed })
            input.TextChanged += (_, _) =>
            {
                if (_dataInput == null && _dataPage != null && _dataWork == null)
                {
                    DataFileTitle.Text = "上次预览";
                    DataStatus("参数已修改。点击「预览」查看新结果。");
                }
            };
        DataStart.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        SetDataEngine(new(RecordLayout.Demo));
        try
        {
            if (File.Exists(DataProviderFile) && FileProvider.ReadRegistration(DataProviderFile) is { AutoConnect: true } saved)
            {
                _ = ConnectDataProvider(false, saved);
                return;
            }
        }
        catch (Exception ex)
        {
            DataStatus("无法读取扩展登记，请在「引擎」中重新加载或忘记扩展。" + ex.Message, true);
            return;
        }
        PreviewData(this, new());
    }

    private void ResizeDataLayout(object sender, SizeChangedEventArgs args) => SizeDataLayout();
    private void SizeDataLayout()
    {
        bool narrow = DataLayout.ActualWidth < 760;
        DataHeading.Visibility = ShowFlash(!_floating.ContainsKey(DataLayout) && DataLayout.ActualWidth > 395);
        DataLocate.Width = narrow ? 121 : 168;
        if (narrow && DataFields.RowDefinitions.Count == 0)
        {
            DataFields.RowDefinitions.Add(new() { Height = GridLength.Auto });
            DataFields.RowDefinitions.Add(new() { Height = GridLength.Auto });
            DataFields.RowSpacing = 6;
            Grid.SetRow(DataBuildButtons, 1);
            Grid.SetColumn(DataBuildButtons, 0);
            Grid.SetColumnSpan(DataBuildButtons, 5);
            DataBuildButtons.HorizontalAlignment = HorizontalAlignment.Right;
        }
        else if (!narrow && DataFields.RowDefinitions.Count != 0)
        {
            Grid.SetRow(DataBuildButtons, 0);
            Grid.SetColumnSpan(DataBuildButtons, 1);
            Grid.SetColumn(DataBuildButtons, 4);
            DataFields.RowDefinitions.Clear();
        }
    }

    private void DataStatus(string message, bool error = false)
    {
        DataMessage.Text = message;
        ToolTipService.SetToolTip(DataMessage, message);
        if (error) Notify(message, InfoBarSeverity.Warning);
    }

    private void UpdateDataControls()
    {
        bool idle = _dataWork == null;
        foreach (var button in DataActions.Children.OfType<Button>()) button.IsEnabled = idle;
        foreach (var control in new Control[] { DataGroup, DataFormatBox, DataVariant, DataCount, DataStart, DataStep, DataSeed })
            control.IsEnabled = idle;
        foreach (var control in DataBuildButtons.Children.OfType<Button>()) control.IsEnabled = idle;
        DataProgress.IsActive = !idle;
        DataProgress.Visibility = DataCancel.Visibility = ShowFlash(!idle);
        DataFolder.Visibility = ShowFlash(idle && _dataDestination != null);
        DataEmpty.Visibility = ShowFlash(_dataPage == null);
        DataScroll.Visibility = ShowFlash(_dataPage != null);
        DataCopy.IsEnabled = DataLocate.IsEnabled = _dataPage != null;
        DataHeaderButton.IsEnabled = !string.IsNullOrWhiteSpace(_dataPage?.Header);
        DataExport.IsEnabled = DataGo.IsEnabled = DataIndex.IsEnabled = idle && _dataInput != null;
        DataNext.IsEnabled = DataGo.IsEnabled && _dataPage != null && _dataOffset + _dataPage.Rows.Length < _dataPage.Total;
        DataBack.IsEnabled = DataGo.IsEnabled && _dataOffset > 0;
    }

    private async Task DataTask(string label, Func<CancellationToken, Task> action)
    {
        if (_closed || _dataWork != null) return;
        using var operation = _dataWork = new();
        UpdateDataControls();
        DataStatus(label);
        try { await action(operation.Token); }
        catch (OperationCanceledException) { DataStatus("已取消。"); }
        catch (Exception ex) { DataStatus("未完成 · " + ex.Message, true); }
        finally
        {
            _dataWork = null;
            if (!_closed) UpdateDataControls();
        }
    }

    private void CancelData(object sender, RoutedEventArgs args) => _dataWork?.Cancel();

    private void SetDataEngine(DataFileEngine engine, string? format = null, int variant = 0)
    {
        _dataEngine = engine;
        var target = engine.Catalog.Formats.First(f => format == null || f.Id == format);
        _dataBinding = true;
        string[] groups = engine.Catalog.Formats.Select(f => f.Group).Distinct().ToArray();
        DataGroup.ItemsSource = groups;
        DataGroup.SelectedIndex = Array.IndexOf(groups, target.Group);
        BindDataGroup(target.Id, variant);
        _dataBinding = false;
        ResetDataResult();
    }

    private void BindDataGroup(string? id = null, int variant = 0)
    {
        _dataFormats = _dataEngine!.Catalog.Formats.Where(f => f.Group == (string)DataGroup.SelectedItem).ToArray();
        DataFormatBox.ItemsSource = _dataFormats.Select(f => f.Name).ToArray();
        DataFormatBox.SelectedIndex = Math.Max(0, Array.FindIndex(_dataFormats, f => f.Id == id));
        DataVariant.ItemsSource = SelectedFormat.Variants;
        DataVariant.SelectedIndex = variant;
    }

    private void ChangeDataGroup(object sender, SelectionChangedEventArgs args)
    {
        if (_dataBinding || DataGroup.SelectedIndex < 0) return;
        _dataBinding = true;
        BindDataGroup();
        _dataBinding = false;
        ResetDataResult();
    }

    private void ChangeDataFormat(object sender, SelectionChangedEventArgs args)
    {
        if (_dataBinding || DataFormatBox.SelectedIndex < 0) return;
        _dataBinding = true;
        DataVariant.ItemsSource = SelectedFormat.Variants;
        DataVariant.SelectedIndex = 0;
        _dataBinding = false;
        ResetDataResult();
    }

    private void ChangeDataVariant(object sender, SelectionChangedEventArgs args)
    {
        if (!_dataBinding && DataVariant.SelectedIndex >= 0) ResetDataResult();
    }

    private void ResetDataResult()
    {
        _dataTemplate = "";
        _dataInput = _dataDestination = null;
        _dataOffset = 0;
        _dataPage = null;
        DataColumns.Children.Clear();
        DataRows.Items.Clear();
        DataLocate.ItemsSource = null;
        DataIndex.Text = DataStats.Text = "";
        DataFileTitle.Text = "解析结果";
        DataEngineLabel.Text = _dataEngine!.Catalog.Name;
        DataStatus("输出文件名  ·  " + SelectedFormat.FileName + "    请核对设备与格式后再解析。");
        UpdateDataControls();
    }

    private async void OpenDataInput(object sender, RoutedEventArgs args)
    {
        try
        {
            if (await PickOpen("*") is string path && !_closed) await LoadDataInput(path);
        }
        catch (Exception ex) { DataStatus(ex.Message, true); }
    }

    private void DataDragOver(object sender, DragEventArgs args)
    {
        if (_dataWork == null && args.DataView.Contains(StandardDataFormats.StorageItems))
            args.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void DataDrop(object sender, DragEventArgs args)
    {
        if (_dataWork != null || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        string? path = null;
        try
        {
            if (await args.DataView.GetStorageItemsAsync() is [StorageFile file]) path = file.Path;
            else DataStatus("请拖入一个数据文件。", true);
        }
        catch (Exception ex) { DataStatus(ex.Message, true); }
        finally { deferral.Complete(); }
        if (path != null) await LoadDataInput(path);
    }

    private Task LoadDataInput(string path) => DataTask("正在读取数据…", async token =>
    {
        var timer = Stopwatch.StartNew();
        string name = Path.GetFileName(path);
        int match = Array.FindIndex(_dataFormats, f => f.FileName.Equals(name, StringComparison.OrdinalIgnoreCase));
        var fmt = match < 0 ? SelectedFormat : _dataFormats[match];
        var page = await Task.Run(() => _dataEngine!.ReadAsync(fmt.Id, path, 0, token), token);
        if (match >= 0 && match != DataFormatBox.SelectedIndex) DataFormatBox.SelectedIndex = match;
        _dataDestination = Path.GetDirectoryName(path);
        ShowDataPage(page, path, 0);
        DataStatus($"解析及填表 {timer.Elapsed.TotalMilliseconds:N0} ms  ·  " + (match < 0 ? "请核对所选格式  ·  " : "") + path);
    });

    private async Task<string?> DataFolderPath()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, ActiveHandle);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private void PreviewData(object sender, RoutedEventArgs args) => BuildData(true);
    private void GenerateData(object sender, RoutedEventArgs args) => BuildData(false);
    private async void BuildData(bool preview)
    {
        await DataTask(preview ? "正在预览…" : "请选择输出文件夹…", async token =>
        {
            if (!long.TryParse(DataCount.Text, out long count) || count is < 1 or > uint.MaxValue || !uint.TryParse(DataSeed.Text, out uint seed))
                throw new ArgumentException("条数须为正整数，随机种子须为非负整数。");
            var job = new FileJob("generate", SelectedFormat.Id, Count: count, Start: DataStart.Text.Trim(),
                Interval: DataStep.Text.Trim(), Seed: seed, Variant: DataVariant.SelectedIndex, Template: _dataTemplate, Preview: preview);
            string? folder = preview ? Path.GetTempPath() : await DataFolderPath();
            if (folder == null) { DataStatus("已取消。"); return; }
            DataStatus(preview ? "正在预览…" : "正在生成并回读 " + SelectedFormat.FileName + "…");
            var (path, result) = await Task.Run(() => _dataEngine!.WriteAsync(job, folder, token), token);
            if (preview)
            {
                _dataDestination = null;
                ShowDataPage(result, null, 0);
                DataStatus($"预览前 {result.Rows.Length} 条  ·  {SelectedFormat.FileName}  ·  可直接拖入文件解析。" + result.Notice);
                return;
            }
            _dataDestination = folder;
            try
            {
                var page = await Task.Run(() => _dataEngine!.ReadAsync(job.Format, path, 0, token), token);
                ShowDataPage(page, path, 0);
                DataStatus("已生成并回读  ·  " + result.Notice + "  " + path);
            }
            catch (Exception ex) { DataStatus("文件已生成，回读未完成  ·  " + path + "  " + ex.Message, true); }
        });
    }

    private async void ShowDataFolder(object sender, RoutedEventArgs args)
    {
        try
        {
            if (_dataDestination != null) await Windows.System.Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(_dataDestination));
        }
        catch (Exception ex) { DataStatus(ex.Message, true); }
    }

    private async void ExportDataCsv(object sender, RoutedEventArgs args) =>
        await DataTask("请选择 CSV 导出文件夹…", async token =>
        {
            if (_dataInput == null || await DataFolderPath() is not string folder) { DataStatus("已取消。"); return; }
            await WriteDataCsv(folder, token);
        });

    private async Task WriteDataCsv(string folder, CancellationToken token)
    {
        DataStatus("正在导出全部记录…");
        var timer = Stopwatch.StartNew();
        var job = new FileJob("export", SelectedFormat.Id, _dataInput!, Kind: "csv");
        var (path, _) = await Task.Run(() => _dataEngine!.WriteAsync(job, folder, token), token);
        _dataDestination = folder;
        DataStatus($"CSV 已导出  ·  {timer.Elapsed.TotalMilliseconds:N0} ms  ·  {path}");
    }
}
