using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private FlashBlock? _flashReadback;

    private async Task ShowFlashDetails(FlashPlan plan)
    {
        var dialog = Dialog("固件检查通过", new ScrollViewer
        {
            MaxHeight = 390,
            Content = new TextBlock { Text = string.Join("\n\n", plan.Details), TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"), FontSize = 13, IsTextSelectionEnabled = true }
        }, "");
        dialog.CloseButtonText = "关闭";
        await dialog.ShowAsync();
    }

    private async void FlashMergeFiles(object sender, RoutedEventArgs args)
    {
        if (_flashTask != null || IsDsp) return;
        try
        {
            var options = CurrentFlash();
            using var plan = await Task.Run(() => FlashPlan.Prepare(options, FlashOperation.Preview, true));
            var hex = await Task.Run(() => MspImage.ToHex(plan.Blocks, options.Backend == FlashBackend.Msp430 ? MspImage.Limit : StmFlash.End));
            if (await PickSave("Firmware", ".hex", "Intel HEX") is not string path) return;
            await SaveFlashBytes(path, Encoding.ASCII.GetBytes(hex));
            FlashLine("已导出勾选的映像 · " + path, "成功");
        }
        catch (Exception ex) { FlashLine(ex.Message, "错误"); }
    }

    private async Task SaveFlashBytes(string path, byte[] bytes)
    {
        if (new[] { _bootPath, _appPath }.Contains(path, StringComparer.OrdinalIgnoreCase))
            throw new IOException("请使用其他文件名，避免覆盖源固件。");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private async void ShowFlashMemory(object sender, RoutedEventArgs args)
    {
        if (!IsMsp || _flashTask != null) return;
        try
        {
            bool custom = SelectedArea == MspScope.Custom;
            string from = _customFrom, to = _customTo;
            while (!_closed && IsMsp)
            {
                var whole = new CheckBox { Content = "全部主存储区", IsChecked = !custom };
                var start = new TextBox { Header = "起始地址", Text = from, Width = 150, IsEnabled = custom };
                var end = new TextBox { Header = "结束地址（含）", Text = to, Width = 150, IsEnabled = custom };
                whole.Click += (_, _) => start.IsEnabled = end.IsEnabled = whole.IsChecked != true;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { start, end } };
                var hint = new TextBlock { Text = "不需要导入固件。读取完成后复位运行，结果保留到关闭软件。", TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                var panel = new StackPanel { Spacing = 8, Children = { whole, row, hint } };
                var dialog = Dialog("读取 MSP430 主存储区", new ScrollViewer { MaxHeight = 490, Content = panel }, "读取");
                var result = _flashReadback;
                if (result != null)
                {
                    panel.Children.Add(new TextBlock { Text = $"上次读取  ·  {result}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    var ascii = new ComboBox { ItemsSource = new[] { "地址 / HEX / ASCII", "Intel HEX" }, SelectedIndex = 0 };
                    var previous = new Button { Content = "上一页" };
                    var next = new Button { Content = "下一页" };
                    var page = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                    panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { ascii, previous, page, next } });
                    var text = new TextBlock { IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas"), FontSize = 11 };
                    var scroll = new ScrollViewer { Height = 158, HorizontalScrollMode = ScrollMode.Enabled,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Content = text };
                    panel.Children.Add(scroll);
                    const int length = 1024;
                    int at = 0;
                    void Render()
                    {
                        var chunk = new FlashBlock(result.Address + at, result.Data[at..Math.Min(result.Data.Length, at + length)]);
                        text.Text = ascii.SelectedIndex == 1 ? MspImage.ToHex(new[] { chunk }) : DumpFlash(chunk);
                        previous.IsEnabled = at != 0;
                        next.IsEnabled = at + length < result.Data.Length;
                        page.Text = $"{1 + at / length}/{1 + (result.Data.Length - 1) / length}";
                        scroll.ChangeView(0, 0, null, true);
                    }
                    previous.Click += (_, _) => { at -= length; Render(); };
                    next.Click += (_, _) => { at += length; Render(); };
                    ascii.SelectionChanged += (_, _) => Render();
                    Render();
                    var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    foreach (var action in new[] { "复制全文", "导出 HEX", "导出 BIN" })
                    {
                        var button = new Button { Content = action };
                        button.Click += async (_, _) =>
                        {
                            try
                            {
                                if (action == "复制全文")
                                {
                                    var package = new DataPackage();
                                    package.SetText(ascii.SelectedIndex == 1 ? MspImage.ToHex(new[] { result }) : DumpFlash(result));
                                    Clipboard.SetContent(package);
                                    hint.Text = "已复制本次读取的全部数据。";
                                }
                                else
                                {
                                    bool hex = action == "导出 HEX";
                                    var path = await PickSave($"MSP430-{result.Address:X5}", hex ? ".hex" : ".bin", action);
                                    if (path == null) return;
                                    await SaveFlashBytes(path, hex ? Encoding.ASCII.GetBytes(MspImage.ToHex(new[] { result })) : result.Data);
                                    hint.Text = "已导出到 " + path;
                                }
                            }
                            catch (Exception ex) { hint.Text = ex.Message; }
                        };
                        commands.Children.Add(button);
                    }
                    panel.Children.Add(commands);
                }
                dialog.CloseButtonText = "关闭";
                (int, int)? range = null;
                dialog.PrimaryButtonClick += (_, e) =>
                {
                    try
                    {
                        if (whole.IsChecked != true) range = MspWorkflow.ParseRange(start.Text, end.Text);
                    }
                    catch (Exception ex) { e.Cancel = true; hint.Text = ex.Message; }
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
                custom = range != null; from = start.Text; to = end.Text;
                await ExecuteFlash("Read", range);
                if (result == _flashReadback || FlashLayout.Visibility != Visibility.Visible) return;
            }
        }
        catch (Exception ex) { FlashLine(ex.Message, "错误"); }
    }

    private static string DumpFlash(FlashBlock b)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < b.Data.Length; i += 16)
        {
            var row = b.Data.AsSpan(i, Math.Min(16, b.Data.Length - i));
            sb.Append($"0x{b.Address + i:X5}  ");
            foreach (byte value in row) sb.Append($"{value:X2} ");
            sb.Append(' ', (16 - row.Length) * 3 + 1);
            foreach (byte value in row) sb.Append(value is >= 32 and < 127 ? (char)value : '.');
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
