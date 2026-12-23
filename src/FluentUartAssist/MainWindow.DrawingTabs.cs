using FluentUartAssist.Core;
using FluentUartAssist.Drawings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    // Tabs own their document and its interactive state. Only the active tab keeps a
    // bitmap and WinUI controls. Nothing from this collection is persisted on exit.
    private sealed class DrawingTab(AltiumDrawing? document, GerberBoard? board)
    {
        public AltiumDrawing? Document { get; } = document;
        public GerberBoard? Board { get; } = board;
        public GerberView View;
        public double FitScale;
        public BoardSide Side;
        public GerberStyle[] Layers = [];
        public GerberStyle[]? BeforeSolo;
        public int LayerIndex = -1;
        public bool Measure, Snap = true;
        public PcbPoint? A, B;
        public HashSet<int> Visible = [];
        public DrawingItem? Selected;
        public DrawingLink? Link;
        public DrawingNet? Net => Link?.Net;
        public string Query = "";
        public PourMode Pour;
        public OutlineSource Outline;
        public bool Solid = document is { IsBoard: true, AutomaticOutline.Closed: true, IsPanel: false };
        public SurfaceLayers Surface = SurfaceLayers.All;
        public bool Initialized;
        public PcbPoint? Viewport;
    }

    private DrawingTab _tab = new(null, null);
    private bool _bindingDrawing;

    private void DrawingTabAdd(TabView sender, object args) => GerberPick(sender, new());

    private TabViewItem AddDrawingTab(DrawingTab tab, string[] paths)
    {
        var name = paths.Length == 1 ? Path.GetFileName(paths[0]) : $"{Path.GetFileNameWithoutExtension(paths[0])} · {paths.Length} 个文件";
        var caption = name.Length > 24 ? name[..10] + "…" + name[^12..] : name;
        var item = new TabViewItem
        {
            Tag = tab, IsClosable = true,
            Header = new TextBlock { Text = caption, MaxWidth = 196, TextTrimming = TextTrimming.CharacterEllipsis },
            IconSource = new FontIconSource { Glyph = tab.Document?.IsBoard switch
                { true => "\uE950", false => "\uE8A5", _ => "\uE81E" } }
        };
        ToolTipService.SetToolTip(item, string.Join(Environment.NewLine, paths));
        AutomationProperties.SetName(item, name);
        if (tab.Document != null)
        {
            var links = DrawingTabs.TabItems.OfType<TabViewItem>().Select(t => (t.Tag as DrawingTab)?.Link).OfType<DrawingLink>();
            tab.Link = new DrawingLink(tab.Document, links);
        }
        DrawingTabs.TabItems.Add(item);
        return item;
    }

    private void RevealDrawingTab()
    {
        DrawingTabs.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed || DrawingTabs.SelectedItem is not TabViewItem item) return;
            DrawingTabs.UpdateLayout();
            item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    private void DrawingTabChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_bindingDrawing && !_closed && DrawingTabs.SelectedItem is TabViewItem { Tag: DrawingTab tab })
            ShowDrawingTab(tab);
    }

    private void DrawingTabClose(TabView sender, TabViewTabCloseRequestedEventArgs args) => CloseDrawingTab(args.Tab);

    private void CloseDrawingTab(TabViewItem item)
    {
        if (item.Tag is not DrawingTab removed || !DrawingTabs.TabItems.Contains(item)) return;
        bool active = _tab == removed;
        int index = DrawingTabs.TabItems.IndexOf(item);
        _bindingDrawing = true;
        try
        {
            DrawingTabs.TabItems.RemoveAt(index);
            if (active && DrawingTabs.TabItems.Count > 0)
                DrawingTabs.SelectedIndex = Math.Min(index, DrawingTabs.TabItems.Count - 1);
        }
        finally { _bindingDrawing = false; }
        removed.Link?.Close();
        if (active)
            ShowDrawingTab((DrawingTabs.SelectedItem as TabViewItem)?.Tag as DrawingTab ?? new(null, null));
        else if (removed.Link != null)
        {
            ShowNetInfo();
            SizeGerber();
        }
        item.Tag = null;
        if (removed.Document != null) _ = removed.Document.DisposeAsync();
    }

    private void UpdateDrawingSide(BoardSide side)
    {
        _tab.Side = side;
        GerberFront.IsChecked = side == BoardSide.Front;
        GerberBack.IsChecked = side == BoardSide.Back;
        GerberStack.IsChecked = side == BoardSide.Stack;
        UpdateBoardChip();
    }

    private void ShowDrawingTab(DrawingTab tab)
    {
        if (_tab == tab || _closed) return;
        _gerberDrawing?.Cancel();
        _tab.LayerIndex = GerberList.SelectedIndex;
        _tab.Measure = GerberMeasure.IsChecked == true;
        _tab.Snap = GerberSnap.IsChecked == true;
        _tab.Query = DrawingSearch.Text;
        _tab.Viewport = new(GerberSurface.ActualWidth, GerberSurface.ActualHeight);
        _bindingDrawing = true;
        try
        {
            _tab = tab;
            _gerberDrag = null;
            _gerberHover = null;
            GerberSurface.ReleasePointerCaptures();
            GerberImage.Source = null;
            GerberRulers.Visibility = Visibility.Collapsed;
            HorizontalRuler.Source = VerticalRuler.Source = null;
            GerberMirrorButton.IsChecked = tab.View.Mirror;
            BoardPaletteButton.IsEnabled = _gerber != null;
            GerberOverlay.Children.Clear();
            GerberXY.Text = "";
            ShowNetInfo();
            GerberList.Items.Clear();
            _gerberEyes.Clear();
            _gerberSwatches.Clear();
            DrawingResults.ItemsSource = null;
            DrawingLayers.Children.Clear();
            GerberMeasure.IsChecked = tab.Measure;
            GerberSnap.IsChecked = tab.Snap;
            GerberSolo.IsChecked = tab.BeforeSolo != null;
            bool empty = _drawing == null && _gerber == null;
            GerberEmpty.Visibility = ShowFlash(empty);
            DrawingTabBar.Visibility = GerberBody.Visibility = GerberActions.Visibility = ShowFlash(!empty);
            GerberSides.Visibility = GerberFlipButton.Visibility = ShowFlash(_drawing?.IsBoard != false);
            GerberInspector.Visibility = GerberMeasure.Visibility = GerberSnap.Visibility = GerberExportButton.Visibility = ShowFlash(_gerber != null);
            DrawingInspector.Visibility = ShowFlash(_drawing != null);
            DrawingPourButton.Visibility = Visibility.Collapsed;
            var warnings = _drawing?.Warnings ?? _gerber?.Warnings ?? [];
            GerberIssues.Text = string.Join(Environment.NewLine, warnings);
            GerberWarnings.Content = $"提示 {warnings.Length}";
            GerberWarnings.Visibility = ShowFlash(warnings.Length > 0);
            SizeGerber();
            if (empty)
            {
                GerberFooter.Text = "Altium SchDoc / PcbDoc   ·   Gerber RS-274X / X2   ·   Excellon   ·   ZIP";
                return;
            }
            UpdateDrawingSide(tab.Side);
            if (_drawing != null) SetupDrawing(_drawing);
            else if (_gerber is { } board)
            {
                if (!tab.Initialized)
                {
                    var side = !board.Layers.Any(l => l.Kind is GerberKind.TopCopper or GerberKind.TopMask or GerberKind.TopSilk)
                        && board.Layers.Any(l => l.Kind is GerberKind.BottomCopper or GerberKind.BottomMask or GerberKind.BottomSilk)
                        ? BoardSide.Back : BoardSide.Front;
                    tab.Layers = GerberStyle.Preset(board, side);
                    BuildGerberList();
                    GerberPreset(side);
                }
                else
                {
                    BuildGerberList();
                    GerberList.SelectedIndex = tab.LayerIndex;
                    RefreshGerberLayers();
                }
            }
            tab.Initialized = true;
            RevealDrawingTab();
        }
        finally { _bindingDrawing = false; }

        if (tab.FitScale <= 0) FitGerber();
        else
        {
            if (tab.Viewport is { } previous)
            {
                var size = new PcbPoint(GerberSurface.ActualWidth, GerberSurface.ActualHeight);
                tab.View = tab.View with { Origin = tab.View.Origin + (size - previous) * .5 };
            }
            RenderGerber();
        }
    }
}
