using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, (FrameworkElement Row, ToggleButton Button)> _pageEntries = [];
    private string[] _defaultPages = [], _pageOrder = [];
    private bool _editingRail;

    private void InitializePageOrder(Preferences saved)
    {
        // Keep each activity indicator with its button when the page moves between sections.
        foreach (var row in RailPages.Children.Concat(RailFoot.Children).OfType<FrameworkElement>())
        {
            if (row == PageDivider) continue;
            var nav = row as ToggleButton ?? ((Grid)row).Children.OfType<ToggleButton>().Single();
            _pageEntries.Add(nav.Name, (row, nav));
        }
        _defaultPages = _pageEntries.Keys.ToArray();
        _pageOrder = saved.OrderedPages(_defaultPages);
        if (!_pageOrder.SequenceEqual(_defaultPages)) ArrangePages();
    }

    private void ArrangePages()
    {
        RailPages.Children.Clear();
        RailFoot.Children.Clear();
        // Show the original group boundary only while the two groups remain intact.
        int split = Array.IndexOf(_defaultPages, NavJoint.Name);
        bool grouped = _pageOrder.Take(split).ToHashSet().SetEquals(_defaultPages.Take(split));
        for (int i = 0; i < _pageOrder.Length; i++)
        {
            if (i == split && grouped) RailPages.Children.Add(PageDivider);
            var section = i < _pageOrder.Length - 2 ? RailPages : RailFoot;
            section.Children.Add(_pageEntries[_pageOrder[i]].Row);
        }
    }

    private void TogglePageOrder(object sender, RoutedEventArgs args)
    {
        if (_editingRail) { FinishRailEdit(true); return; }
        BuildPageEditor(_pageOrder);
        SetRailEditing(true);
    }

    private void CancelPageOrder(object sender, RoutedEventArgs args) => FinishRailEdit(false);

    private void ResetPageOrder(object sender, RoutedEventArgs args)
    {
        if (_reorder?.Scroll == PageEditScroll) EndReorder(false);
        BuildPageEditor(_defaultPages);
    }

    private void FinishRailEdit(bool confirm)
    {
        if (_reorder?.Scroll == PageEditScroll) EndReorder(false);
        if (confirm)
        {
            _pageOrder = PageEditRows.Children.Cast<Grid>().Select(row => (string)row.Tag).ToArray();
            ArrangePages();
            SavePreferences();
        }
        SetRailEditing(false);
        PageEditRows.Children.Clear();
        if (confirm)
        {
            var active = _pageEntries.Values.FirstOrDefault(p => p.Button.IsChecked == true);
            active.Row?.StartBringIntoView();
        }
    }

    private void SetRailEditing(bool editing)
    {
        _editingRail = editing;
        FindToolButton.Visibility = RailScroll.Visibility = RailFoot.Visibility = ShowFlash(!editing);
        CancelPages.Visibility = ResetPages.Visibility = PageEditScroll.Visibility = RailEditSurface.Visibility = ShowFlash(editing);
        SortGlyph.Visibility = ShowFlash(!editing);
        ConfirmGlyph.Visibility = ShowFlash(editing);
        string hint = editing ? "确认页面顺序" : "调整页面顺序";
        AutomationProperties.SetName(SortPages, hint);
        ToolTipService.SetToolTip(SortPages, hint);
        SizeRail();
    }

    private void BuildPageEditor(IEnumerable<string> order)
    {
        PageEditRows.Children.Clear();
        foreach (string key in order)
        {
            string title = _labels[_pageEntries[key].Button].Text;
            var row = new Grid
            {
                Tag = key, Height = 36, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                ColumnDefinitions = { new(), new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } }
            };
            var grip = (Border)((DataTemplate)Root.Resources["CommandGrip"]).LoadContent();
            var dots = grip.Child;
            grip.Child = null;
            grip.Width = double.NaN;
            grip.Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 6,
                Margin = new Thickness(5, 0, 0, 0),
                Children = { dots, new TextBlock { Text = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center } }
            };
            ToolTipService.SetToolTip(grip, "上下拖动调整位置");
            AutomationProperties.SetName(grip, "拖动排序 " + title);
            row.Children.Add(grip);
            AttachReorder(grip, row, PageEditRows, PageEditScroll, MovePageRow);
            for (int column = 1; column <= 2; column++)
            {
                int step = column == 1 ? -1 : 1;
                var button = new Button
                {
                    Style = (Style)Root.Resources["LogTool"], Width = 24, MinWidth = 24,
                    Content = new FontIcon { FontSize = 12, Glyph = step < 0 ? "\uE74A" : "\uE74B" }
                };
                string hint = (step < 0 ? "上移 " : "下移 ") + title;
                ToolTipService.SetToolTip(button, hint);
                AutomationProperties.SetName(button, hint);
                button.Click += (_, _) =>
                {
                    int from = PageEditRows.Children.IndexOf(row);
                    MovePageRow(from, from + step);
                };
                Grid.SetColumn(button, column);
                row.Children.Add(button);
            }
            PageEditRows.Children.Add(row);
        }
        UpdatePageArrows();
        PageEditScroll.ChangeView(null, 0, null, true);
    }

    private void MovePageRow(int from, int to)
    {
        var rows = PageEditRows.Children;
        if (_reorder != null || from == to || (uint)from >= rows.Count || (uint)to >= rows.Count) return;
        var row = (Grid)rows[from];
        rows.RemoveAt(from);
        rows.Insert(to, row);
        UpdatePageArrows();
        row.StartBringIntoView();
    }

    private void UpdatePageArrows()
    {
        var rows = PageEditRows.Children;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = (Grid)rows[i];
            ((Button)row.Children[1]).IsEnabled = i > 0;
            ((Button)row.Children[2]).IsEnabled = i < rows.Count - 1;
        }
    }
}
