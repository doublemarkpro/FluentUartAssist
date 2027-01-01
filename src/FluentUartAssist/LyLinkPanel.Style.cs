using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    string Ink => dark ? "F2F4F7" : "172234";
    string Muted => dark ? "AEBACB" : "59697B";
    string Line => dark ? "41454F" : "DEE4ED";
    string Card => dark ? "262930" : "FFFFFF";
    string Bg => dark ? "1E2025" : "F1F3F6";
    string Blue => dark ? "77C0FF" : "0669C8";
    string Green => dark ? "68DDAC" : "087D5B";
    string Soft => dark ? "21394F" : "EAF3FF";
    string Red => dark ? "FF9188" : "B42318";
    string Gold => dark ? "FFCA7A" : "995900";
    static Color C(string rgb) => Color.FromArgb(255, Convert.ToByte(rgb[..2], 16), Convert.ToByte(rgb[2..4], 16), Convert.ToByte(rgb[4..], 16));
    static SolidColorBrush B(string rgb) => new(C(rgb));
    static T Anchor<T>(T el, double l = 0, double t = 0, double r = 0, double b = 0) where T : FrameworkElement { el.Margin = new(l, t, r, b); return el; }
    static T Sized<T>(T el, double w, double h = double.NaN) where T : FrameworkElement { el.Width = w; el.Height = h; return el; }
    static T Middle<T>(T el) where T : FrameworkElement { el.VerticalAlignment = VerticalAlignment.Center; return el; }
    static T Center<T>(T el) where T : FrameworkElement { el.HorizontalAlignment = HorizontalAlignment.Center; return Middle(el); }
    static T Left<T>(T el) where T : FrameworkElement { el.HorizontalAlignment = HorizontalAlignment.Left; return el; }
    static T Fill<T>(T el) where T : FrameworkElement { el.HorizontalAlignment = HorizontalAlignment.Stretch; return el; }
    TextBlock T(string s, double sz = 14, bool bold = false, string? color = null) => new() { Text = s, Foreground = B(color ?? Ink), FontSize = sz, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    TextBlock Wrap(string s, double sz = 14, string? color = null) { var o = T(s, sz, false, color ?? Muted); o.TextWrapping = TextWrapping.Wrap; o.TextTrimming = TextTrimming.None; return o; }
    TextBlock Small(string s) => T(s, 12, false, Muted);
    TextBlock Mono(string s, double sz = 14, string? color = null)
    {
        var t = T(s, sz, false, color); t.FontFamily = new("Consolas"); return t;
    }
    FontIcon I(string glyph, int size = 16, string? color = null) => new() { Glyph = glyph, FontFamily = new("Segoe Fluent Icons"), FontSize = size, Foreground = B(color ?? Ink), VerticalAlignment = VerticalAlignment.Center };
    static void Add(Grid g, FrameworkElement el, int col, int row = 0) { Grid.SetColumn(el, col); Grid.SetRow(el, row); g.Children.Add(el); }
    static Grid Split(bool rows, (double weight, FrameworkElement el)[] list)
    {
        var g = new Grid(); int n = 0;
        foreach (var (size, el) in list)
        {
            var d = size < 0 ? GridLength.Auto : new GridLength(size, GridUnitType.Star);
            if (rows) g.RowDefinitions.Add(new() { Height = d }); else g.ColumnDefinitions.Add(new() { Width = d });
            Add(g, el, rows ? 0 : n, rows ? n : 0); n++;
        }
        return g;
    }
    static Grid Cols(params (double, FrameworkElement)[] list) => Split(false, list);
    static Grid Rows(params (double, FrameworkElement)[] list) => Split(true, list);
    static Grid Between(FrameworkElement a, FrameworkElement b) => Cols((1, a), (-1, b));
    static StackPanel Stack(bool horz, double spacing, FrameworkElement[] list)
    {
        var s = new StackPanel { Spacing = spacing, Orientation = horz ? Orientation.Horizontal : Orientation.Vertical };
        foreach (var e in list) s.Children.Add(e); return s;
    }
    static StackPanel H(double spacing, params FrameworkElement[] list) => Middle(Stack(true, spacing, list));
    static StackPanel V(double spacing, params FrameworkElement[] list) => Stack(false, spacing, list);
    static Border Box(FrameworkElement el, string bg, double pad = 0, double rad = 8, string? stroke = null) => new() { Child = el, CornerRadius = new(rad), Padding = new(pad), Background = B(bg), BorderThickness = new(stroke == null ? 0 : 1), BorderBrush = stroke == null ? null : B(stroke) };
    Border Panel(FrameworkElement e, double pad = 16) => Box(e, Card, pad, 9, Line);
    Border Rule() => new() { Background = B(Line), Height = 1 };
    Border VRule() => new() { Background = B(Line), Width = 1, Margin = new(0, 4, 0, 4) };
    Ellipse Dot(string color, double size = 8) => new() { Fill = B(color), Height = size, Width = size, VerticalAlignment = VerticalAlignment.Center };
    Border Badge(string s, string? color = null, string? bg = null, bool dot = false)
    {
        var text = T(s, 12, true, color ?? Blue);
        var b = Box(dot ? H(6, Dot(color ?? Blue, 7), text) : text, bg ?? Soft, 0, 5);
        b.Padding = new(9, 4, 9, 4);
        return Middle(b);
    }
    Border Live(string text) => Badge(text, Green, dark ? "1E4036" : "E6F6F0", true);
    Button Btn(string text, Action action, string glyph = "", string kind = "", string? label = null)
    {
        var b = new Button { Height = 33, CornerRadius = new(5), Padding = new(text.Length == 0 ? 9 : 13, 0, text.Length == 0 ? 9 : 13, 0), VerticalAlignment = VerticalAlignment.Center };
        string? fg = kind switch { "blue" => "FFFFFF", "link" => Blue, "red" => Red, _ => Ink };
        if (kind == "flat" || kind == "link" || kind == "clear")
        {
            b.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
            b.Padding = new(7, 0, 7, 0);
        }
        else if (kind == "blue")
        {
            b.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; b.Background = B("0668CC"); b.BorderBrush = B("0965BE");
        }
        else
        {
            b.Background = B(Card); b.BorderBrush = B(Line);
        }
        var c = H(8);
        if (glyph.Length > 0) c.Children.Add(I(glyph, 15, fg));
        if (text.Length > 0) c.Children.Add(T(text, 13, kind == "blue", fg));
        b.Content = c; b.Click += (_, _) => action();
        var name = label ?? text;
        if (label != null) ToolTipService.SetToolTip(b, label);
        AutomationProperties.SetName(b, name);
        return b;
    }
    Button Link(string text, Action act) => Btn(text, act, "", "link");
    ComboBox Select(string name, string[] items, int selected, Action<int> changed, double width = double.NaN)
    {
        var b = new ComboBox { ItemsSource = items, SelectedIndex = selected, MinWidth = 72, Width = width, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Height = 33 };
        AutomationProperties.SetName(b, name);
        b.SelectionChanged += (_, _) =>
        {
            if (b.SelectedIndex < 0 || b.SelectedIndex == selected) return;
            selected = b.SelectedIndex;
            changed(selected);
        };
        return b;
    }
    FrameworkElement Segments(string[] labels, int current, Action<int> action)
    {
        var s = H(2);
        for (int i = 0; i < labels.Length; i++)
        {
            int idx = i; var b = Btn(labels[i], () => action(idx), "", "flat");
            b.Padding = new(12, 0, 12, 0); b.Height = 28;
            if (i == current) { b.Background = B(Card); b.BorderBrush = B(Line); b.Content = T(labels[i], 13, true, Blue); }
            s.Children.Add(b);
        }
        return Middle(Box(s, Bg, 3, 7));
    }
}
