using System.Text.RegularExpressions;
using static FluentUartAssist.Core.GerberAperture;

namespace FluentUartAssist.Core;

internal sealed class GerberParser(GerberLayer layer, GerberBudget budget)
{
    private readonly Dictionary<int, PcbShape[]> _tools = [];
    private readonly Dictionary<string, string[]> _macros = [];
    private readonly Stack<(int Tool, List<PcbShape> Shapes)> _blocks = [];
    private readonly List<PcbPoint> _contour = [];
    private double _unit = 25.4, _angle, _scale = 1;
    private int _xi = 2, _xf = 4, _yi = 2, _yf = 4, _tool, _op = 2, _mode = 1;
    private bool _trailing, _relative, _clear, _region, _single, _mx, _my, _format, _units;
    private PcbPoint _point, _step;
    private int _nx = 1, _ny = 1;
    private List<PcbMark>? _repeat;

    internal void Parse(string text)
    {
        int pos = 0;
        bool end = false;
        while (pos < text.Length)
        {
            if (char.IsWhiteSpace(text[pos])) { pos++; continue; }
            budget.Spend(1);
            bool parameter = text[pos] == '%';
            if (parameter) pos++;
            int stop = text.IndexOf(parameter ? '%' : '*', pos);
            if (stop < 0 || stop-pos > 262144) throw new InvalidDataException("指令过长或未结束。");
            string s = text[pos..stop].Trim();
            pos = stop + 1;
            if (s.Length == 0 || s.StartsWith("G04") || s.StartsWith("G4 ")) continue;
            s = Regex.Replace(s, @"\s+", "").ToUpperInvariant();
            if (parameter)
            {
                string[] parts = s.Split('*', StringSplitOptions.RemoveEmptyEntries);
                if (s.StartsWith("AM")) _macros[parts[0][2..]] = parts[1..];
                else foreach (var p in parts) Parameter(p);
            }
            else if (s is "M02" or "M2" or "M00" or "M0") { end = true; break; }
            else Command(s);
        }
        if (_region || _blocks.Count != 0) throw new InvalidDataException("区域或光圈块未结束。");
        FinishRepeat();
        if (!end) layer.Warnings.Add("缺少 M02 结束标记，文件可能不完整。");
        if (!_format) layer.Warnings.Add("未声明坐标格式，默认 2:4。");
        if (!_units) layer.Warnings.Add("未声明单位，默认英寸。");
    }

    private void Parameter(string p)
    {
        if (p.Length < 2) throw new InvalidDataException("无效的扩展指令。");
        switch (p[..2])
        {
            case "FS":
                var m = Regex.Match(p, @"^FS([LTD]?)([AI]?).*?X(\d)(\d)Y(\d)(\d)");
                if (!m.Success) throw new InvalidDataException("坐标格式错误。");
                _trailing = m.Groups[1].Value == "T"; _relative = m.Groups[2].Value == "I";
                _xi = int.Parse(m.Groups[3].Value); _xf = int.Parse(m.Groups[4].Value);
                _yi = int.Parse(m.Groups[5].Value); _yf = int.Parse(m.Groups[6].Value);
                _format = true;
                break;
            case "MO":
                _unit = p switch { "MOMM" => 1, "MOIN" => 25.4, _ => throw new InvalidDataException("无效单位。") };
                _units = true;
                break;
            case "AD":
                var ad = Regex.Match(p, @"^ADD?(\d+)([^,\d][^,]*)(?:,(.+))?$");
                if (!ad.Success) throw new InvalidDataException("光圈定义错误。");
                string type = ad.Groups[2].Value;
                double[] args = ad.Groups[3].Success ? ad.Groups[3].Value.Split('X').Select(Number).ToArray() : [];
                _tools[int.Parse(ad.Groups[1].Value)] = Define(type, args, _unit, _macros.GetValueOrDefault(type), budget);
                break;
            case "LP": _clear = p switch { "LPC" => true, "LPD" => false, _ => throw new InvalidDataException("无效的图层极性。") }; break;
            case "LM": _mx = p.Contains('X'); _my = p.Contains('Y'); break;
            case "LR": _angle = Number(p[2..]); break;
            case "LS":
                _scale = Number(p[2..]);
                if (!(_scale > 0 && _scale < 100000)) throw new InvalidDataException("无效的光圈比例。");
                break;
            case "AB":
                if (p.StartsWith("ABD") && _blocks.Count < 12) _blocks.Push((int.Parse(p[3..]), []));
                else if (p == "AB" && _blocks.TryPop(out var block) && block.Shapes.Count > 0)
                    _tools[block.Tool] = block.Shapes.ToArray();
                else throw new InvalidDataException("光圈块嵌套或定义错误。");
                _point = default;
                break;
            case "SR":
                FinishRepeat();
                if (p == "SR") break;
                var sr = Regex.Match(p, @"^SR(?:X(\d+))?(?:Y(\d+))?(?:I([+.\d-]+))?(?:J([+.\d-]+))?$");
                if (!sr.Success) throw new InvalidDataException("步进重复格式错误。");
                double Param(int i, double fallback) => sr.Groups[i].Success ? Number(sr.Groups[i].Value) : fallback;
                _nx = (int)Param(1, 1); _ny = (int)Param(2, 1);
                if (_nx < 1 || _ny < 1 || (long)_nx*_ny > 10000) throw new InvalidDataException("步进重复数量超限。");
                _step = new(Param(3,0)*_unit, Param(4,0)*_unit);
                _repeat = [];
                break;
            case "TF" or "TA" or "TO" or "TD" or "LN" or "IN" or "IJ": break;
            default:
                if (p is "IPPOS" or "ASAXBY" or "MIA0B0" || Regex.IsMatch(p, @"^(OFA0(\.0*)?B0(\.0*)?|SFA1(\.0*)?B1(\.0*)?|IR0)$")) break;
                throw new InvalidDataException("暂不支持扩展指令 " + p[..Math.Min(p.Length,24)]);
        }
    }

