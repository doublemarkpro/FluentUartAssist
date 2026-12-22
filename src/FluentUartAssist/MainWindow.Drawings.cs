using FluentUartAssist.Core;
using FluentUartAssist.Drawings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private AltiumDrawing? _drawing;
    private DrawingItem? _drawingSelected;
    private HashSet<int> _drawingVisible = [];
    private PourMode _drawingPour;
    private OutlineSource _drawingOutline;

    private void SetupOutlines(AltiumDrawing drawing)
    {
        _drawingOutline = OutlineSource.Auto;
        DrawingOutlineChoice.Items.Clear();
        if (!drawing.IsBoard) return;
        DrawingOutlineChoice.Items.Add(new ComboBoxItem
        {
            Content = "自动 · " + (drawing.AutomaticOutline?.Title ?? "未识别"),
            Tag = OutlineSource.Auto
        });
        foreach (var outline in drawing.Outlines)
            DrawingOutlineChoice.Items.Add(new ComboBoxItem
            {
                Content = outline.Title + (outline.Closed ? "" : " · 原线"),
                Tag = outline.Source
            });
        DrawingOutlineChoice.SelectedIndex = 0;
        DrawingOutlineChoice.IsEnabled = drawing.Outlines.Length > 0;
    }

    private void DrawingOutlineChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_drawing is not { IsBoard: true } drawing ||
            DrawingOutlineChoice.SelectedItem is not ComboBoxItem { Tag: OutlineSource source }) return;
        _drawingOutline = source;
        var outline = drawing.Outline(source);
        var label = outline switch
        {
            { Closed: true } => $"板框 · {outline.Title}  {outline.Bounds.Width:F2} × {outline.Bounds.Height:F2} mm",
            { Closed: false } => $"{outline.Title} · 显示原线，未合成板框",
            _ => "未识别闭合板框"
        };
        GerberFooter.Text = $"{label}   |   {drawing.Summary}   |   滚轮缩放，拖动平移，右键清除定位";
        FitGerber();
    }

    private void DrawingPourChanged(object sender, RoutedEventArgs args)
    {
        var option = (MenuFlyoutItem)sender;
        _drawingPour = Enum.Parse<PourMode>((string)option.Tag);
        DrawingPourButton.Content = option.Text;
        RenderGerber();
    }

    private void SetupDrawing(AltiumDrawing drawing)
    {
        _drawingPour = PourMode.Dimmed;
        DrawingPourButton.Content = "淡化铺铜";
        GerberFooter.Text = drawing.Summary + "   |   滚轮缩放，拖动平移，右键清除定位";
        DrawingLayerCard.Visibility = ShowFlash(drawing.IsBoard);
        SetupOutlines(drawing);
        DrawingSearchTitle.Text = drawing.IsBoard ? "元件定位" : "图纸定位";
        DrawingSearch.PlaceholderText = drawing.IsBoard ? "位号、封装或型号" : "位号、型号或网络标签";
        DrawingSearch.Text = "";
        FilterDrawing();
        DrawingLayers.Children.Clear();
        foreach (var layer in drawing.Layers)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(new Border
            {
                Width = 13, Height = 13, CornerRadius = new(3),
                Background = new SolidColorBrush(ColorOf(DrawingRender.Swatch(layer.Color))),
                BorderThickness = new(.6), BorderBrush = new SolidColorBrush(ColorOf(0x737373, 120))
            });
            row.Children.Add(new TextBlock { Text = layer.Title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var check = new CheckBox { Tag = layer.Id, Content = row, MinWidth = 0, MinHeight = 32 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, layer.Title);
            check.Click += DrawingLayerChanged;
            DrawingLayers.Children.Add(check);
        }
        if (drawing.IsBoard)
        {
            var side = !drawing.Layers.Any(l => l.Id == 1) && drawing.Layers.Any(l => l.Id == 32)
                ? BoardSide.Back : BoardSide.Front;
            DrawingPreset(side);
        }
        FitGerber();
    }

    private GerberView FitDrawing(PcbBounds b, double w, double h)
    {
        double x = b.Width, y = b.Height;
        if ((_gerberView.Turns & 1) != 0) (x,y) = (y,x);
        return new(b.Center, new(w/2, h/2), .94 * Math.Min(w/x, h/y), _gerberView.Turns, _gerberView.Back);
    }

    private void DrawingPreset(BoardSide side)
    {
        if (_drawing is not { IsBoard: true } drawing) return;
        _drawingVisible = drawing.Preset(side);
        if (_drawingVisible.Count == 0 && drawing.Layers.Length > 0 && drawing.Outline(_drawingOutline) == null)
            _drawingVisible.Add(drawing.Layers[0].Id);
        foreach (CheckBox box in DrawingLayers.Children) box.IsChecked = _drawingVisible.Contains((int)box.Tag);
        DrawingLayerCount.Text = $"{_drawingVisible.Count} / {drawing.Layers.Length}";
        GerberFront.IsChecked = side == BoardSide.Front;
        GerberBack.IsChecked = side == BoardSide.Back;
        GerberStack.IsChecked = side == BoardSide.Stack;
        if (_gerberView.Scale <= 0)
        {
            _gerberView = _gerberView with { Back = side == BoardSide.Back };
            return;
        }
        var center = new PcbPoint(GerberSurface.ActualWidth/2, GerberSurface.ActualHeight/2);
        _gerberView = _gerberView with { Center = _gerberView.Board(center), Origin = center, Back = side == BoardSide.Back };
        RenderGerber();
    }

    private void DrawingLayerChanged(object sender, RoutedEventArgs args)
    {
        if (_drawing == null) return;
        var box = (CheckBox)sender;
        if (box.IsChecked == true) _drawingVisible.Add((int)box.Tag);
        else _drawingVisible.Remove((int)box.Tag);
        DrawingLayerCount.Text = $"{_drawingVisible.Count} / {_drawing.Layers.Length}";
        RenderGerber();
    }

    private void DrawingSearchChanged(object sender, TextChangedEventArgs args) => FilterDrawing();

    private void FilterDrawing()
    {
        if (_drawing == null) return;
        var query = DrawingSearch.Text.Trim();
        var results = query.Length == 0 ? _drawing.Items : _drawing.Items
            .Where(i => i.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || i.Detail.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.Title.Equals(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        DrawingResults.ItemsSource = results;
        DrawingCount.Text = $"{results.Length:N0}";
        DrawingNoMatches.Text = _drawing.Items.Length == 0 ? "没有可定位的对象" : "没有匹配的对象";
        DrawingNoMatches.Visibility = ShowFlash(results.Length == 0);
        ClearDrawingLocation();
    }

    private void ClearDrawingLocation()
    {
        DrawingHint.Text = "点击列表或按回车放大定位";
        DrawingResults.SelectedIndex = -1;
        if (_drawingSelected == null) return;
        _drawingSelected = null;
        RenderGerber();
    }

    private void DrawingSearchKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || DrawingResults.Items.Count == 0) return;
        DrawingResults.SelectedIndex = 0;
        LocateDrawingItem((DrawingItem)DrawingResults.Items[0]);
        args.Handled = true;
    }

    private void DrawingLocate(object sender, ItemClickEventArgs args) => LocateDrawingItem((DrawingItem)args.ClickedItem);

    private void LocateDrawingItem(DrawingItem item)
    {
        if (_drawing == null || _gerberFitScale <= 0) return;
        if (_drawing.IsBoard && item.Layer is 1 or 32 && !_drawingVisible.Contains(item.Layer))
            DrawingPreset(item.Layer == 32 ? BoardSide.Back : BoardSide.Front);
        _drawingSelected = item;
        DrawingHint.Text = $"{item.Title}   {item.Detail}\nX {item.Point.X:F2}   Y {item.Point.Y:F2} mm";
        _gerberView = _gerberView with
        {
            Center = item.Point, Origin = new(GerberSurface.ActualWidth/2, GerberSurface.ActualHeight/2),
            Scale = Math.Max(_gerberView.Scale, _gerberFitScale * 4)
        };
        RenderGerber();
    }

    private async void DrawingExport(object sender, RoutedEventArgs args)
    {
        if (_drawing is not { } drawing) return;
        try
        {
            var name = Path.GetFileNameWithoutExtension(drawing.Name);
            var bounds = drawing.FrameBounds(_drawingOutline);
            double w = bounds.Width, h = bounds.Height;
            if ((_gerberView.Turns & 1) != 0) (w,h) = (h,w);
            double scale = 3000 / Math.Max(w,h);
            int width = (int)Math.Ceiling(w*scale)+72, height = (int)Math.Ceiling(h*scale)+72;
            var view = _gerberView with { Center = bounds.Center, Origin = new(width/2d,height/2d), Scale = scale };
            var render = new DrawingRender(drawing, view, width, height, 1, GerberLight, [.._drawingVisible],
                Pour: _drawingPour, Outline: _drawingOutline);
            if (await PickSave(name, ".png", "硬件图纸 PNG") is not string path || _closed || _drawing != drawing) return;
            await Task.Run(() => render.Export(path));
            if (!_closed) Notify("已导出 " + path);
        }
        catch (Exception ex) { if (!_closed) Notify("导出图纸失败。" + ex.Message); }
    }
}
