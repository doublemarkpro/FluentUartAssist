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
    private AltiumDrawing? _drawing => _tab.Document;
    private bool CanShowSurface => _drawing is { IsBoard: true, IsPanel: false } drawing &&
        drawing.Outline(_tab.Outline) is { Closed: true };
    private SurfaceLayers? ActiveSurface => CanShowSurface && _tab.Solid && _tab.Side != BoardSide.Stack
        ? _tab.Surface : null;

    private void SetupOutlines(AltiumDrawing drawing)
    {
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
        DrawingOutlineChoice.SelectedItem = DrawingOutlineChoice.Items.Cast<ComboBoxItem>()
            .First(item => (OutlineSource)item.Tag == _tab.Outline);
        DrawingOutlineChoice.IsEnabled = drawing.Outlines.Length > 0;
    }

    private void DrawingOutlineChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_bindingDrawing || _drawing is not { IsBoard: true } drawing ||
            DrawingOutlineChoice.SelectedItem is not ComboBoxItem { Tag: OutlineSource source }) return;
        _tab.Outline = source;
        UpdateDrawingInfo(drawing);
        BuildDrawingLayers(drawing);
        FitGerber();
    }

    private void UpdateDrawingInfo(AltiumDrawing drawing)
    {
        var outline = drawing.Outline(_tab.Outline);
        var label = outline switch
        {
            { Closed: true } => $"板框 · {outline.Title}  {outline.Bounds.Width:F2} × {outline.Bounds.Height:F2} mm",
            { Closed: false } => $"{outline.Title} · 显示原线，未合成板框",
            _ => "未识别闭合板框"
        };
        GerberFooter.Text = $"Ctrl + 左键点焊盘、过孔、走线或铺铜高亮网络，右键清除   |   {label}   |   {drawing.Summary}";
    }

    private void SetNet(DrawingNet? net)
    {
        if (_tab.Link is not { } link || (link.Net == net && link.Unmatched == null)) return;
        link.Select(net);
        ShowNetInfo();
        RenderGerber();
    }

    private void DrawingLinkClick(object sender, RoutedEventArgs args)
    {
        if (_tab.Link is not { Available: true } link) return;
        link.SetEnabled(DrawingLinkButton.IsChecked == true);
        ShowNetInfo();
    }

    private void ShowNetInfo()
    {
        var link = _tab.Link;
        DrawingLinkButton.Visibility = ShowFlash(link?.Available == true);
        DrawingLinkButton.IsChecked = link?.Enabled == true;
        if (link is { Available: true })
        {
            string action = link.Enabled ? "已同步网络高亮，点击后独立选网" : "点击后以当前图纸的选网为准，恢复同步";
            ToolTipService.SetToolTip(DrawingLinkButton, action + "\n" + string.Join("\n", link.Peers));
        }
        DrawingNetBar.Visibility = ShowFlash(_tab.Net != null || link?.Unmatched != null);
        if (link?.Unmatched is { } missing)
        {
            DrawingNearKey.Visibility = DrawingFarKey.Visibility = Visibility.Collapsed;
            DrawingNetName.Text = $"本页未匹配到网络   ·   {missing}";
            ToolTipService.SetToolTip(DrawingNetBar, DrawingNetName.Text + "\n右键单击清除联动选择。");
            return;
        }
        if (_tab.Net is not { } net) return;
        bool pcb = _drawing?.IsBoard == true;
        DrawingNearKey.Visibility = DrawingFarKey.Visibility = ShowFlash(pcb);
        DrawingNetName.Text = pcb ? $"{net.Name}   ·   {net.PadCount} 焊盘   ·   {net.ViaCount} 过孔"
            : $"{net.Name}   ·   {net.WireCount} 条导线   ·   {net.PinCount} 个引脚";
        ToolTipService.SetToolTip(DrawingNetBar, DrawingNetName.Text + "\n" +
            (pcb ? "黄色为当前面，青色为其他层。" : "") + "右键单击取消高亮。");
    }

    private void DrawingSolidChanged(object sender, RoutedEventArgs args)
    {
        if (_drawing == null || !CanShowSurface) return;
        _tab.Solid = DrawingSolid.IsChecked == true;
        if (_tab.Solid && _tab.Side == BoardSide.Stack) DrawingPreset(BoardSide.Front);
        else
        {
            BuildDrawingLayers(_drawing);
            RenderGerber();
        }
    }

    private void DrawingPourChanged(object sender, RoutedEventArgs args)
    {
        var option = (MenuFlyoutItem)sender;
        _tab.Pour = Enum.Parse<PourMode>((string)option.Tag);
        DrawingPourButton.Content = option.Text;
        RenderGerber();
    }

    private void SetupDrawing(AltiumDrawing drawing)
    {
        DrawingPourButton.Content = _tab.Pour switch
        {
            PourMode.Hidden => "隐藏铺铜", PourMode.Full => "原色铺铜", _ => "淡化铺铜"
        };
        GerberFooter.Text = "Alt + 左键点导线、引脚或网络名高亮网络，右键清除   |   " + drawing.Summary;
        DrawingLayerCard.Visibility = ShowFlash(drawing.IsBoard);
        SetupOutlines(drawing);
        DrawingSearchTitle.Text = drawing.IsBoard ? "元件定位" : "图纸定位";
        DrawingSearch.PlaceholderText = drawing.IsBoard ? "位号、封装或型号" : "位号、型号、网络或注释";
        DrawingSearch.Text = _tab.Query;
        FilterDrawing();
        if (_tab.Selected is { } item)
        {
            DrawingResults.SelectedItem = item;
            DrawingResults.ScrollIntoView(item);
            SetLocationHint(item);
        }
        if (!drawing.IsBoard) return;
        UpdateDrawingInfo(drawing);
        if (_tab.Initialized) BuildDrawingLayers(drawing);
        else
        {
            var side = !drawing.Layers.Any(l => l.Id == 1) && drawing.Layers.Any(l => l.Id == 32)
                ? BoardSide.Back : BoardSide.Front;
            DrawingPreset(side);
        }
    }

    private void BuildDrawingLayers(AltiumDrawing drawing)
    {
        DrawingLayers.Children.Clear();
        DrawingSolid.IsEnabled = CanShowSurface;
        DrawingSolid.IsChecked = ActiveSurface != null;
        BoardPaletteButton.IsEnabled = ActiveSurface != null;
        UpdateBoardChip();
        ToolTipService.SetToolTip(DrawingSolid, CanShowSurface ? "切换实体预览与原始图层" : "实体预览需要单板和闭合板框");
        DrawingPourButton.Visibility = ShowFlash(drawing.HasPours && ActiveSurface == null);
        if (ActiveSurface is { } active)
        {
            bool back = _tab.Side == BoardSide.Back;
            void Row(SurfaceLayers flag, string title, uint color) => Add(flag, title, color, active.HasFlag(flag));
            Row(SurfaceLayers.Silk, "丝印", BoardColors.Silk);
            Row(SurfaceLayers.Mask, "阻焊", BoardColors.Mask(back));
            Row(SurfaceLayers.Pads, "焊盘与过孔", BoardColors.Pads);
            Row(SurfaceLayers.Copper, "铜箔走线", BoardColors.Copper(back));
            if (drawing.HasPours) Row(SurfaceLayers.Pours, "铺铜", BoardColors.Copper(back));
        }
        else
            foreach (var layer in drawing.Layers)
                Add(layer.Id, layer.Title, DrawingRender.Swatch(layer.Color), _tab.Visible.Contains(layer.Id));
        UpdateLayerCount();

        void Add(object tag, string title, uint color, bool visible)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(new Border
            {
                Width = 13, Height = 13, CornerRadius = new(3),
                Background = new SolidColorBrush(ColorOf(color)),
                BorderThickness = new(.6), BorderBrush = new SolidColorBrush(ColorOf(0x737373, 120))
            });
            row.Children.Add(new TextBlock { Text = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var check = new CheckBox { Tag = tag, IsChecked = visible, Content = row, MinWidth = 0, MinHeight = 32 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, title);
            check.Click += DrawingLayerChanged;
            DrawingLayers.Children.Add(check);
        }
    }

    private void UpdateLayerCount() => DrawingLayerCount.Text =
        $"{DrawingLayers.Children.Cast<CheckBox>().Count(c => c.IsChecked == true)}/{DrawingLayers.Children.Count}";

    private GerberView FitDrawing(PcbBounds b, double w, double h)
    {
        double x = b.Width, y = b.Height;
        if ((_tab.View.Turns & 1) != 0) (x,y) = (y,x);
        return new(b.Center, new(w/2, h/2), .94 * Math.Min(w/x, h/y), _tab.View.Turns, _tab.View.Back);
    }

    private void DrawingPreset(BoardSide side)
    {
        if (_drawing is not { IsBoard: true } drawing) return;
        _tab.Visible = drawing.Preset(side);
        if (_tab.Visible.Count == 0 && drawing.Layers.Length > 0 && drawing.Outline(_tab.Outline) == null)
            _tab.Visible.Add(drawing.Layers[0].Id);
        UpdateDrawingSide(side);
        BuildDrawingLayers(drawing);
        if (_tab.View.Scale <= 0)
        {
            _tab.View = _tab.View with { Back = side == BoardSide.Back };
            return;
        }
        var center = new PcbPoint(GerberSurface.ActualWidth/2, GerberSurface.ActualHeight/2);
        _tab.View = _tab.View with { Center = _tab.View.Board(center), Origin = center, Back = side == BoardSide.Back };
        RenderGerber();
    }

    private void DrawingLayerChanged(object sender, RoutedEventArgs args)
    {
        if (_drawing == null) return;
        var box = (CheckBox)sender;
        if (box.Tag is SurfaceLayers layer)
            _tab.Surface = box.IsChecked == true ? _tab.Surface | layer : _tab.Surface & ~layer;
        else if (box.IsChecked == true) _tab.Visible.Add((int)box.Tag);
        else _tab.Visible.Remove((int)box.Tag);
        UpdateLayerCount();
        RenderGerber();
    }

    private void DrawingSearchChanged(TextBox sender, TextBoxTextChangingEventArgs args)
    {
        if (!_bindingDrawing) FilterDrawing();
    }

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
        if (!_bindingDrawing) ClearDrawingLocation();
        else DrawingHint.Text = "点击列表或按回车放大定位";
    }

    private void ClearDrawingLocation()
    {
        DrawingHint.Text = "点击列表或按回车放大定位";
        DrawingResults.SelectedIndex = -1;
        if (_tab.Selected == null) return;
        _tab.Selected = null;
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

    private void SetLocationHint(DrawingItem item) =>
        DrawingHint.Text = $"{item.Title}   {item.Detail}\nX {item.Point.X:F2}   Y {item.Point.Y:F2} mm";

    private void LocateDrawingItem(DrawingItem item)
    {
        if (_drawing == null || _tab.FitScale <= 0) return;
        if (_drawing.IsBoard && item.Layer is 1 or 32 && (ActiveSurface != null
            ? _tab.View.Back != (item.Layer == 32) : !_tab.Visible.Contains(item.Layer)))
            DrawingPreset(item.Layer == 32 ? BoardSide.Back : BoardSide.Front);
        _tab.Selected = item;
        SetLocationHint(item);
        _tab.View = _tab.View with
        {
            Center = item.Point, Origin = new(GerberSurface.ActualWidth/2, GerberSurface.ActualHeight/2),
            Scale = Math.Max(_tab.View.Scale, _tab.FitScale * 4)
        };
        RenderGerber();
    }
}
