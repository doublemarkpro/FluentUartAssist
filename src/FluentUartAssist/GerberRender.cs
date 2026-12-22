using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml;
using FluentUartAssist.Core;
using SkiaSharp;
using static FluentUartAssist.Core.GerberKind;

namespace FluentUartAssist;

internal sealed record GerberRender(GerberStyle[] Styles, GerberView View, int Width, int Height, double Dpi, bool Light)
{
    internal PcbColors Colors { get; init; } = PcbColors.Default;
    private uint Background => Light ? 0xffffffff : 0xff0c192b;
    private static readonly uint[] Accents = [0xffdd5939, 0xff9b63ed, 0xff19ad89, 0xffde5498, 0xff4585df, 0xffbc901a];

    internal static uint Color(GerberStyle style, bool light, bool onBoard, PcbColors colors) => style.Layer.Kind switch
    {
        TopSilk or BottomSilk when onBoard || colors.Silk != PcbColors.Default.Silk => 0xff000000 | colors.Silk,
        TopSilk => light && !onBoard ? 0xff213651 : 0xfff7fbf4,
        BottomSilk => light && !onBoard ? 0xff543178 : 0xffcce9ff,
        TopMask => 0xff000000 | colors.TopMask, BottomMask => 0xff000000 | colors.BottomMask,
        TopCopper => light && !onBoard && colors.TopCopper == PcbColors.Default.TopCopper ? 0xffca6800 : 0xff000000 | colors.TopCopper,
        BottomCopper when colors.LinkSides == true => light && !onBoard && colors.BottomCopper == PcbColors.Default.TopCopper ? 0xffca6800 : 0xff000000 | colors.BottomCopper,
        BottomCopper => light && !onBoard && colors.BottomCopper == PcbColors.Default.BottomCopper ? 0xff1371d0 : 0xff000000 | colors.BottomCopper,
        Inner => Accents[style.Shade % Accents.Length],
        Drill => onBoard || colors.Holes != PcbColors.Default.Holes ? 0xff000000 | colors.Holes : light ? 0xff7246c9 : 0xffb498e7,
        Outline => light ? 0xff256275 : 0xffc5e2d2,
        TopPaste => light ? 0xff566679 : 0xffc3cbd9, BottomPaste => light ? 0xff814679 : 0xffd89ad2,
        VCut => 0xffdf4840, TopMark => 0xff049eb0, BottomMark => 0xffce6a23,
        _ => Accents[(style.Shade + 3) % Accents.Length]
    };

    private static int Order(GerberStyle style) => style.Layer.Kind switch
    {
        Inner => 0, BottomCopper => 1, TopCopper => 2, TopMask or BottomMask => 3,
        TopPaste or BottomPaste => 4, TopSilk or BottomSilk => 5, Drill => 7, Outline => 8, _ => 6
    };

    internal static double BoardOpacity(GerberStyle[] styles)
    {
        if (!styles.Any(s => s.Layer.Kind == Outline && s.Layer.Contours.Length > 0)) return 0;
        double Alpha(GerberKind kind) => styles.Where(s => s.Visible && s.Layer.Kind == kind)
            .Select(s => s.Opacity).DefaultIfEmpty().Max();
        return Math.Max(Alpha(TopMask)*Alpha(TopCopper), Alpha(BottomMask)*Alpha(BottomCopper));
    }

    internal byte[] Pixels(CancellationToken token)
    {
        using var bitmap = Paint(true, token);
        var data = new byte[bitmap.ByteCount];
        Marshal.Copy(bitmap.GetPixels(), data, 0, data.Length);
        return data;
    }

    // The viewport scrolls the board in two dimensions but each ruler only
    // follows its own axis. Rasterize the strips with the same buffered origin.
    internal void PaintFrame(CancellationToken token, byte[] buffer)
    {
        using var bitmap = Paint(true, token, rulers: false);
        Marshal.Copy(bitmap.GetPixels(), buffer, 0, bitmap.ByteCount);
    }

