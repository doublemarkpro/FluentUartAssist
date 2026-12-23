using FluentUartAssist.Core;
using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Rendering;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using SkiaSharp;

namespace FluentUartAssist.Drawings;

public sealed record DrawingItem(string Title, string Detail, PcbPoint Point, int Layer = 0);
public sealed record DrawingLayer(int Id, string Title, uint Color)
{
    public bool Show(BoardSide side) => Id switch
    {
        1 => side != BoardSide.Back,
        32 => side != BoardSide.Front,
        33 => side == BoardSide.Front,
        34 => side == BoardSide.Back,
        _ => PcbLayerGroups.IsMultiLayer(Id) ||
            side == BoardSide.Stack && (PcbLayerGroups.IsMidCopper(Id) || PcbLayerGroups.IsInternalPlane(Id))
    };
}

// All geometry crossing the viewer boundary uses millimetres, including schematic paper.
public sealed class AltiumDrawing : IAsyncDisposable
{
    internal SchDocument? Sheet { get; }
    private SKPicture? _sheetPicture;
    private double _sheetScale;
    internal PcbDocument? Board { get; }
    internal PcbSurface? Surface { get; }
    private readonly SheetConnections? _connections;
    public DrawingNet? NetAt(PcbPoint point, bool back, HashSet<int>? layers = null, double tolerance = 0,
        SurfaceLayers surface = SurfaceLayers.All, PourMode pour = PourMode.Dimmed, OutlineSource outline = OutlineSource.Auto) =>
        Surface != null ? Surface.NetAt(point, back, layers, tolerance, surface, pour, Outline(outline))
            : _connections?.NetAt(point, tolerance);
    internal (PcbRegion Region, int Layer)[] Pours { get; } = [];
    public bool HasPours => Pours.Length > 0;
    internal SemaphoreSlim RenderGate { get; } = new(1, 1);
    public bool IsBoard => Board != null;
    public bool IsPanel => Board?.EmbeddedBoards.Count > 0;
    public string Name { get; }
    internal string? ProjectKey { get; private init; }
    internal DrawingNetMap NetMap { get; } = new();
    public string Summary { get; }
    public PcbBounds Bounds { get; }
    public BoardOutline[] Outlines { get; } = [];
    public BoardOutline? AutomaticOutline { get; }
    public BoardOutline? Outline(OutlineSource source) => source == OutlineSource.Auto
        ? AutomaticOutline : Outlines.FirstOrDefault(o => o.Source == source);
    public PcbBounds FrameBounds(OutlineSource source) => Outline(source) is { Source: not OutlineSource.BoardShape } outline
        ? outline.Bounds : Bounds;
    public DrawingItem[] Items { get; }
    public DrawingLayer[] Layers { get; } = [];
    public string[] Warnings { get; }

    public static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".schdoc" or ".pcbdoc";

