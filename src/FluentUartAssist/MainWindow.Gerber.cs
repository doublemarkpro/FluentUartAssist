using System.Buffers;
using System.Runtime.InteropServices.WindowsRuntime;
using FluentUartAssist.Core;
using FluentUartAssist.Drawings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private GerberBoard? _gerber => _tab.Board;
    private CancellationTokenSource? _gerberLoad, _gerberDrawing;
    private bool _gerberSelecting;
    private readonly List<FontIcon> _gerberEyes = [];
    private readonly List<Border> _gerberSwatches = [];
    private bool GerberLight => GerberLayout.ActualTheme == ElementTheme.Light;

    private void GerberThemeChanged(FrameworkElement sender, object args)
    {
        if (_closed || (_gerber == null && _drawing == null)) return;
        if (_gerber != null) UpdateGerberSwatches();
        RenderGerber();
    }

    private void UpdateGerberSwatches()
    {
        bool composite = GerberRender.BoardOpacity(_tab.Layers) > .35;
        for (int i = 0; i < _gerberSwatches.Count; i++)
            _gerberSwatches[i].Background = new SolidColorBrush(ColorOf(GerberRender.Color(_tab.Layers[i], GerberLight, composite, BoardColors)));
    }

    private void OpenGerber(object sender, RoutedEventArgs args)
    {
        if (FocusFloating(GerberLayout)) { NavGerber.IsChecked = false; return; }
        HideWorkspaces();
        NavGerber.IsChecked = true;
        GerberLayout.Visibility = Visibility.Visible;
        NavGerber.StartBringIntoView();
        SyncRail();
    }

    private async void GerberPick(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker();
            if (sender is MenuFlyoutItem { Tag: "Altium" })
            {
                picker.FileTypeFilter.Add(".schdoc");
                picker.FileTypeFilter.Add(".pcbdoc");
            }
            else picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, ActiveHandle);
            var files = await picker.PickMultipleFilesAsync();
            if (!_closed && files.Count != 0) await LoadGerber(files.Select(f => f.Path).ToArray());
        }
        catch (Exception ex) { if (!_closed) Notify("无法选择图纸。" + ex.Message); }
    }

    private async void DrawingFolderPick(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, ActiveHandle);
            if (await picker.PickSingleFolderAsync() is not { } folder || _closed) return;
            var path = folder.Path;
            var files = await Task.Run(() => DrawingFiles.AltiumFolder(path));
            if (_closed) return;
            if (files.Length == 0) Notify("所选文件夹中没有 SchDoc 或 PcbDoc，未搜索子文件夹。");
            else await LoadGerber(files);
        }
        catch (Exception ex) { if (!_closed) Notify("无法打开图纸文件夹。" + ex.Message); }
    }

    private async void GerberExample(object sender, RoutedEventArgs args) =>
        await LoadGerber([Path.Combine(AppContext.BaseDirectory, "Assets", "USB-UART_RevB.zip")]);

    private async Task LoadGerber(string[] paths)
    {
        if (_gerberLoad != null || _closed) return;
        using var source = _gerberLoad = new();
        GerberBusy.Visibility = Visibility.Visible;
        GerberBusy.IsActive = true;
        GerberOpen.IsEnabled = DrawingBatch.IsEnabled = GerberDemo.IsEnabled = false;
        try
        {
            var failed = new List<string>();
            TabViewItem? last = null;
            foreach (var group in DrawingFiles.Group(paths))
            {
                source.Token.ThrowIfCancellationRequested();
                try
                {
                    var drawing = await Task.Run(async () => AltiumDrawing.Supports(group[0])
                        ? new DrawingTab(await AltiumDrawing.OpenAsync(group[0], source.Token), null)
                        : new DrawingTab(null, GerberBoard.Open(group, source.Token)), source.Token);
                    if (_closed || source.IsCancellationRequested)
                    {
                        if (drawing.Document != null) await drawing.Document.DisposeAsync();
                        return;
                    }
                    last = AddDrawingTab(drawing, group);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(Path.GetFileName(group[0]) + " · " + ex.Message);
                }
            }
            // Avoid rebuilding the inspector and starting a render for every file in a batch.
            if (!_closed && last?.Tag is DrawingTab tab)
            {
                DrawingTabs.SelectedItem = last;
                ShowDrawingTab(tab);
            }
            if (!_closed && failed.Count != 0)
                Notify($"有 {failed.Count} 份图纸无法打开。{failed[0]}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed) Notify("打开图纸失败。" + ex.Message);
        }
        finally
        {
            _gerberLoad = null;
            if (!_closed)
            {
                GerberBusy.IsActive = false;
                GerberBusy.Visibility = Visibility.Collapsed;
                GerberOpen.IsEnabled = DrawingBatch.IsEnabled = GerberDemo.IsEnabled = true;
            }
        }
    }

    private void BuildGerberList()
    {
        GerberList.Items.Clear();
        _gerberEyes.Clear();
        _gerberSwatches.Clear();
        var sequence = new Dictionary<GerberKind, int>();
        for (int i = 0; i < _tab.Layers.Length; i++)
        {
            var layer = _tab.Layers[i].Layer;
            int n = sequence[layer.Kind] = sequence.GetValueOrDefault(layer.Kind)+1;
            string title = layer.Kind == GerberKind.Other ? Path.GetFileName(layer.FileName) : layer.Title;
            if (layer.Kind != GerberKind.Other && _tab.Layers.Count(v => v.Layer.Kind == layer.Kind && v.Layer.Code == layer.Code) > 1)
                title += $" {n}";
            var row = new Grid { ColumnSpacing = 6, ColumnDefinitions =
            {
                new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto }
            }};
            var eye = new FontIcon { FontSize = 15 };
            _gerberEyes.Add(eye);
            var button = new Button { Style = (Style)Root.Resources["LogTool"], Content = eye, Tag = i };
            button.Click += GerberToggle;
            AutomationProperties.SetName(button, "显示或隐藏" + title);
            ToolTipService.SetToolTip(button, "显示或隐藏" + title);
            var swatch = new Border { Width = 14, Height = 14, CornerRadius = new(3),
                BorderBrush = new SolidColorBrush(ColorOf(0x737373, 120)), BorderThickness = new(.6) };
            _gerberSwatches.Add(swatch);
            var label = new TextBlock { Text = title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center };
            var suffix = new TextBlock { Text = layer.Kind == GerberKind.Other ? "" : layer.Code, Style = (Style)Root.Resources["Caption"], MaxWidth = 52,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0,0,4,0) };
            Grid.SetColumn(swatch,1); Grid.SetColumn(label,2); Grid.SetColumn(suffix,3);
            row.Children.Add(button); row.Children.Add(swatch); row.Children.Add(label); row.Children.Add(suffix);
            ToolTipService.SetToolTip(row, layer.FileName);
            AutomationProperties.SetName(row, title + " " + layer.FileName);
            GerberList.Items.Add(row);
        }
    }

    private void GerberPreset(BoardSide side)
    {
        if (_drawing != null) { DrawingPreset(side); return; }
        if (_gerber == null) return;
        GerberSolo.IsChecked = false;
        _tab.BeforeSolo = null;
        var previous = _tab.View;
        _tab.Layers = GerberStyle.Preset(_gerber, side);
        _tab.View = _tab.View with { Back = side == BoardSide.Back };
        UpdateDrawingSide(side);
        int index = Array.FindIndex(_tab.Layers, s => s.Visible && s.Layer.Kind is GerberKind.TopCopper or GerberKind.BottomCopper);
        GerberList.SelectedIndex = index >= 0 ? index : Array.FindIndex(_tab.Layers, v => v.Visible);
        RefreshGerberLayers();
        if (previous.Scale <= 0) FitGerber();
        else
        {
            // A flipped or stacked view should keep the same feature under the centre.
            var center = new PcbPoint(GerberSurface.ActualWidth/2 + 16, GerberSurface.ActualHeight/2 + 14);
            _tab.View = _tab.View with { Origin = center, Center = previous.Board(center) };
            RenderGerber();
        }
    }

    private void GerberToggle(object sender, RoutedEventArgs args)
    {
        int i = (int)((Button)sender).Tag;
        if (_tab.BeforeSolo != null)
        {
            if (GerberList.SelectedIndex == i) RestoreGerberLayers();
            else GerberList.SelectedIndex = i;
            return;
        }
        var item = _tab.Layers[i];
        _tab.Layers[i] = item with { Visible = !item.Visible };
        GerberList.SelectedIndex = i;
        RefreshGerberLayers();
        RenderGerber();
    }

    private void GerberVisibility(object sender, RoutedEventArgs args)
    {
        string mode = (string)((MenuFlyoutItem)sender).Tag;
        if (_tab.BeforeSolo != null) RestoreGerberLayers(false);
        for (int i = 0; i < _tab.Layers.Length; i++)
            _tab.Layers[i] = _tab.Layers[i] with { Visible = mode == "all" };
        RefreshGerberLayers();
        RenderGerber();
    }

    private void RefreshGerberLayers()
    {
        UpdateGerberSwatches();
        for (int i = 0; i < _gerberEyes.Count; i++)
        {
            _gerberEyes[i].Glyph = _tab.Layers[i].Visible ? "\uE7B3" : "\uED1A";
            ((Grid)GerberList.Items[i]).Opacity = _tab.Layers[i].Visible ? 1 : .55;
        }
        GerberSelectionChanged();
        if (_gerber == null) return;
        var b = _gerber.Profile ?? _gerber.Bounds;
        string scope = _gerber.Profile.HasValue ? "板框" : "图形范围";
        GerberFooter.Text = $"已加载 {_tab.Layers.Length} 个图层  ·  可见 {_tab.Layers.Count(s => s.Visible)}   |   {scope} {b.Width:F2} × {b.Height:F2} mm   |   滚轮缩放，左右键拖动平移，右键单击清除测量";
    }

    private void GerberSoloChanged(object sender, RoutedEventArgs args)
    {
        if (GerberSolo.IsChecked != true) { RestoreGerberLayers(); return; }
        if (GerberList.SelectedIndex < 0) GerberList.SelectedIndex = 0;
        _tab.BeforeSolo = _tab.Layers;
        ShowSoloGerber();
    }

    private void RestoreGerberLayers(bool redraw = true)
    {
        GerberSolo.IsChecked = false;
        if (_tab.BeforeSolo != null) _tab.Layers = _tab.BeforeSolo;
        _tab.BeforeSolo = null;
        if (!redraw) return;
        RefreshGerberLayers();
        RenderGerber();
    }

    private void ShowSoloGerber()
    {
        _tab.Layers = _tab.Layers.Select((item,i) => item with { Visible = i == GerberList.SelectedIndex, Opacity = 1 }).ToArray();
        RefreshGerberLayers();
        RenderGerber();
    }

    private void GerberSelection(object sender, SelectionChangedEventArgs args)
    {
        if (_bindingDrawing) return;
        if (_tab.BeforeSolo != null && GerberList.SelectedIndex >= 0) ShowSoloGerber();
        else GerberSelectionChanged();
    }

    private void GerberSelectionChanged()
    {
        int i = GerberList.SelectedIndex;
        if ((uint)i >= _tab.Layers.Length) return;
        _gerberSelecting = true;
        var layer = _tab.Layers[i].Layer;
        GerberLayerFile.Text = Path.GetFileName(layer.FileName);
        ToolTipService.SetToolTip(GerberLayerFile, layer.FileName);
        GerberLayerInfo.Text = $"{layer.Title}   ·   {layer.Marks.Count:N0} 个图元";
        GerberAlpha.Value = Math.Round(_tab.Layers[i].Opacity*100);
        GerberAlphaLabel.Text = $"{GerberAlpha.Value:0}%";
        _gerberSelecting = false;
    }

    private void GerberAlphaChange(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_bindingDrawing || _gerberSelecting || _gerber == null || GerberList.SelectedIndex < 0) return;
        int i = GerberList.SelectedIndex;
        _tab.Layers[i] = _tab.Layers[i] with { Opacity = args.NewValue/100 };
        GerberAlphaLabel.Text = $"{args.NewValue:0}%";
        UpdateGerberSwatches();
        RenderGerber();
    }

    private void GerberSide(object sender, RoutedEventArgs args) => GerberPreset((BoardSide)int.Parse((string)((ToggleButton)sender).Tag));
    private void GerberFlip(object sender, RoutedEventArgs args) => GerberPreset(_tab.View.Back ? BoardSide.Front : BoardSide.Back);
    private void GerberMirror(object sender, RoutedEventArgs args)
    {
        if (_tab.View.Scale <= 0) return;
        var center = new PcbPoint(GerberSurface.ActualWidth / 2, GerberSurface.ActualHeight / 2);
        if (_gerber != null) center += new PcbPoint(16, 14);
        _tab.View = _tab.View.ToggleMirror(center);
        GerberMirrorButton.IsChecked = _tab.View.Mirror;
        _gerberHover = null;
        RenderGerber();
    }
    private void GerberRotate(object sender, RoutedEventArgs args)
    {
        _tab.View = _tab.View with { Turns = (_tab.View.Turns+1)%4 };
        FitGerber();
    }
    private void GerberFit(object sender, RoutedEventArgs args) => FitGerber();
    private void GerberResize(object sender, SizeChangedEventArgs args)
    {
        SizeGerber();
        if (args.NewSize.Width != args.PreviousSize.Width && DrawingTabs.SelectedItem != null) RevealDrawingTab();
    }
    private void SizeGerber()
    {
        double width = GerberLayout.ActualWidth;
        GerberInspector.Width = DrawingInspector.Width = Math.Clamp(width*.246, 196, 294);
        DrawingLayerScroll.MaxHeight = 32 * Math.Clamp(Math.Floor(GerberLayout.ActualHeight / 94), 3, 9);
        GerberLayerDetail.Visibility = ShowFlash(GerberLayout.ActualHeight >= 650);
        double titleThreshold = _gerber != null ? 1045 : _drawing != null ? 880 : 0;
        GerberTitle.Visibility = ShowFlash(!_floating.ContainsKey(GerberLayout) && width >= titleThreshold);
        DrawingBatchLabel.Visibility = ShowFlash(width >= 795 || (_drawing == null && _gerber == null));
        GerberFitLabel.Visibility = GerberRotateLabel.Visibility = ShowFlash(width >= 865);
        BoardPaletteLabel.Visibility = ShowFlash(width >= 670);
    }

    private void GerberSurfaceResize(object sender, SizeChangedEventArgs args)
    {
        DrawingNetBar.MaxWidth = Math.Max(0, args.NewSize.Width - 178);
        GerberOverlay.Clip = new RectangleGeometry { Rect = new(0,0,args.NewSize.Width,args.NewSize.Height) };
        GerberSurface.Clip = new RectangleGeometry { Rect = new(0,0,args.NewSize.Width,args.NewSize.Height) };
        FitGerber();
    }

    private void FitGerber()
    {
        if (_bindingDrawing || (_gerber == null && _drawing == null) || GerberSurface.ActualWidth < 60 || GerberSurface.ActualHeight < 60) return;
        var fit = _drawing != null
            ? FitDrawing(_drawing.FrameBounds(_tab.Outline), GerberSurface.ActualWidth, GerberSurface.ActualHeight)
            : GerberView.Fit(GerberStyle.VisibleBounds(_gerber!, _tab.Layers), GerberSurface.ActualWidth, GerberSurface.ActualHeight,
                _tab.View.Turns, _tab.View.Back);
        _tab.View = fit with { Mirror = _tab.View.Mirror };
        _tab.FitScale = _tab.View.Scale;
        RenderGerber();
    }

    private GerberView _gerberFrame;
    private PcbPoint _frameMargin;

    // The image has its own transform. Moving it does not measure the layout or
    // schedule a new raster for every pointer sample.
    private bool PositionGerberFrame()
    {
        var view = _tab.View;
        if (GerberImage.Source == null || _gerberFrame.Scale <= 0 || _gerberFrame.Turns != view.Turns ||
            _gerberFrame.Back != view.Back || _gerberFrame.Mirror != view.Mirror) return false;
        var origin = view.Screen(_gerberFrame.Board(default));
        double scale = view.Scale / _gerberFrame.Scale;
        DrawingTransform.TranslateX = origin.X;
        DrawingTransform.TranslateY = origin.Y;
        DrawingTransform.ScaleX = DrawingTransform.ScaleY = scale;
        if (_gerber != null)
        {
            HorizontalTicks.TranslateX = origin.X;
            VerticalTicks.TranslateY = origin.Y;
            HorizontalTicks.ScaleX = VerticalTicks.ScaleY = scale;
        }
        return scale == 1 && Math.Abs(origin.X + _frameMargin.X) <= _frameMargin.X * .55 + .01 &&
            Math.Abs(origin.Y + _frameMargin.Y) <= _frameMargin.Y * .55 + .01;
    }

    private void PanDrawing(PcbPoint origin)
    {
        _tab.View = _tab.View with { Origin = origin };
        _gerberHover = null;
        if (GerberMeasure.IsChecked == true) DrawGerberMeasurement();
        if (!PositionGerberFrame() && _gerberDrawing == null) RenderGerber(true);
    }

    private static void UpdateFrame(Image image, int width, int height, double w, double h, byte[] bytes)
    {
        if (image.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            image.Source = bitmap = new WriteableBitmap(width, height);
        image.Width = w;
        image.Height = h;
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(bytes, 0, checked(width * height * 4));
        bitmap.Invalidate();
    }

    private async void RenderGerber(bool panning = false)
    {
        double w = GerberSurface.ActualWidth, h = GerberSurface.ActualHeight;
        if (_bindingDrawing || _closed || (_gerber == null && _drawing == null) || w < 60 || h < 60 || _tab.View.Scale <= 0) return;
        if (!panning)
        {
            GerberZoom.Content = $"{_tab.View.Scale / _tab.FitScale:P0}";
            DrawGerberMeasurement();
            PositionGerberFrame();
        }
        double dpi = Math.Min(GerberSurface.XamlRoot?.RasterizationScale ?? 1, Math.Sqrt(12_000_000/(w*h)));
        // Prefetch all three formats without reducing DPI or exceeding the pixel budget.
        double extra = Math.Clamp((Math.Sqrt(12_000_000 / (w*h*dpi*dpi)) - 1) / 2, 0, .22);
        var margin = new PcbPoint(Math.Floor(Math.Min(220, w*extra)*dpi)/dpi,
                                  Math.Floor(Math.Min(180, h*extra)*dpi)/dpi);
        var current = _tab.View;
        var view = current with { Origin = current.Origin + margin };
        int width = (int)Math.Ceiling((w+2*margin.X)*dpi), height = (int)Math.Ceiling((h+2*margin.Y)*dpi);
        byte[]? rented = null;
        int length = checked(width * height * 4);
        var drawing = _drawing != null
            ? new DrawingRender(_drawing, view, width, height, dpi, GerberLight, [.._tab.Visible], _tab.Selected,
                _tab.Pour, _tab.Outline, ActiveSurface) { Colors = BoardColors, Highlight = _tab.Net } : null;
        var gerber = drawing == null
            ? new GerberRender([.._tab.Layers], view, width, height, dpi, GerberLight) { Colors = BoardColors } : null;
        _gerberDrawing?.Cancel();
        using var source = _gerberDrawing = new();
        bool refill = false;
        try
        {
            if (!panning) await Task.Delay(12,source.Token);
            rented = ArrayPool<byte>.Shared.Rent(length);
            await Task.Run(() =>
            {
                if (drawing != null) drawing.Pixels(source.Token, rented);
                else gerber!.PaintFrame(source.Token, rented);
            }, source.Token);
            if (_closed || source.IsCancellationRequested) return;
            UpdateFrame(GerberImage, width, height, w + margin.X * 2, h + margin.Y * 2, rented);
            if (gerber != null)
            {
                int top = (int)Math.Ceiling(25*dpi), left = (int)Math.Ceiling(36*dpi);
                gerber.PaintRuler(rented, width, top);
                UpdateFrame(HorizontalRuler, width, top, GerberImage.Width, 25, rented);
                gerber.PaintRuler(rented, left, height);
                UpdateFrame(VerticalRuler, left, height, 36, GerberImage.Height, rented);
                RulerCorner.Background = new SolidColorBrush(ColorOf(GerberLight ? 0xf2f5f9u : 0x132238u));
                GerberRulers.Visibility = Visibility.Visible;
            }
            _gerberFrame = view;
            _frameMargin = margin;
            // The pointer may have moved while this frame was in flight. Anchor
            // it to the latest view instead of snapping back to the old position.
            refill = !PositionGerberFrame() && current != _tab.View;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed && !source.IsCancellationRequested) Notify("绘制图纸失败。" + ex.Message); }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            if (_gerberDrawing == source) _gerberDrawing = null;
        }
        if (refill && !source.IsCancellationRequested) RenderGerber(true);
    }

    private async void GerberExport(object sender, RoutedEventArgs args)
    {
        if (_gerber == null) return;
        try
        {
            string ext = (string)((MenuFlyoutItem)sender).Tag;
            string name = Path.GetFileNameWithoutExtension(_gerber.Name);
            var b = GerberStyle.VisibleBounds(_gerber, _tab.Layers);
            double width = Math.Max(.01,b.Width), height = Math.Max(.01,b.Height);
            if (_tab.View.Turns%2 != 0) (width,height) = (height,width);
            double scale = 3000/Math.Max(width,height);
            int w = (int)Math.Ceiling(width*scale)+72, h = (int)Math.Ceiling(height*scale)+72;
            var view = _tab.View with { Center = b.Center, Origin = new(w/2d,h/2d), Scale = scale };
            var render = new GerberRender([.._tab.Layers],view,w,h,1,GerberLight) { Colors = BoardColors };
            if (await PickSave(name, ext, "可见图层 " + ext[1..].ToUpperInvariant()) is not string path || _closed) return;
            await Task.Run(() => render.Export(path,ext == ".svg"));
            if (!_closed) Notify("已导出 " + path);
        }
        catch (Exception ex) { if (!_closed) Notify("导出板图失败。" + ex.Message); }
    }
}
