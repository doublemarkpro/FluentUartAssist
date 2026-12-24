using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private static string AppearancePath => LocalFiles.PathFor("appearance.json");
    private AppearanceOptions _appearance = new();
    private bool _applyingAccent;

    private void DateStyleChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || DateStyle.SelectedIndex < 0) return;
        _style = _style with { FullDate = DateStyle.SelectedIndex == 0 };
        Reformat();
        SavePreferences();
    }

    private static Color ColorOf(uint rgb, byte alpha = 255) =>
        Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private void ApplyTrafficColors(bool dark)
    {
        uint rx = _appearance.Receive(dark), tx = _appearance.Transmit(dark);
        var accessibility = new AccessibilitySettings();
        var text = new UISettings().GetColorValue(UIColorType.Foreground);
        ReceiveChip.Background = new SolidColorBrush(ColorOf(rx));
        SendChip.Background = new SolidColorBrush(ColorOf(tx));
        RxMark.Foreground = accessibility.HighContrast ? new SolidColorBrush(text) : ReceiveChip.Background;
        TxMark.Foreground = accessibility.HighContrast ? new SolidColorBrush(text) : SendChip.Background;
        LogColorsTitle.Text = dark ? "日志颜色（深色）" : "日志颜色（浅色）";
        ReceiveValue.Text = $"RX  #{rx:X6}";
        SendValue.Text = $"TX  #{tx:X6}";
        AccentValue.Text = _appearance.Accent is uint rgb ? $"#{rgb:X6}" : "跟随系统";
    }

    private async void ChooseColor(object sender, RoutedEventArgs args)
    {
        bool accent = ReferenceEquals(sender, AccentChoice), receive = ReferenceEquals(sender, ReceiveChoice);
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var initial = accent ? AccentChip : receive ? ReceiveChip : SendChip;
        var picker = new ColorPicker
        {
            Color = ((SolidColorBrush)initial.Background).Color,
            IsAlphaEnabled = false, IsHexInputVisible = true, IsMoreButtonVisible = false
        };
        var scroll = new ScrollViewer { Content = picker, MaxHeight = Math.Max(180, Root.ActualHeight - 230) };
        var dialog = Dialog(accent ? "应用强调色" : receive ? "接收颜色 · RX" : "发送颜色 · TX", scroll, "应用");
        dialog.SecondaryButtonText = accent ? "跟随系统" : "恢复默认";
        var result = await dialog.ShowAsync();
        if (_closed || _exiting || result == ContentDialogResult.None) return;
        Color c = picker.Color;
        uint? value = result == ContentDialogResult.Primary ? (uint)(c.R << 16 | c.G << 8 | c.B) : null;
        var options = accent ? _appearance with { Accent = value } :
            (dark, receive) switch
            {
                (true, true) => _appearance with { ReceiveDark = value },
                (true, false) => _appearance with { SendDark = value },
                (false, true) => _appearance with { ReceiveLight = value },
                _ => _appearance with { SendLight = value }
            };
        SaveAppearance(options);
    }

    private void SaveAppearance(AppearanceOptions options)
    {
        if (_appearance == options) return;
        try { LocalFiles.Save(AppearancePath, options); }
        catch (Exception ex) { Notify("保存颜色失败。" + ex.Message); return; }
        foreach (var window in _windows.Members.Where(w => !w._closed && !w._exiting).ToArray())
        {
            bool refresh = window._appearance.Accent != options.Accent;
            bool board = window._appearance.Board != options.Board;
            window._appearance = options;
            if (refresh) window.InstallAccent();
            window.ApplyTheme();
            if (board) window.RefreshBoardColors();
        }
    }

    internal static void SetConnectionStyle(Button button, bool connected)
    {
        var style = (Style)Application.Current.Resources[connected ? "DefaultButtonStyle" : "AccentButtonStyle"];
        if (button.Style == style) return;
        // Only the disconnect state uses the default template keys. Leave high contrast to Windows.
        if (connected) SetActionColors(button, 0xC42B1C, 0xB3261A, 0x991F16);
        button.Style = style;
    }

    private static void SetActionColors(Button button, uint normal, uint hover, uint pressed)
    {
        if (!button.Resources.ThemeDictionaries.ContainsKey("Light"))
        {
            foreach (string theme in new[] { "Light", "Dark" })
            {
                var palette = new ResourceDictionary();
                var white = new SolidColorBrush(Microsoft.UI.Colors.White);
                foreach (var (state, color) in new[] { ("", normal), ("PointerOver", hover), ("Pressed", pressed) })
                {
                    var fill = new SolidColorBrush(ColorOf(color));
                    palette["ButtonBackground" + state] = fill;
                    palette["ButtonBorderBrush" + state] = fill;
                    palette["ButtonForeground" + state] = white;
                }
                button.Resources.ThemeDictionaries[theme] = palette;
            }
        }
    }

    // WinUI control templates look up their own brush aliases. Keep high contrast on system resources.
    private void ApplyPalette(ResourceDictionary resources)
    {
        uint rgb = _appearance.Accent ?? 0;
        var fill = new SolidColorBrush(ColorOf(rgb));
        var hover = new SolidColorBrush(ColorOf(rgb, 230));
        var down = new SolidColorBrush(ColorOf(rgb, 204));
        var onAccent = new SolidColorBrush(ColorOf(AppearanceOptions.OnAccent(rgb)));
        foreach (string theme in new[] { "Light", "Dark" })
        {
            if (!resources.ThemeDictionaries.ContainsKey(theme))
                resources.ThemeDictionaries[theme] = new ResourceDictionary();
            var dictionary = (ResourceDictionary)resources.ThemeDictionaries[theme];
            var text = new SolidColorBrush(ColorOf(AppearanceOptions.AccentText(rgb, theme == "Dark")));
            void Set(string key, SolidColorBrush brush)
            {
                if (_appearance.Accent == null) dictionary.Remove(key);
                else dictionary[key] = brush;
            }
            foreach (var key in new[] { "AccentFillColorDefaultBrush", "AccentAAFillColorDefaultBrush",
                "SelectorBarItemPillFill", "ListViewItemSelectionIndicatorBrush", "ComboBoxItemPillFillBrush",
                "ProgressBarForeground", "SliderThumbBackground", "SliderTrackValueFill",
                "TextControlBorderBrushFocused", "ComboBoxBorderBrushFocused" })
                Set(key, fill);
            Set("AccentFillColorSecondaryBrush", hover);
            Set("AccentFillColorTertiaryBrush", down);
            foreach (var key in new[] { "Primary", "Secondary", "Tertiary" })
                Set("AccentTextFillColor" + key + "Brush", text);
            foreach (var (suffix, brush) in new[] { ("", fill), ("PointerOver", hover), ("Pressed", down) })
            {
                foreach (var key in new[] { "AccentButtonBackground", "ToggleButtonBackgroundChecked",
                    "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked",
                    "CheckBoxCheckBackgroundFillIndeterminate", "CheckBoxCheckBackgroundStrokeIndeterminate",
                    "ToggleSwitchFillOn", "ToggleSwitchStrokeOn" })
                    Set(key + suffix, brush);
                foreach (var key in new[] { "AccentButtonForeground", "ToggleButtonForegroundChecked",
                    "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundIndeterminate", "ToggleSwitchKnobFillOn" })
                    Set(key + suffix, onAccent);
                Set("HyperlinkButtonForeground" + suffix, text);
            }
        }
    }

    private void InstallAccent()
    {
        if (!_ready && _appearance.Accent == null) return;
        ApplyPalette(Root.Resources);

        // Refresh elements which already resolved ThemeResource before the change.
        var original = Root.RequestedTheme;
        _applyingAccent = true;
        try
        {
            Root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            Root.RequestedTheme = original;
        }
        finally { _applyingAccent = false; }
    }
}
