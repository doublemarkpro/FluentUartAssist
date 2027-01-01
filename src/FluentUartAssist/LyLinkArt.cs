using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FluentUartAssist;

// Concept illustration only. All coordinates are in a 440 x 210 view box.
internal static class LyLinkArt
{
    public static FrameworkElement Create(bool online, bool powered, bool dark, string model, string port)
    {
        var surface = new Canvas
        {
            Width = 440,
            Height = 210,
            UseLayoutRounding = false,
            IsHitTestVisible = false
        };
        static Color Col(int rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        static SolidColorBrush Ink(int rgb) => new(Col(rgb));
        static LinearGradientBrush Shade(params int[] values)
        {
            var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            for (int i = 0; i < values.Length; i++)
                b.GradientStops.Add(new GradientStop { Offset = (double)i / (values.Length - 1), Color = Col(values[i]) });
            return b;
        }
        void Place(FrameworkElement el, double x, double y)
        {
            Canvas.SetLeft(el, x); Canvas.SetTop(el, y);
            surface.Children.Add(el);
        }
        void Box(double x, double y, double w, double h, double r, Brush fill, double opacity = 1) =>
            Place(new Rectangle { Width = w, Height = h, RadiusX = r, RadiusY = r, Fill = fill, Opacity = opacity }, x, y);
        void Spot(double x, double y, double d, Brush fill, double opacity = 1) =>
            Place(new Ellipse { Width = d, Height = d, Fill = fill, Opacity = opacity }, x - d / 2, y - d / 2);
        void Word(string text, double x, double y, double w, double em, int color, string typeface = "Segoe UI") =>
            Place(new TextBlock
            {
                Text = text,
                MaxWidth = w,
                FontFamily = new FontFamily(typeface),
                FontSize = em,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Ink(color),
                IsTextScaleFactorEnabled = false,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            }, x, y);
        void Trace(Brush brush, double width, params int[] coords)
        {
            var wire = new Polyline { Stroke = brush, StrokeThickness = width, StrokeLineJoin = PenLineJoin.Round };
            var pts = new PointCollection();
            for (int i = 0; i < coords.Length; i += 2) pts.Add(new Point(coords[i], coords[i + 1]));
            wire.Points = pts;
            Place(wire, 0, 0);
        }

        // Contact shadows, header strip and six gold-plated terminals.
        for (int i = 7; i >= 0; i--)
            Box(57 - i * 2, 35 - i, 327 + i * 4, 155 + i * 2, 21 + i, Ink(0x02122b), dark ? 0.085 : 0.025);
        Box(373, 41, 33, 126, 5, Shade(0x606a77, 0x20252d, 0x090b0e));
        var metal = Shade(0xb88b46, 0xffe8ab, 0xffca6a, 0x8a571e);
        for (int i = 0; i < 6; i++)
        {
            int y = 51 + i * 20;
            Box(397, y - 6, 10, 19, 2, Shade(0x49515e, 0x252a31, 0x13171d));
            Box(405, y, 29, 7, 1.5, metal);
            Box(406, y + 1, 25, 1, 0, Ink(0xfff4c4));
            Box(405, y, 5, 7, 1, Ink(0x423314), 0.38);
        }

        // Cable overmold and the lip of the USB-C socket.
        if (online)
        {
            var rubber = Shade(0x191e29, 0x5b6676, 0x2c323c, 0x151b22, 0x101318);
            Box(2, 96, 30, 18, 3, rubber);
            Box(13, 91, 16, 28, 4, rubber);
            Box(20, 83, 34, 45, 5, rubber);
            Box(22, 88, 29, 2, 1, Ink(0xffffff), 0.24);
            Box(48, 86, 13, 38, 1, Shade(0x82919e, 0xe2ebf1, 0x7b8894, 0x323e4d));
        }
        Box(51, 79, 19, 52, 5, Shade(0x778797, 0x26313d, 0x131923));
        if (!online) Box(53, 84, 8, 42, 4, Ink(0x060a10));

        // Enclosure, machined rim and recessed glass.
        Box(59, 16, 332, 168, 21, Shade(dark ? 0x9caec4 : 0x45566b, 0x18202c, 0x080b10));
        Box(60, 15, 330, 161, 20, Shade(0xb2c1d0, 0x545e6d, 0x202834, 0x121823, 0x455263));
        var casing = Shade(0x434f5e, 0x28323f, 0x19222e);
        casing.EndPoint = new Point(0.25, 1);
        Box(62, 18, 326, 156, 18, casing);
        Box(72, 21, 305, 1, 0, Ink(0xd7e1f2), 0.19);
        Box(100, 177, 243, 2, 1, Ink(0x8c9bad), 0.17);
        foreach (var x in new[] { 78, 371 }) foreach (var y in new[] { 35, 157 })
        {
            Spot(x, y, 14, Shade(0x0d141c, 0x657284));
            Spot(x, y, 11, Ink(0x080f18));
            Spot(x, y, 8, Shade(0x8996a8, 0x3e4c5f));
            Trace(Ink(0x15202e), 2, x - 2, y + 2, x + 2, y - 2);
        }
        for (int i = 0; i < 4; i++) Box(71, 116 + i * 6, 12, 3, 1.5, Ink(0x0d141c), 0.88);
        int led = online ? powered ? 0x49efb9 : 0xffc360 : 0x434c5c;
        Spot(77, 70, 17, Shade(0x0f1620, 0x536174));
        Spot(77, 70, 13, Ink(0x0c171d));
        if (online) Spot(77, 70, 24, Ink(led), 0.11);
        Spot(77, 70, 9, Ink(led));
        Spot(76, 69, 4, Ink(0xffffff), online ? 0.65 : 0.12);

        // Subtle routed traces and a single inset action key.
        var wireBrush = Ink(0x526274);
        for (int i = 0; i < 3; i++)
        {
            int y = 57 + i * 9;
            Trace(wireBrush, 1.5, 363, y, 355, y, 343 - i * 5, y - 12 - i * 5, 324, y - 12 - i * 5);
            Spot(364, y, 4, wireBrush);
        }
        Trace(wireBrush, 1.5, 324, 137, 339, 137, 352, 124, 364, 124);
        Trace(wireBrush, 1.5, 324, 144, 344, 144, 356, 132, 364, 132);
        Spot(364, 124, 4, wireBrush); Spot(364, 132, 4, wireBrush);
        Spot(346, 99, 38, Shade(0x121821, 0x687889));
        Spot(346, 99, 34, Ink(0x0b1119));
        Spot(346, 98, 27, Shade(0x6a798c, 0x424d5a, 0x2e3a48));
        Spot(346, 98, 7, Ink(0x97a9b9));

        Box(91, 27, 227, 137, 15, Shade(0x121924, 0x5a6576));
        Box(93, 29, 223, 132, 13, Ink(0x070b13));
        Box(96, 31, 217, 128, 11, Shade(0x202b3a, 0x0b1019, 0x121822));
        Box(102, 37, 205, 115, 7, Ink(0x070a0f));
        Box(104, 39, 201, 111, 5, online ? Shade(0x0a2643, 0x071427, 0x091726) : Shade(0x141b27, 0x0c121b));
        if (online)
        {
            Word("LY-Link", 115, 41, 137, 25, 0x63e6ff);
            Word("HID", 260, 46, 42, 18, 0x45cfff);
            Box(116, 75, 177, 1, 0, Ink(0x345671));
            string target = string.IsNullOrWhiteSpace(model) ? "—" : model;
            Word(target, 115, 82, 180, target.Length > 12 ? 18 : 23, 0xf3f8ff, "Consolas");
            Box(115, 117, 86, 24, 4, Ink(0x123556));
            Word(string.IsNullOrWhiteSpace(port) ? "—" : port, 122, 118, 75, 18, 0x86cdfd, "Consolas");
            Spot(235, 129, 8, Ink(led));
            Word(powered ? "ON" : "OFF", 246, 118, 49, 18, led, "Consolas");
        }
        var gloss = Shade(0xffffff, 0xaacfff, 0xb9e9ff);
        gloss.EndPoint = new Point(0.18, 1);
        Box(105, 40, 199, 17, 4, gloss, 0.025);
        return new Viewbox
        {
            Child = surface,
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
    }
}
