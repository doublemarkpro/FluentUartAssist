using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private PcbColors? _boardPreview;
    private PcbColors BoardColors => _boardPreview ?? _appearance.Board.ForDisplay();

    private void UpdateBoardChip()
    {
        BoardPaletteChip.Background = new SolidColorBrush(ColorOf(BoardColors.Mask(_tab.Side == BoardSide.Back)));
        ToolTipService.SetToolTip(BoardPaletteButton, _gerber != null || ActiveSurface != null
            ? "自定义 PCB 实体与 Gerber 配色" : "请先打开实体预览");
    }

    private void RefreshBoardColors()
    {
        if (_closed || (_gerber == null && ActiveSurface == null)) return;
        UpdateBoardChip();
        if (_gerber != null) UpdateGerberSwatches();
        else BuildDrawingLayers(_drawing!);
        RenderGerber();
    }

    private sealed record BoardInk(string Name, Func<PcbColors,uint> Read, Func<PcbColors,uint,PcbColors> Set, bool Back = false);

    private void ChooseBoardColors(object sender, RoutedEventArgs args)
    {
        // Edit an immutable draft. Clicking away also cancels, including in a floating window.
        var draft = _appearance.Board.ForDisplay();
        var link = new CheckBox { Content = "同步正背面的阻焊与铜箔颜色", IsChecked = draft.LinkSides };
        List<BoardInk> inks =
        [
            new("正面阻焊", p => p.TopMask, (p,c) => p with { TopMask = c }),
            new("背面阻焊", p => p.BottomMask, (p,c) => p with { BottomMask = c }, true),
            new("顶层铜箔", p => p.TopCopper, (p,c) => p with { TopCopper = c }),
            new("底层铜箔", p => p.BottomCopper, (p,c) => p with { BottomCopper = c }, true),
            new("丝印", p => p.Silk, (p,c) => p with { Silk = c }),
            new("钻孔", p => p.Holes, (p,c) => p with { Holes = c }),
            new("基板", p => p.Base, (p,c) => p with { Base = c })
        ];
        if (_drawing != null) inks.Insert(2, new("焊盘与过孔", p => p.Pads, (p,c) => p with { Pads = c }));
        var target = new ComboBox { ItemsSource = inks.Select(i => i.Name).ToList(),
            SelectedIndex = _tab.Side == BoardSide.Back ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(target, "配色对象");
        var picker = new ColorPicker { IsAlphaEnabled = false, IsHexInputVisible = true, IsMoreButtonVisible = false,
            Color = ColorOf(inks[target.SelectedIndex].Read(draft)) };
        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (name, rgb) in new (string, uint)[]
        {
            ("绿色", 0x086245), ("蓝色", 0x195b92), ("红色", 0xb42232), ("紫色", 0x663399),
            ("黑色", 0x131822), ("白色", 0xf7fbf4), ("黄色", 0xe6a500), ("金色", 0xffcf5a)
        })
        {
            var swatch = new Button
            {
                Width = 28, Height = 28, Padding = new(2), MinWidth = 0,
                Content = new Border { Width = 21, Height = 21, CornerRadius = new(3),
                    Background = new SolidColorBrush(ColorOf(rgb)), BorderThickness = new(.5),
                    BorderBrush = new SolidColorBrush(ColorOf(0x707070,140)) }
            };
            ToolTipService.SetToolTip(swatch, $"{name}  #{rgb:X6}");
            AutomationProperties.SetName(swatch, name);
            swatch.Click += (_, _) => picker.Color = ColorOf(rgb);
            presets.Children.Add(swatch);
        }

        var reset = new Button { Content = "恢复默认" };
        var cancel = new Button { Content = "取消" };
        var apply = new Button { Content = "应用", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { reset, cancel, apply } };
        var choices = new ScrollViewer { MaxHeight = Math.Max(130, GerberLayout.ActualHeight - 327),
            HorizontalScrollMode = ScrollMode.Disabled, Content = picker };
        var content = new StackPanel { Spacing = 10, Width = 300, Children =
        {
            new TextBlock { Text = "板图配色", FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            target, link, presets, choices, actions
        }};
        var flyout = new Flyout { Content = content, Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        bool syncing = false;
        void SyncPicker()
        {
            if (target.SelectedIndex < 0) return;
            syncing = true;
            picker.Color = ColorOf(inks[target.SelectedIndex].Read(draft));
            syncing = false;
        }
        void Preview()
        {
            _boardPreview = draft;
            UpdateBoardChip();
            if (_gerber != null) UpdateGerberSwatches();
            RenderGerber();
        }
        target.SelectionChanged += (_, _) => SyncPicker();
        link.Click += (_, _) =>
        {
            draft = link.IsChecked == true ? draft.LinkFrom(inks[target.SelectedIndex].Back)
                : draft with { LinkSides = false };
            SyncPicker();
            Preview();
        };
        picker.ColorChanged += (_, e) =>
        {
            if (syncing || target.SelectedIndex < 0) return;
            var c = e.NewColor;
            var ink = inks[target.SelectedIndex];
            draft = ink.Set(draft, (uint)(c.R << 16 | c.G << 8 | c.B));
            if (draft.LinkSides == true) draft = draft.LinkFrom(ink.Back);
            Preview();
        };
        reset.Click += (_, _) =>
        {
            draft = PcbColors.Default.ForDisplay();
            link.IsChecked = draft.LinkSides;
            SyncPicker();
            Preview();
        };
        cancel.Click += (_, _) => flyout.Hide();
        apply.Click += (_, _) =>
        {
            SaveAppearance(_appearance with { Board = draft });
            flyout.Hide();
        };
        flyout.Closed += (_, _) =>
        {
            bool revert = BoardColors != _appearance.Board.ForDisplay();
            _boardPreview = null;
            if (revert) RefreshBoardColors();
        };
        flyout.ShowAt(BoardPaletteButton);
    }
}
