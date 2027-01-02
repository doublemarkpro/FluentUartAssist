using FluentUartAssist.Core;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Globalization;
using System.Text.Json;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    private string[] scopeSchema = [];
    private LyLinkScopeScale[] scopeScales = [];
    private bool scopeSeparate;

    private async void EditScopeScales()
    {
        if (modal || disposed || scopeSchema.Length == 0) return;
        var channels = scopeSchema;
        var rows = V(7, Wrap("量程仅用于分轨。上下限留空时自动调整。单位仅用于标注，不换算读数。", 13),
            H(6, Sized(Small("通道"), 96), Sized(Small("单位"), 84), Sized(Small("下限"), 98), Small("上限")));
        TextBox Box(string value, int width, int length) => new()
        { Text = value, Width = width, MaxLength = length, FontSize = 13, PlaceholderText = width == 84 ? "如 mA" : "自动" };
        var fields = scopeScales.Select((s, i) =>
        {
            var unit = Box(s.Unit, 84, 10);
            var low = Box(s.Low?.ToString("R", CultureInfo.InvariantCulture) ?? "", 98, 30);
            var high = Box(s.High?.ToString("R", CultureInfo.InvariantCulture) ?? "", 98, 30);
            rows.Children.Add(H(6, Sized(T(channels[i], 13, true, LyLinkScopePlot.Color(i, dark)), 96), unit, low, high));
            return (unit, low, high);
        }).ToArray();
        if (!await Dialog("通道与分轨量程", new ScrollViewer { MaxHeight = 380, Content = rows }, "应用") ||
            disposed || channels != scopeSchema) return;
        static double? Parse(string value) => string.IsNullOrWhiteSpace(value) ? null :
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN;
        var next = fields.Select(f => new LyLinkScopeScale(f.unit.Text.Trim(), Parse(f.low.Text), Parse(f.high.Text))).ToArray();
        int invalid = Array.FindIndex(next, s => !s.IsValid);
        if (invalid >= 0) { Warn($"{channels[invalid]} 量程无效。上下限请同时留空或输入由小到大的两个数字。"); return; }
        scopeScales = next;
        scopeSeparate = true;
        Render();
    }

    private async void ScopeProfile(bool load)
    {
        if (modal || disposed || XamlRoot == null || scopeSchema.Length == 0) return;
        var current = new LyLinkScopeProfile(scopeSchema, scopeScales, scopeMask, scopeSeparate);
        modal = true;
        try
        {
            if (load)
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                picker.FileTypeFilter.Add(".json");
                if (await picker.PickSingleFileAsync() is not { Path: string file } || disposed) return;
                await using var input = File.OpenRead(file);
                if (input.Length > 32_768) throw new InvalidDataException("通道设置过大。");
                var loaded = await JsonSerializer.DeserializeAsync<LyLinkScopeProfile>(input)
                    ?? throw new InvalidDataException("没有通道设置。");
                loaded.Validate(scopeSchema);
                scopeMask = loaded.Visible;
                scopeSeparate = loaded.Separate;
                scopeScales = loaded.Scales;
                scopeNote = "已载入通道显示设置";
            }
            else
            {
                var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
                { SuggestedFileName = "Scope-channels", DefaultFileExtension = ".json" };
                picker.FileTypeChoices.Add("通道显示设置", new[] { ".json" });
                if (await picker.PickSaveFileAsync() is not { Path: string file } || disposed) return;
                if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 JSON 文件。");
                await File.WriteAllTextAsync(file, JsonSerializer.Serialize(current));
                scopeNote = "已保存通道显隐、单位、量程和布局";
            }
        }
        catch (Exception ex) { if (!disposed) Warn("通道设置 · " + ex.Message); }
        finally { modal = false; if (!disposed && page == 12) Render(); }
    }
}
