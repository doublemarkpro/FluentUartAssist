using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private static void DataMenuItem(MenuFlyout menu, string text, RoutedEventHandler click)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += click;
        menu.Items.Add(item);
    }

    private void ChooseDataEngine(object sender, RoutedEventArgs args)
    {
        var menu = ButtonMenu.Create();
        DataMenuItem(menu, "通用定长 · 示例模板", (_, _) =>
        {
            SetDataEngine(new(RecordLayout.Demo));
            if (GeneratingData) PreviewData(this, new());
        });
        if (File.Exists(DataProviderFile))
        {
            try
            {
                var saved = FileProvider.ReadRegistration(DataProviderFile);
                var toggle = new ToggleMenuFlyoutItem { Text = "打开数据文件时自动连接", IsChecked = saved.AutoConnect };
                toggle.Click += (_, _) =>
                {
                    try
                    {
                        if (FileProvider.ReadRegistration(DataProviderFile) != saved)
                            throw new InvalidOperationException("其他窗口已更改登记，请重新打开引擎菜单。");
                        LocalFiles.Save(DataProviderFile, saved with { AutoConnect = toggle.IsChecked });
                        DataStatus(toggle.IsChecked ? "下次打开数据文件时将自动连接。" : "已关闭自动连接，仍可手动连接。");
                    }
                    catch (Exception ex) { DataStatus(ex.Message, true); }
                };
                menu.Items.Add(toggle);
                DataMenuItem(menu, "连接上次信任的扩展", async (_, _) => await ConnectDataProvider(false));
            }
            catch (Exception) { /* Allow removing a broken registration. */ }
            DataMenuItem(menu, "忘记本地扩展", (_, _) =>
            {
                try
                {
                    File.Delete(DataProviderFile);
                    if (_dataEngine?.Layout == null) SetDataEngine(new(RecordLayout.Demo));
                    DataStatus("已移除扩展登记，原文件已保留。");
                }
                catch (Exception ex) { DataStatus(ex.Message, true); }
            });
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        DataMenuItem(menu, "加载本地扩展 (.exe)…", async (_, _) => await ConnectDataProvider(true));
        menu.ShowAt((FrameworkElement)sender);
    }

    private Task ConnectDataProvider(bool pick, FileProvider? saved = null) => DataTask("正在检查扩展…", async token =>
    {
        FileProvider provider;
        if (pick)
        {
            if (await PickOpen(".exe") is not string file) { DataStatus("已取消。"); return; }
            provider = await Task.Run(() => FileProvider.Identify(file), token);
            var confirm = Dialog("信任并运行这个本地程序？", new TextBlock
            {
                Text = "扩展以当前用户权限独立运行，可访问本机文件。仅加载来源可信、支持数据文件接口的程序。确认后记住本地路径和 SHA-256，下次打开「数据文件」时自动连接，可在「引擎」中关闭。\n\n" +
                    provider.Executable + "\n\n" + provider.Sha256,
                IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap
            }, "信任并运行", DataLayout);
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) { DataStatus("已取消。"); return; }
        }
        else provider = saved ?? FileProvider.ReadRegistration(DataProviderFile);
        DataFileEngine engine;
        try { engine = await Task.Run(() => DataFileEngine.ConnectAsync(provider, token), token); }
        catch (Exception ex) when (saved != null && ex is not OperationCanceledException)
        {
            DataStatus("自动连接失败，已保留通用模板。请从「引擎」重新加载或忘记扩展。" + ex.Message, true);
            return;
        }
        if (pick) LocalFiles.Save(DataProviderFile, provider);
        SetDataEngine(engine);
        DataStatus($"已加载 {DataGroup.Items.Count} 个设备、{engine.Catalog.Formats.Length} 种格式。请先选择实际设备。");
    });

    private void DataTemplateMenu(object sender, RoutedEventArgs args)
    {
        var menu = ButtonMenu.Create();
        if (GeneratingData && _dataEngine?.Catalog.Templates == true)
        {
            DataMenuItem(menu, "载入扩展生成模板…", async (_, _) => await DataTask("选择生成模板…", async token =>
            {
                if (await PickOpen(".json") is not string path) { DataStatus("已取消。"); return; }
                var values = await Task.Run(() => _dataEngine.TemplateAsync(path, token), token);
                SetDataEngine(_dataEngine, values.Format, values.Variant);
                _dataTemplate = path;
                DataCount.Text = values.Count.ToString();
                DataSeed.Text = values.Seed.ToString();
                DataStart.Text = values.Start;
                DataStep.Text = values.Interval;
                DataEngineLabel.Text += "   ·   " + Path.GetFileName(path);
                DataStatus("已套用生成模板。切换设备、格式或生成方式将恢复默认字段规则。");
            }));
            if (_dataTemplate != "") DataMenuItem(menu, "移除生成模板", (_, _) => ResetDataResult());
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (_dataEngine?.Layout is { } layout)
        {
            DataMenuItem(menu, "编辑定长模板…", async (_, _) => await EditRecordLayout(layout));
            DataMenuItem(menu, "导出定长模板…", async (_, _) => await DataTask("请选择保存位置…", async token =>
            {
                string? path = await PickSave(layout.Name, ".fbdata", "数据文件模板");
                if (path == null) { DataStatus("已取消。"); return; }
                await File.WriteAllTextAsync(path, layout.ToJson(), token);
                DataStatus("已保存定长模板  ·  " + path);
            }));
        }
        DataMenuItem(menu, "导入通用定长模板 (.fbdata)…", async (_, _) => await DataTask("请选择通用定长模板…", async token =>
        {
            if (await PickOpen(".fbdata") is not string path) { DataStatus("已取消。"); return; }
            if (new FileInfo(path).Length > 262144) throw new InvalidDataException("模板不得超过 256 KiB。");
            SetDataEngine(new(RecordLayout.Parse(await File.ReadAllTextAsync(path, token))));
            DataStatus("已载入定长模板，点击预览或打开文件。");
        }));
        menu.ShowAt((FrameworkElement)sender);
    }

    private Task EditRecordLayout(RecordLayout layout) => DataTask("编辑模板…", async token =>
    {
        var box = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Text = layout.ToJson(),
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 13,
            Height = Math.Clamp(DataLayout.ActualHeight - 295, 140, 450), MaxLength = 262144
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, MaxLines = 3 };
        var info = new TextBlock
        {
            Text = "Offset 从 0 起。AB 为大端，BA 为小端。Rule 支持 Fixed、Step、Random、Sine、UnixMs。应用后可从「模板」导出保存。",
            TextWrapping = TextWrapping.Wrap, FontSize = 12
        };
        var dialog = Dialog("编辑定长模板", new StackPanel { Spacing = 8, Children = { info, box, error } }, "应用", DataLayout);
        RecordLayout? updated = null;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try { updated = RecordLayout.Parse(box.Text); }
            catch (Exception ex) { error.Text = ex.Message; e.Cancel = true; }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && updated != null)
        {
            SetDataEngine(new(updated));
            DataStatus("模板已应用。需要下次复用时，请从「模板」导出。");
        }
        else DataStatus("已取消。");
    });
}