    private void FinishRepeat()
    {
        if (_repeat == null) return;
        var marks = _repeat;
        _repeat = null;
        for (int y = 0; y < _ny; y++)
            for (int x = 0; x < _nx; x++)
                foreach (var mark in marks) Emit(mark with { Origin = mark.Origin + new PcbPoint(_step.X*x, _step.Y*y) });
    }

    private void Emit(PcbMark mark)
    {
        if (_blocks.TryPeek(out var block))
        {
            foreach (var shape in mark.Shapes)
            {
                budget.Spend(shape.Points.Length);
                if (block.Shapes.Count >= 4096) throw new InvalidDataException("光圈块过大。");
                block.Shapes.Add(new(shape.Points.Select(q => q + mark.Origin).ToArray(), shape.Width, shape.Clear ^ mark.Clear));
            }
        }
        else if (_repeat != null)
        {
            foreach (var s in mark.Shapes) budget.Spend(s.Points.Length);
            _repeat.Add(mark);
        }
        else layer.Add(mark, budget);
    }

    internal static double Coordinate(string raw, int digits, int fraction, bool trailing, double unit)
    {
        if (raw.Contains('.')) return Number(raw)*unit;
        int count = raw.Length - (raw[0] is '-' or '+' ? 1 : 0);
        return Number(raw)*unit*Math.Pow(10, trailing ? digits-count : -fraction);
    }