    internal void PaintRuler(byte[] buffer, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(Light ? 0xfff2f5f9 : 0xff132238));
        canvas.Scale((float)Dpi);
        Rulers(canvas);
        Marshal.Copy(bitmap.GetPixels(), buffer, 0, bitmap.ByteCount);
    }

    internal void Export(string path, bool svg)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Create(temp))
            {
                if (svg)
                {
                    using var xml = XmlWriter.Create(file, new XmlWriterSettings { Indent = true });
                    xml.WriteStartElement("svg", "http://www.w3.org/2000/svg");
                    xml.WriteAttributeString("viewBox", $"0 0 {Width} {Height}");
                    xml.WriteStartElement("rect");
                    xml.WriteAttributeString("width", "100%"); xml.WriteAttributeString("height", "100%");
                    xml.WriteAttributeString("fill", $"#{Background & 0xffffff:x6}"); xml.WriteEndElement();
                    Draw(null, xml, CancellationToken.None);
                    xml.WriteEndElement();
                }
                else
                {
                    using var bitmap = Paint(false, CancellationToken.None);
                    using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                    data.SaveTo(file);
                }
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private SKBitmap Paint(bool chrome, CancellationToken token, bool rulers = true)
    {
        var bitmap = new SKBitmap(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        try
        {
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor(Background));
            canvas.Scale((float)Dpi);
            if (chrome) Grid(canvas);
            canvas.Save();
            canvas.Translate((float)View.Origin.X, (float)View.Origin.Y);
            if (View.Mirror) canvas.Scale(-1, 1);
            canvas.RotateDegrees(View.Turns * 90);
            canvas.Scale((float)View.Scale*(View.Back ? -1 : 1), -(float)View.Scale);
            canvas.Translate(-(float)View.Center.X, -(float)View.Center.Y);
            Draw(canvas, null, token);
            canvas.Restore();
            if (chrome && rulers) Rulers(canvas);
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private void Draw(SKCanvas? canvas, XmlWriter? xml, CancellationToken token)
    {
        var visible = Styles.Where(v => v.Visible && v.Opacity > 0).OrderBy(Order).ToArray();
        var outline = Styles.FirstOrDefault(s => s.Layer.Kind == Outline && s.Layer.Contours.Length > 0);
        using var profile = Profile(outline?.Layer);
        double substrate = BoardOpacity(Styles);
        using var paint = new SKPaint { IsAntialias = true, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        using var opacity = new SKPaint();
        using var path = new SKPath();
        string mirror = View.Mirror ? "scale(-1 1) " : "";
        string transform = FormattableString.Invariant($"translate({View.Origin.X} {View.Origin.Y}) {mirror}rotate({View.Turns*90}) scale({(View.Back ? -1 : 1)*View.Scale} {-View.Scale}) translate({-View.Center.X} {-View.Center.Y})");
        // An opaque base keeps the contrast between masked traces and bare substrate
        // independent of the canvas theme. Isolated layer plots remain transparent.
        if (substrate > 0)
        {
            paint.Color = new SKColor(Colors.Base).WithAlpha((byte)Math.Round(255*substrate));
            canvas?.DrawPath(profile,paint);
            if (xml != null)
            {
                xml.WriteStartElement("path");
                xml.WriteAttributeString("transform", transform);
                xml.WriteAttributeString("d", profile.ToSvgPathData());
                xml.WriteAttributeString("fill", $"#{Colors.Base:x6}");
                xml.WriteAttributeString("fill-rule", "evenodd");
                xml.WriteAttributeString("opacity", substrate.ToString("G6",CultureInfo.InvariantCulture));
                xml.WriteEndElement();
            }
        }
        int index = 0;
        foreach (var style in visible)
        {
            token.ThrowIfCancellationRequested();
            var layer = style.Layer;
            var kind = layer.Kind;
            bool resist = kind is TopMask or BottomMask && !profile.IsEmpty &&
                visible.Any(v => v.Layer.Kind == (kind == TopMask ? TopCopper : BottomCopper));
            uint rgb = Color(style, Light, substrate > .35, Colors);
            double alpha = style.Opacity * (resist ? .66 : 1);
            paint.Color = new SKColor(rgb);
            opacity.Color = SKColors.White.WithAlpha((byte)Math.Round(255*alpha));
            canvas?.SaveLayer(opacity);
            string id = "layer" + index++;
            if (xml != null)
            {
                xml.WriteStartElement("mask");
                xml.WriteAttributeString("id", id);
                xml.WriteAttributeString("maskUnits", "userSpaceOnUse");
                xml.WriteAttributeString("x", "0"); xml.WriteAttributeString("y", "0");
                xml.WriteAttributeString("width", Width.ToString()); xml.WriteAttributeString("height", Height.ToString());
                xml.WriteStartElement("g");
                xml.WriteAttributeString("transform", transform);
                xml.WriteAttributeString("stroke-linecap","round");
                xml.WriteAttributeString("stroke-linejoin","round");
            }
            void Plot(SKPath shape, double width, bool erase)
            {
                if (canvas != null)
                {
                    paint.Style = width > 0 ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
                    paint.StrokeWidth = (float)width;
                    paint.BlendMode = erase ? SKBlendMode.Clear : SKBlendMode.SrcOver;
                    canvas.DrawPath(shape, paint);
                }
                if (xml != null)
                {
                    xml.WriteStartElement("path");
                    string ink = erase ? "black" : "white";
                    xml.WriteAttributeString("d", shape.ToSvgPathData());
                    xml.WriteAttributeString("fill", width > 0 ? "none" : ink);
                    xml.WriteAttributeString("fill-rule", "evenodd");
                    if (width > 0)
                    {
                        xml.WriteAttributeString("stroke",ink);
                        xml.WriteAttributeString("stroke-width",width.ToString("G9", CultureInfo.InvariantCulture));
                    }
                    xml.WriteEndElement();
                }
            }
            if (resist) Plot(profile, 0, false);
            // Compose apertures independently so their holes do not erase previous objects.
            Dictionary<PcbShape[], SKPath> cache = [];
            try
            {
                foreach (var mark in layer.Marks)
                {
                    token.ThrowIfCancellationRequested();
                    if (mark.Shapes.Length > 1)
                    {
                        if (!cache.TryGetValue(mark.Shapes, out var combined))
                        {
                            combined = Combine(mark.Shapes);
                            if (cache.Count < 4096) cache.Add(mark.Shapes, combined);
                        }
                        path.Reset();
                        path.AddPath(combined, (float)mark.Origin.X, (float)mark.Origin.Y);
                        path.FillType = combined.FillType;
                        Plot(path, 0, mark.Clear ^ resist);
                        if (!cache.ContainsKey(mark.Shapes)) combined.Dispose();
                    }
                    else
                    {
                        var shape = mark.Shapes[0];
                        MakePath(path, shape, mark.Origin);
                        double width = shape.Points.Length == 1 || shape.Points.Length == 2 && shape.Points[0] == shape.Points[1] ? 0 : shape.Width;
                        if (kind == Outline && width > 0) width = Math.Max(width, 1.2/View.Scale);
                        Plot(path, width, mark.Clear ^ resist ^ shape.Clear);
                    }
                }
            }
            finally { foreach (var item in cache.Values) item.Dispose(); }
            canvas?.Restore();
            if (xml == null) continue;
            xml.WriteEndElement(); xml.WriteEndElement();
            xml.WriteStartElement("rect");
            xml.WriteAttributeString("width","100%"); xml.WriteAttributeString("height","100%");
            xml.WriteAttributeString("mask",$"url(#{id})");
            xml.WriteAttributeString("fill",$"#{rgb & 0xffffff:x6}");
            xml.WriteAttributeString("opacity",alpha.ToString("G6",CultureInfo.InvariantCulture));
            xml.WriteEndElement();
        }
    }

    private static void MakePath(SKPath path, PcbShape shape, PcbPoint origin)
    {
        path.Reset();
        var a = shape.Points[0] + origin;
        if (shape.Points.Length == 1 || shape.Points.Length == 2 && shape.Points[0] == shape.Points[1])
        {
            path.AddCircle((float)a.X, (float)a.Y, (float)(shape.Width/2));
            return;
        }
        path.MoveTo((float)a.X,(float)a.Y);
        foreach (var q in shape.Points.AsSpan(1)) path.LineTo((float)(origin.X+q.X),(float)(origin.Y+q.Y));
        if (shape.Width == 0) { path.Close(); path.FillType = SKPathFillType.EvenOdd; }
    }

    private static SKPath Combine(PcbShape[] shapes)
    {
        using var temp = new SKPath();
        using var stroke = new SKPaint { StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Style = SKPaintStyle.Stroke };
        var result = new SKPath();
        try
        {
            foreach (var shape in shapes)
            {
                MakePath(temp, shape, default);
                stroke.StrokeWidth = (float)shape.Width;
                using var fill = shape.Width > 0 && shape.Points.Length > 1 ? stroke.GetFillPath(temp) : null;
                if (!result.Op(fill ?? temp, shape.Clear ? SKPathOp.Difference : SKPathOp.Union, result))
                    throw new InvalidDataException("无法合成光圈。");
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static SKPath Profile(GerberLayer? layer)
    {
        var result = new SKPath { FillType = SKPathFillType.EvenOdd };
        if (layer == null) return result;
        foreach (var run in layer.Contours)
        {
            result.MoveTo((float)run[0].X,(float)run[0].Y);
            foreach (var p in run.Skip(1)) result.LineTo((float)p.X,(float)p.Y);
            result.Close();
        }
        return result;
    }

    private double Tick
    {
        get
        {
            double unit = Math.Pow(10, Math.Floor(Math.Log10(53/View.Scale)));
            return new[]{1,2,5,10}.First(i => i*unit*View.Scale >= 52) * unit;
        }
    }

    private void Grid(SKCanvas c)
    {
        using var paint = new SKPaint { Color = new SKColor(Light ? 0xffdce5ee : 0xff293d55) };
        double step = Tick*View.Scale/5;
        var p = View.Screen(default);
        for (double x = p.X%step; x < Width/Dpi; x+=step)
            for (double y = p.Y%step; y < Height/Dpi; y+=step)
                c.DrawRect((float)x,(float)y,1.15f,1.15f,paint);
    }

    private void Rulers(SKCanvas c)
    {
        using var paint = new SKPaint { Color = new SKColor(Light ? 0xfff2f5f9 : 0xff132238), IsAntialias = true };
        float w=(float)(Width/Dpi), h=(float)(Height/Dpi);
        c.DrawRect(0,0,w,25,paint); c.DrawRect(0,0,36,h,paint);
        using var font = new SKFont(SKTypeface.Default,11);
        paint.Color = new SKColor(Light ? 0xff4a5c70 : 0xffc6d6ea);
        c.DrawText("mm",17,16,SKTextAlign.Center,font,paint);
        double interval=Tick, pitch=interval*View.Scale/5;
        bool odd = View.Turns%2 != 0;
        for (int axis=0;axis<2;axis++)
        {
            bool top = axis==0;
            double start = top ? View.Screen(default).X : View.Screen(default).Y;
            for (double pos=start%pitch; pos<(top?w:h); pos+=pitch)
            {
                if (pos < (top?37:26)) continue;
                var p=View.Board(top ? new(pos,0) : new(0,pos));
                double value=top != odd ? p.X : p.Y;
                bool major = Math.Abs(value/interval-Math.Round(value/interval)) < .001;
                float k=(float)pos;
                if (top) c.DrawLine(k,major?18:22,k,25,paint);
                else c.DrawLine(major?30:33,k,36,k,paint);
                if (!major || pos<(top?54:34)) continue;
                string label=(Math.Round(value,5)+0d).ToString("0.#####",CultureInfo.InvariantCulture);
                font.Size=top ? 11 : Math.Min(11, 49f/label.Length);
                c.DrawText(label,top?k:15,top?14:k+3,SKTextAlign.Center,font,paint);
            }
        }
    }
}
