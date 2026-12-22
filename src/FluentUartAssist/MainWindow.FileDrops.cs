using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly Dictionary<FrameworkElement, FileDropPage> _fileDrops = [];

    private void InitializeFileDrops()
    {
        var hint = (DataTemplate)Root.Resources["FileDropHint"];
        void Register(Grid page, Func<bool> ready, params FileDropZone[] zones) =>
            _fileDrops.Add(page, new(page, hint, () => !_closed && !_exiting && ready(), message => Notify(message), zones));

        Register(PowerLayout, () => !_projectBusy && _powerJob == null,
            new FileDropZone(PowerLayout, () => "打开 DLOG 电源记录", async path =>
            {
                if (path == null || !path.EndsWith(".dlog", StringComparison.OrdinalIgnoreCase))
                    Notify("请拖入一个可读取的 .dlog 文件。");
                else await LoadPowerAsync(path);
            }));
        Register(LogicLayout, () => !AnalysisBusy,
            new FileDropZone(LogicLayout, () => "打开逻辑波形", async path =>
            {
                if (path == null || !LogicFileTypes.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                    Notify("请拖入一个可读取的 .dsl、.fbwave 或 .fbseries 文件。");
                else await OpenLogicFile(path);
            }));
        Register(DataLayout, () => _dataEngine != null && _dataWork == null,
            new FileDropZone(DataLayout, () => "解析数据文件", async path =>
            {
                if (path == null) { DataStatus("请拖入一个可读取的数据文件。", true); return; }
                DataTabs.SelectedItem = DataParseTab;
                await LoadDataInput(path);
            }));
        Register(GerberLayout, () => _gerberLoad == null,
            new FileDropZone(GerberLayout, () => "打开 SchDoc、PcbDoc、Gerber 或 ZIP", async path =>
            {
                if (path == null) Notify("请拖入单个文件或 ZIP，多选图层请使用「打开文件」。");
                else await LoadGerber([path]);
            }));
        Register(FlashLayout, () => _flashKind != null && !_flashUpdating && _flashTask == null,
            Firmware(FlashBootCard, true), Firmware(FlashAppCard, false));
    }

    private FileDropZone Firmware(Grid card, bool boot) =>
        new(card, () => boot ? "载入 BOOT" : IsDsp ? "载入固件" : "载入 APP", path =>
        {
            if (path == null) FlashLine("每个区域一次只接受一个可读取的文件。", "错误");
            else ImportFlash(boot, path);
            return Task.CompletedTask;
        });
}
