using System.Runtime.InteropServices.WindowsRuntime;
using FluentUartAssist.Core;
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
    private GerberBoard? _gerber;
    private GerberStyle[] _gerberLayers = [];
    private GerberStyle[]? _gerberBeforeSolo;
    private GerberView _gerberView;
    private double _gerberFitScale;
    private CancellationTokenSource? _gerberLoad, _gerberDrawing;
    private bool _gerberSelecting;
    private readonly List<FontIcon> _gerberEyes = [];
    private readonly List<Border> _gerberSwatches = [];
    private bool GerberLight => GerberLayout.ActualTheme == ElementTheme.Light;

    private void GerberThemeChanged(FrameworkElement sender, object args)
    {
        if (_gerber == null || _closed) return;
        UpdateGerberSwatches();
        RenderGerber();
    }

    private void UpdateGerberSwatches()
    {
        bool composite = GerberRender.BoardOpacity(_gerberLayers) > .35;
        for (int i = 0; i < _gerberSwatches.Count; i++)
            _gerberSwatches[i].Background = new SolidColorBrush(ColorOf(GerberRender.Color(_gerberLayers[i], GerberLight, composite)));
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
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, ActiveHandle);
            var files = await picker.PickMultipleFilesAsync();
            if (!_closed && files.Count != 0) await LoadGerber(files.Select(f => f.Path).ToArray());
        }
        catch (Exception ex) { if (!_closed) Notify("无法选择板图。" + ex.Message); }
    }

    private async void GerberExample(object sender, RoutedEventArgs args) =>
        await LoadGerber([Path.Combine(AppContext.BaseDirectory, "Assets", "USB-UART_RevB.zip")]);

    private async Task LoadGerber(string[] paths)
    {
        if (_gerberLoad != null || _closed) return;
        using var source = _gerberLoad = new();
        GerberBusy.Visibility = Visibility.Visible;
        GerberBusy.IsActive = true;
        GerberOpen.IsEnabled = GerberDemo.IsEnabled = false;
        try
        {
            var board = await Task.Run(() => GerberBoard.Open(paths, source.Token));
            if (_closed || source.IsCancellationRequested) return;
            _gerber = board;
            _gerberDrawing?.Cancel();
            GerberImage.Source = null;
            _gerberView = default;
            _gerberDrag = null;
            GerberXY.Text = "";
            _gerberA = _gerberB = _gerberHover = null;
            GerberMeasure.IsChecked = false;
            GerberFilename.Text = board.Name;
            ToolTipService.SetToolTip(GerberFilename, board.Name);
            GerberIssues.Text = string.Join(Environment.NewLine, board.Warnings);
            GerberWarnings.Content = $"提示 {board.Warnings.Length}";
            GerberWarnings.Visibility = ShowFlash(board.Warnings.Length > 0);
            GerberEmpty.Visibility = Visibility.Collapsed;
            GerberBody.Visibility = GerberActions.Visibility = Visibility.Visible;
            var side = !board.Layers.Any(l => l.Kind is GerberKind.TopCopper or GerberKind.TopMask or GerberKind.TopSilk)
                && board.Layers.Any(l => l.Kind is GerberKind.BottomCopper or GerberKind.BottomMask or GerberKind.BottomSilk)
                ? BoardSide.Back : BoardSide.Front;
            _gerberBeforeSolo = null;
            _gerberLayers = GerberStyle.Preset(board, side);
            BuildGerberList();
            GerberPreset(side);
            SizeGerber();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed) Notify("打开板图失败。" + ex.Message);
        }
        finally
        {
            _gerberLoad = null;
            if (!_closed)
            {
                GerberBusy.IsActive = false;
                GerberBusy.Visibility = Visibility.Collapsed;
                GerberOpen.IsEnabled = GerberDemo.IsEnabled = true;
            }
        }
    }

    private void BuildGerberList()
    {
        GerberList.Items.Clear();
        _gerberEyes.Clear();
        _gerberSwatches.Clear();
        var sequence = new Dictionary<GerberKind, int>();
        for (int i = 0; i < _gerberLayers.Length; i++)
        {
            var layer = _gerberLayers[i].Layer;
            int n = sequence[layer.Kind] = sequence.GetValueOrDefault(layer.Kind)+1;
            string title = layer.Kind == GerberKind.Other ? Path.GetFileName(layer.FileName) : layer.Title;
            if (layer.Kind != GerberKind.Other && _gerberLayers.Count(v => v.Layer.Kind == layer.Kind && v.Layer.Code == layer.Code) > 1)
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
        if (_gerber == null) return;
        GerberSolo.IsChecked = false;
        _gerberBeforeSolo = null;
        var previous = _gerberView;
        _gerberLayers = GerberStyle.Preset(_gerber, side);
        _gerberView = _gerberView with { Back = side == BoardSide.Back };
        GerberFront.IsChecked = side == BoardSide.Front;
        GerberBack.IsChecked = side == BoardSide.Back;
        GerberStack.IsChecked = side == BoardSide.Stack;
        int index = Array.FindIndex(_gerberLayers, s => s.Visible && s.Layer.Kind is GerberKind.TopCopper or GerberKind.BottomCopper);
        GerberList.SelectedIndex = index >= 0 ? index : Array.FindIndex(_gerberLayers, v => v.Visible);
        RefreshGerberLayers();
        if (previous.Scale <= 0) FitGerber();
        else
        {
            // A flipped or stacked view should keep the same feature under the centre.
            var center = new PcbPoint(GerberSurface.ActualWidth/2 + 16, GerberSurface.ActualHeight/2 + 14);
            _gerberView = _gerberView with { Origin = center, Center = previous.Board(center) };
            RenderGerber();
        }
    }

    private void GerberToggle(object sender, RoutedEventArgs args)
    {
        int i = (int)((Button)sender).Tag;
        if (_gerberBeforeSolo != null)
        {
            if (GerberList.SelectedIndex == i) RestoreGerberLayers();
            else GerberList.SelectedIndex = i;
            return;
        }
        var item = _gerberLayers[i];
        _gerberLayers[i] = item with { Visible = !item.Visible };
        GerberList.SelectedIndex = i;
        RefreshGerberLayers();
        RenderGerber();
    }

    private void GerberVisibility(object sender, RoutedEventArgs args)
    {
        string mode = (string)((MenuFlyoutItem)sender).Tag;
        if (_gerberBeforeSolo != null) RestoreGerberLayers(false);
        for (int i = 0; i < _gerberLayers.Length; i++)
            _gerberLayers[i] = _gerberLayers[i] with { Visible = mode == "all" };
        RefreshGerberLayers();
        RenderGerber();
    }

    private void RefreshGerberLayers()
    {
        UpdateGerberSwatches();
        for (int i = 0; i < _gerberEyes.Count; i++)
        {
            _gerberEyes[i].Glyph = _gerberLayers[i].Visible ? "\uE7B3" : "\uED1A";
            ((Grid)GerberList.Items[i]).Opacity = _gerberLayers[i].Visible ? 1 : .55;
        }
        GerberSelectionChanged();
        if (_gerber == null) return;
        var b = _gerber.Profile ?? _gerber.Bounds;
        string scope = _gerber.Profile.HasValue ? "板框" : "图形范围";
        GerberFooter.Text = $"已加载 {_gerberLayers.Length} 个图层  ·  可见 {_gerberLayers.Count(s => s.Visible)}   |   {scope} {b.Width:F2} × {b.Height:F2} mm   |   滚轮缩放，拖动平移，右键清除测量";
    }

    private void GerberSoloChanged(object sender, RoutedEventArgs args)
    {
        if (GerberSolo.IsChecked != true) { RestoreGerberLayers(); return; }
        if (GerberList.SelectedIndex < 0) GerberList.SelectedIndex = 0;
        _gerberBeforeSolo = _gerberLayers;
        ShowSoloGerber();
    }

    private void RestoreGerberLayers(bool redraw = true)
    {
        GerberSolo.IsChecked = false;
        if (_gerberBeforeSolo != null) _gerberLayers = _gerberBeforeSolo;
        _gerberBeforeSolo = null;
        if (!redraw) return;
        RefreshGerberLayers();
        RenderGerber();
    }

    private void ShowSoloGerber()
    {
        _gerberLayers = _gerberLayers.Select((item,i) => item with { Visible = i == GerberList.SelectedIndex, Opacity = 1 }).ToArray();
        RefreshGerberLayers();
        RenderGerber();
    }

    private void GerberSelection(object sender, SelectionChangedEventArgs args)
    {
        if (_gerberBeforeSolo != null && GerberList.SelectedIndex >= 0) ShowSoloGerber();
        else GerberSelectionChanged();
    }

    private void GerberSelectionChanged()
    {
        int i = GerberList.SelectedIndex;
        if ((uint)i >= _gerberLayers.Length) return;
        _gerberSelecting = true;
        var layer = _gerberLayers[i].Layer;
        GerberLayerFile.Text = Path.GetFileName(layer.FileName);
        ToolTipService.SetToolTip(GerberLayerFile, layer.FileName);
        GerberLayerInfo.Text = $"{layer.Title}   ·   {layer.Marks.Count:N0} 个图元";
        GerberAlpha.Value = Math.Round(_gerberLayers[i].Opacity*100);
        GerberAlphaLabel.Text = $"{GerberAlpha.Value:0}%";
        _gerberSelecting = false;
    }

    private void GerberAlphaChange(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_gerberSelecting || _gerber == null || GerberList.SelectedIndex < 0) return;
        int i = GerberList.SelectedIndex;
        _gerberLayers[i] = _gerberLayers[i] with { Opacity = args.NewValue/100 };
        GerberAlphaLabel.Text = $"{args.NewValue:0}%";
        UpdateGerberSwatches();
        RenderGerber();
    }

    private void GerberSide(object sender, RoutedEventArgs args) => GerberPreset((BoardSide)int.Parse((string)((ToggleButton)sender).Tag));
    private void GerberFlip(object sender, RoutedEventArgs args) => GerberPreset(_gerberView.Back ? BoardSide.Front : BoardSide.Back);
    private void GerberRotate(object sender, RoutedEventArgs args)
    {
        _gerberView = _gerberView with { Turns = (_gerberView.Turns+1)%4 };
        FitGerber();
    }
    private void GerberFit(object sender, RoutedEventArgs args) => FitGerber();
    private void GerberResize(object sender, SizeChangedEventArgs args) => SizeGerber();
    private void SizeGerber()
    {
        double width = GerberLayout.ActualWidth;
        GerberInspector.Width = Math.Clamp(width*.246, 196, 294);
        GerberLayerDetail.Visibility = ShowFlash(GerberLayout.ActualHeight >= 650);
        GerberTitle.Visibility = ShowFlash(!_floating.ContainsKey(GerberLayout) && (width >= 870 || _gerber == null));
        GerberFitLabel.Visibility = GerberRotateLabel.Visibility = ShowFlash(width >= 680);
    }

    private void GerberSurfaceResize(object sender, SizeChangedEventArgs args)
    {
        GerberOverlay.Clip = new RectangleGeometry { Rect = new(0,0,args.NewSize.Width,args.NewSize.Height) };
        GerberSurface.Clip = new RectangleGeometry { Rect = new(0,0,args.NewSize.Width,args.NewSize.Height) };
        FitGerber();
    }

    private void FitGerber()
    {
        if (_gerber == null || GerberSurface.ActualWidth < 60 || GerberSurface.ActualHeight < 60) return;
        _gerberView = GerberView.Fit(GerberStyle.VisibleBounds(_gerber, _gerberLayers), GerberSurface.ActualWidth, GerberSurface.ActualHeight,
            _gerberView.Turns, _gerberView.Back);
        _gerberFitScale = _gerberView.Scale;
        RenderGerber();
    }

    private GerberView _gerberFrame;

    private async void RenderGerber()
    {
        double w = GerberSurface.ActualWidth, h = GerberSurface.ActualHeight;
        if (_closed || _gerber == null || w < 60 || h < 60 || _gerberView.Scale <= 0) return;
        GerberZoom.Content = $"{_gerberView.Scale / _gerberFitScale:P0}";
        DrawGerberMeasurement();
        if (GerberImage.Source != null && _gerberFrame.Scale > 0 && _gerberFrame.Turns == _gerberView.Turns && _gerberFrame.Back == _gerberView.Back)
        {
            // Preview pan/zoom immediately while the worker rasterizes at the new resolution.
            var origin = _gerberView.Screen(_gerberFrame.Board(default));
            double scale = _gerberView.Scale / _gerberFrame.Scale;
            GerberImage.RenderTransform = new CompositeTransform { TranslateX = origin.X, TranslateY = origin.Y, ScaleX = scale, ScaleY = scale };
        }
        double dpi = Math.Min(GerberSurface.XamlRoot?.RasterizationScale ?? 1, Math.Sqrt(12_000_000/(w*h)));
        var render = new GerberRender([.._gerberLayers], _gerberView, (int)Math.Ceiling(w*dpi), (int)Math.Ceiling(h*dpi), dpi, GerberLight);
        _gerberDrawing?.Cancel();
        using var source = _gerberDrawing = new();
        try
        {
            await Task.Delay(12,source.Token);
            var bytes = await Task.Run(() => render.Pixels(source.Token),source.Token);
            if (_closed || source.IsCancellationRequested) return;
            if (GerberImage.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != render.Width || bitmap.PixelHeight != render.Height)
                GerberImage.Source = bitmap = new WriteableBitmap(render.Width,render.Height);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(bytes);
            _gerberFrame = render.View;
            GerberImage.RenderTransform = null;
            bitmap.Invalidate();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed && !source.IsCancellationRequested) Notify("绘制板图失败。" + ex.Message); }
        finally { if (_gerberDrawing == source) _gerberDrawing = null; }
    }

    private async void GerberExport(object sender, RoutedEventArgs args)
    {
        if (_gerber == null) return;
        try
        {
            string ext = (string)((MenuFlyoutItem)sender).Tag;
            string name = Path.GetFileNameWithoutExtension(_gerber.Name);
            var b = GerberStyle.VisibleBounds(_gerber, _gerberLayers);
            double width = Math.Max(.01,b.Width), height = Math.Max(.01,b.Height);
            if (_gerberView.Turns%2 != 0) (width,height) = (height,width);
            double scale = 3000/Math.Max(width,height);
            int w = (int)Math.Ceiling(width*scale)+72, h = (int)Math.Ceiling(height*scale)+72;
            var view = _gerberView with { Center = b.Center, Origin = new(w/2d,h/2d), Scale = scale };
            var render = new GerberRender([.._gerberLayers],view,w,h,1,GerberLight);
            if (await PickSave(name, ext, "可见图层 " + ext[1..].ToUpperInvariant()) is not string path || _closed) return;
            await Task.Run(() => render.Export(path,ext == ".svg"));
            if (!_closed) Notify("已导出 " + path);
        }
        catch (Exception ex) { if (!_closed) Notify("导出板图失败。" + ex.Message); }
    }
}
