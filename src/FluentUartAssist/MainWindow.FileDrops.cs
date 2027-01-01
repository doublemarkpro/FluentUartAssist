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

        Register(WireLayout, () => CanExtractWire,
            new FileDropZone(WireLayout, () => "智能提取 TXT / LOG 日志中的报文", LoadWireLog));
        Register(PowerLayout, () => !_projectBusy && _powerJob == null && !_nBusy && _nStop == null,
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
            new FileDropZone(GerberLayout, () => "分标签打开图纸，同目录 Gerber 散层合并", _ =>
            {
                Notify("请拖入 1 至 128 个可读取的图纸文件。");
                return Task.CompletedTask;
            }, LoadGerber));
        Register(FlashLayout, () => _flashKind != null && !_flashUpdating && _flashTask == null,
            Firmware(FlashBootCard, true), Firmware(FlashAppCard, false));
        Register(LyLinkLayout, () => _lyLink?.CanDropFirmware == true,
            new FileDropZone(LyLinkLayout, () => "添加在线烧录固件", _ =>
            {
                Notify("请拖入可读取的 BIN、HEX、ELF 或 AXF 固件。");
                return Task.CompletedTask;
            }, paths => _lyLink?.LoadFlash(paths) ?? Task.CompletedTask));
    }

    private FileDropZone Firmware(Grid card, bool boot) =>
        new(card, () => boot ? "载入 BOOT" : IsDsp ? "载入固件" : "载入 APP", path =>
        {
            if (path == null) FlashLine("每个区域一次只接受一个可读取的文件。", "错误");
            else ImportFlash(boot, path);
            return Task.CompletedTask;
        });
}