    private void Command(string s)
    {
        double? x = null, y = null;
        double i = 0, j = 0;
        bool draw = false;
        for (int p = 0; p < s.Length;)
        {
            char key = s[p++];
            int start = p;
            if (p < s.Length && s[p] is '+' or '-') p++;
            while (p < s.Length && (char.IsAsciiDigit(s[p]) || s[p] == '.')) p++;
            if (p <= start) throw new InvalidDataException("无效的绘图指令 " + key);
            string value = s[start..p];
            switch (key)
            {
                case 'N': break;
                case 'G':
                    switch (int.Parse(value))
                    {
                        case 1 or 2 or 3: _mode = int.Parse(value); break;
                        case 4: return;
                        case 36: _region = true; break;
                        case 37: EndContour(); _region = false; break;
                        case 54 or 55: break;
                        case 70 or 71: _unit = int.Parse(value) == 70 ? 25.4 : 1; _units = true; break;
                        case 74 or 75: _single = int.Parse(value) == 74; break;
                        case 90 or 91: _relative = int.Parse(value) == 91; break;
                        default: throw new InvalidDataException("不支持 G" + value);
                    }
                    break;
                case 'D':
                    int d = int.Parse(value);
                    if (d >= 10) _tool = d;
                    else if (d is 1 or 2 or 3) { _op = d; draw = true; }
                    else throw new InvalidDataException("无效操作 D" + value);
                    break;
                case 'X': x = Coordinate(value,_xi,_xf,_trailing,_unit); break;
                case 'Y': y = Coordinate(value,_yi,_yf,_trailing,_unit); break;
                case 'I': i = Coordinate(value,_xi,_xf,_trailing,_unit); break;
                case 'J': j = Coordinate(value,_yi,_yf,_trailing,_unit); break;
                default: throw new InvalidDataException("不支持的绘图指令 " + key);
            }
        }
        if (!draw && x == null && y == null) return;
        var from = _point;
        _point = _relative ? from + new PcbPoint(x??0, y??0) : new(x??from.X, y??from.Y);
        if (_op == 2) { if (_region) EndContour(); return; }
        PcbPoint[] path = [];
        if (_op == 1)
        {
            path = _mode == 1 ? [from, _point] : Arc(from, _point, new(i,j), _mode == 2, _single);
            if (_region)
            {
                budget.Spend(path.Length);
                if (_contour.Count == 0) _contour.Add(from);
                for (int k = 1; k < path.Length; k++) _contour.Add(path[k]);
                return;
            }
        }
        if (!_tools.TryGetValue(_tool, out var aperture)) throw new InvalidDataException($"缺少光圈 D{_tool}。");
        PcbPoint Transform(PcbPoint q) => new PcbPoint(_mx ? -q.X : q.X, _my ? -q.Y : q.Y).Rotate(_angle)*_scale;
        if (_op == 3)
        {
            if (_mx || _my || _angle != 0 || _scale != 1)
                aperture = aperture.Select(a => new PcbShape(a.Points.Select(Transform).ToArray(), a.Width*_scale, a.Clear)).ToArray();
            Emit(new(_point, aperture, _clear, true));
        }
        else if (aperture[0].Points.Length == 1)
            Emit(new(default, [new(path, Math.Max(.000001,aperture[0].Width*_scale))], _clear));
        else if (aperture is [{ Points.Length: 4, Width: 0 }] && path.Length == 2)
        {
            // Sweep a rectangular aperture along a segment, including both end caps.
            var corners = aperture[0].Points.Select(Transform).ToArray();
            var shapes = new List<PcbShape> { new(corners.Select(q => q+from).ToArray()), new(corners.Select(q => q+_point).ToArray()) };
            for (int k=0;k<4;k++)
            {
                var a=corners[k]; var b=corners[(k+1)%4];
                shapes.Add(new([a+from,b+from,b+_point,a+_point]));
            }
            Emit(new(default, shapes.ToArray(), _clear));
        }
        else throw new InvalidDataException($"不支持沿路径绘制光圈 D{_tool}。");
    }

    private void EndContour()
    {
        if (_contour.Count >= 3) Emit(new(default, [new(_contour.ToArray())], _clear));
        _contour.Clear();
    }

    internal static PcbPoint[] Arc(PcbPoint from, PcbPoint to, PcbPoint offset, bool clockwise, bool single)
    {
        double radius = offset.Length;
        if (!(radius > 0 && radius < 1_000_000)) throw new InvalidDataException("圆弧半径无效。");
        double best = double.MaxValue, angle = 0, sweep = 0;
        PcbPoint center = default;
        foreach (var sign in single ? new[] { (1,1), (1,-1), (-1,1), (-1,-1) } : [(1,1)])
        {
            var c = from + new PcbPoint(offset.X*sign.Item1, offset.Y*sign.Item2);
            double start = Math.Atan2(from.Y-c.Y, from.X-c.X);
            double turn = Math.Atan2(to.Y-c.Y, to.X-c.X) - start;
            if (clockwise && turn >= 0) turn -= Math.Tau;
            if (!clockwise && turn <= 0) turn += Math.Tau;
            if (single && Math.Abs(turn) > Math.PI/2+.01) continue;
            double error = Math.Abs((to-c).Length-radius);
            if (error < best) (best, angle, sweep, center) = (error, start, turn, c);
        }
        if (best > Math.Max(.05,radius*.01)) throw new InvalidDataException("圆弧终点与半径不符。");
        int n = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep)*Math.Sqrt(radius/.008)), 4, 4096);
        var result = new PcbPoint[n+1];
        result[0]=from; result[n]=to;
        for (int k=1;k<n;k++)
        {
            var (sin,cos)=Math.SinCos(angle+sweep*k/n);
            result[k]=center+new PcbPoint(cos,sin)*radius;
        }
        return result;
    }
}