    public static async Task<AltiumDrawing> OpenAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Supports(path)) throw new InvalidDataException("请选择 SchDoc 或 PcbDoc 文件。");
        path = Path.GetFullPath(path);
        await using var stream = File.OpenRead(path);
        if (stream.Length > 128L * 1024 * 1024) throw new InvalidDataException("单张 Altium 图纸不能超过 128 MB。");
        byte[] header = new byte[8];
        if (stream.Length < 512 || await stream.ReadAsync(header, token) != 8 ||
            !header.AsSpan().SequenceEqual(new byte[] { 0xd0,0xcf,0x11,0xe0,0xa1,0xb1,0x1a,0xe1 }))
            throw new InvalidDataException("需要二进制 SchDoc 或 PcbDoc。请检查文件是否完整，ASCII 格式请在 Altium 中另存为二进制。");
        stream.Position = 0;
        var name = Path.GetFileName(path);
        var project = DrawingProject.Find(path, token);
        if (path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
        {
            var reader = new SchDocReader(new AltiumReaderOptions { MaxInflatedPayloadBytes = 16 << 20, MaxInflatedTotalBytes = 64 << 20 });
            var doc = reader.Read(stream, token);
            try
            {
                token.ThrowIfCancellationRequested();
                doc.FileName = name;
                if (doc.SheetSettings == null && doc.ReadOrderedRecords is not { Count: > 0 })
                    throw new InvalidDataException("没有可读取的原理图记录。");
                return new AltiumDrawing(name, doc, token) { ProjectKey = project };
            }
            catch { await doc.DisposeAsync(); throw; }
        }
        // 3D model streams are unnecessary for a read-only, two-dimensional view.
        var pcb = new PcbDocReader(new AltiumReaderOptions { ReadEmbeddedPayloads = false }).Read(stream, token);
        try
        {
            token.ThrowIfCancellationRequested();
            long count = 0;
            foreach (var panel in pcb.EmbeddedBoards)
            {
                count += (long)Math.Max(1, panel.ColCount) * Math.Max(1, panel.RowCount);
                if (count > 10000) throw new InvalidDataException("拼板重复数量过多。");
            }
            return new AltiumDrawing(name, pcb, token) { ProjectKey = project };
        }
        catch { await pcb.DisposeAsync(); throw; }
    }

    private static PcbPoint Point(CoordPoint p) => new(p.X.ToMm(), p.Y.ToMm());
    private static PcbBounds Frame(CoordRect r)
    {
        var bounds = new PcbBounds(r.Min.X.ToMm(), r.Min.Y.ToMm(), r.Max.X.ToMm(), r.Max.Y.ToMm());
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidDataException("无法确定图纸范围。");
        return bounds;
    }

    private AltiumDrawing(string name, SchDocument sheet, CancellationToken token)
    {
        Name = name;
        Sheet = sheet;
        Bounds = Frame(sheet.SheetInfo.SheetRect);
        Summary = $"原理图  ·  {sheet.Components.Count:N0} 个元件  ·  {sheet.Wires.Count:N0} 段导线  ·  {sheet.NetLabels.Count:N0} 个网络标签";
        var items = new List<DrawingItem>();
        foreach (var part in sheet.Components.Cast<SchComponent>())
        {
            string value = part.GetResolvedComment(sheet) ?? part.GetParameterValue("Value") ?? "";
            items.Add(new(part.Designator ?? part.LibReference ?? "元件",
                string.Join(" · ", new[] { value, part.LibReference }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct()), Point(part.Location)));
        }
        foreach (var label in sheet.NetLabels.Cast<SchNetLabel>())
            items.Add(new(label.Text, "网络标签", Point(label.Location)));
        foreach (var label in sheet.Labels.Cast<SchLabel>())
            if (!string.IsNullOrWhiteSpace(label.Text))
                items.Add(new(label.Text, "图纸注释", Point(label.Location)));
        foreach (var port in sheet.Ports.Cast<SchPort>())
            items.Add(new(port.Name, "端口", Point(port.Location)));
        foreach (var symbol in sheet.SheetSymbols)
            items.Add(new(symbol.SheetName ?? "子图", symbol.FileName ?? "子图符号", Point(symbol.Location)));
        Items = items.OrderBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        var messages = sheet.Diagnostics.Select(d => d.Message).Distinct().Take(30).ToList();
        try { _connections = new SheetConnections(sheet, NetMap, token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            messages.Add("未能解析本页网络，仍可查看原理图。" + ex.Message);
        }
        if (sheet.OpaqueRecords.Count > 0) messages.Add($"包含 {sheet.OpaqueRecords.Count} 条未解析记录，部分图形可能缺失。");
        Warnings = messages.ToArray();
    }

    private AltiumDrawing(string name, PcbDocument board, CancellationToken token)
    {
        Name = name;
        Board = board;
        Surface = new PcbSurface(board, NetMap);
        var parts = board.Components.Cast<PcbComponent>().ToArray();
        Pours = board.Regions.OfType<PcbRegion>()
            .Where(r => r.Kind == 0 && r.PolygonIndex != ushort.MaxValue && PcbLayerGroups.IsCopper(r.Layer))
            .Select(r => (r, r.Layer)).ToArray();
        // The same pad can appear in both the document and its footprint.
        int pads = board.Pads.Count;
        int vias = board.Vias.Count;
        Summary = $"PCB  ·  {parts.Length:N0} 个元件  ·  {pads:N0} 个焊盘  ·  {vias:N0} 个过孔  ·  {board.Nets.Count:N0} 个网络";
        var messages = board.Diagnostics.Select(d => d.Message).Distinct().Take(30).ToList();
        if (board.EmbeddedBoards.Count > 0)
            messages.Insert(0, "拼板只显示子板的排布轮廓。请单独打开引用的 PcbDoc 查看子板布线。");
        Warnings = messages.ToArray();
        Outlines = BoardOutline.Read(board, token);
        AutomaticOutline = BoardOutline.Choose(board, Outlines);
        var frame = board.GetFramingBounds();
        Bounds = (frame.Width.ToRaw() <= 0 || frame.Height.ToRaw() <= 0) && Outlines.Length > 0
            ? Outlines[0].Bounds : Frame(frame);
        Items = parts.Select(p => new DrawingItem(p.Designator ?? p.Name,
            string.Join(" · ", new[] { p.Layer == 32 ? "底层" : "顶层", p.Pattern, p.Comment }
                .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct()),
            new(p.X.ToMm(), p.Y.ToMm()), p.Layer)).OrderBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ToArray();

        // The reader keeps free primitives and footprint-owned primitives in separate lists.
        HashSet<int> layers = [];
        void Include(IEnumerable<int> ids) => layers.UnionWith(ids);
        Include(board.Tracks.Concat(parts.SelectMany(p => p.Tracks)).Cast<PcbTrack>().Select(t => t.Layer));
        Include(board.Pads.Concat(parts.SelectMany(p => p.Pads)).Cast<PcbPad>().Select(t => t.Layer));
        Include(board.Vias.Concat(parts.SelectMany(p => p.Vias)).Cast<PcbVia>().Select(t => t.Layer));
        Include(board.Arcs.Concat(parts.SelectMany(p => p.Arcs)).Cast<PcbArc>().Select(t => t.Layer));
        Include(board.Regions.Concat(parts.SelectMany(p => p.Regions)).Cast<PcbRegion>().Select(t => t.Layer));
        Include(board.Texts.Concat(parts.SelectMany(p => p.Texts)).Cast<PcbText>().Select(t => t.Layer));
        Include(board.Fills.Concat(parts.SelectMany(p => p.Fills)).Cast<PcbFill>().Select(t => t.Layer));
        Include(board.ComponentBodies.Concat(parts.SelectMany(p => p.ComponentBodies)).Cast<PcbComponentBody>().Select(t => t.Layer));
        Layers = layers.OrderBy(id => id switch { 33 => -3, 1 => -2, 74 => -1, _ => id })
            .Select(id => new DrawingLayer(id, LayerTitle(id), LayerColors.GetColor(id))).ToArray();
        if (Layers.Length == 0 && board.GetBoardOutline().Count < 3 && board.EmbeddedBoards.Count == 0)
            throw new InvalidDataException("没有可显示的 PCB 图形。");
    }

    private static string LayerTitle(int id) => id switch
    {
        1 => "顶层铜箔", 32 => "底层铜箔", 33 => "顶层丝印", 34 => "底层丝印",
        35 => "顶层锡膏", 36 => "底层锡膏", 37 => "顶层阻焊", 38 => "底层阻焊",
        55 => "钻孔导引", 56 => "禁止布线", 73 => "钻孔图", 74 => "多层焊盘与过孔",
        81 => "焊盘孔", 82 => "过孔",
        >= 2 and <= 31 => $"内层铜箔 {id - 1}", >= 39 and <= 54 => $"内电层 {id - 38}",
        >= 57 and <= 72 => $"机械层 {id - 56}",
        _ => $"图层 {id}"
    };

    public HashSet<int> Preset(BoardSide side) => Layers.Where(l => l.Show(side)).Select(l => l.Id).ToHashSet();

    // The render gate protects the recording and its lifetime. Record once per scale
    // so minimum stroke widths, label placement and font hinting still follow zoom.
    // Replay uses Skia's spatial index to skip objects outside the visible region.
    internal void DrawSheet(SKCanvas canvas, CoordTransform transform, CancellationToken token)
    {
        var sheet = Sheet!;
        if (_sheetPicture == null || _sheetScale != transform.Scale)
        {
            var local = new CoordTransform { Scale = transform.Scale };
            using var recorder = new SKPictureRecorder();
            using var recording = recorder.BeginRecording(new SKRect(-16777216, -16777216, 16777216, 16777216), true);
            using var context = new DrawingContext(recording);
            var renderer = new SchComponentRenderer(local);
            renderer.SetFonts(sheet.Fonts);
            renderer.Render(sheet, context);
            var picture = recorder.EndRecording();
            _sheetPicture?.Dispose();
            _sheetPicture = picture;
            _sheetScale = transform.Scale;
        }
        token.ThrowIfCancellationRequested();
        var (x,y) = transform.WorldToScreen(default(CoordPoint));
        canvas.DrawPicture(_sheetPicture, (float)x, (float)y);
    }

    public async ValueTask DisposeAsync()
    {
        await RenderGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _sheetPicture?.Dispose();
            _sheetPicture = null;
            if (Sheet != null) await Sheet.DisposeAsync().ConfigureAwait(false);
            if (Board != null) await Board.DisposeAsync().ConfigureAwait(false);
        }
        finally { RenderGate.Release(); }
    }
}
