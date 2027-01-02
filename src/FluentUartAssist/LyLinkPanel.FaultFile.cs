using FluentUartAssist.Core;
using Microsoft.Windows.Storage.Pickers;
using System.Text;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    LyLinkFaultRecord? faultRecord;
    bool faultArchive;
    bool FaultExample => faultArchive ? faultRecord?.Example == true : !faultReal;
    string FaultSymbolStatus => faultImage == null ? "" :
        faultRecord?.MatchesCode(faultImage) == true ? "与采集时的代码一致" : "仅按地址推算，未核对固件";

    async void StoreFaultRecord(LyLinkFaultSnapshot snap)
    {
        if (disposed || busy || modal || XamlRoot == null) return;
        modal = true;
        try
        {
            var record = faultRecord ?? LyLinkFaultRecord.Create("离线示例 · 模拟数据",
                new("STM32F407VE", 0x2ba01477, 0x410fc241, 0x20000000, 128 * 1024), true, snap, null);
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = $"HardFault-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultFileExtension = ".json"
            };
            picker.FileTypeChoices.Add("异常现场", new[] { ".json" });
            if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 JSON 文件。");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await File.WriteAllTextAsync(temp, record.ToJson(), new UTF8Encoding(false));
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
            if (!disposed) { Log("HardFault", "已保存现场文件"); Render(); }
        }
        catch (Exception ex) { if (!disposed) Warn(ex.Message); }
        finally { modal = false; }
    }

    async void OpenFaultRecord()
    {
        if (disposed || busy || modal || XamlRoot == null) return;
        modal = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".json");
            if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
            var record = await Task.Run(() =>
            {
                using var file = File.OpenRead(path);
                if (file.Length > 32768) throw new InvalidDataException("现场文件超过 32 KiB。");
                using var reader = new StreamReader(file, new UTF8Encoding(false, true));
                return LyLinkFaultRecord.Parse(reader.ReadToEnd());
            });
            if (disposed) return;
            faultSnapshot = record.Decode();
            faultRecord = record;
            faultArchive = true;
            faultReal = false;
            faultWhen = record.Description;
            faultImage = null;
            faultElfName = error = "";
            StateChanged?.Invoke();
            Render();
        }
        catch (Exception ex) { if (!disposed) Warn("未能打开现场。已保留原始内容。" + ex.Message); }
        finally { modal = false; }
    }
}
