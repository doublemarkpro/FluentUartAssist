using System.Globalization;

namespace FluentUartAssist.Core;

internal static class GerberAperture
{
    internal static double Number(string s) => double.Parse(s, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    private static PcbPoint[] Rectangle(double w, double h) =>
        [new(-w/2, -h/2), new(w/2, -h/2), new(w/2, h/2), new(-w/2, h/2)];

    private static PcbPoint[] Polygon(double diameter, int count, double angle)
    {
        if (count is < 3 or > 1024) throw new InvalidDataException("无效的多边形边数。");
        return Enumerable.Range(0, count).Select(i => new PcbPoint(diameter / 2, 0).Rotate(angle + i * 360.0 / count)).ToArray();
    }

    internal static PcbShape[] Define(string type, double[] p, double unit, string[]? macro, GerberBudget budget)
    {
        if (macro != null) return Expand(macro, p, unit, budget);
        if (p.Length == 0 || type is "R" or "O" or "P" && p.Length < 2) throw new InvalidDataException("光圈参数不足。");
        double w = p[0] * unit, h = p.ElementAtOrDefault(1) * unit;
        PcbPoint d = new(Math.Max(0, w-h)/2, Math.Max(0, h-w)/2);
        PcbShape body = type switch
        {
            "C" => new([default], w),
            "R" => new(Rectangle(w, h)),
            "O" => new([d, d * -1], Math.Min(w, h)),
            "P" => new(Polygon(w, (int)p[1], p.ElementAtOrDefault(2))),
            _ => throw new InvalidDataException("未定义光圈宏 " + type)
        };
        int hole = type == "P" ? 3 : type == "C" ? 1 : 2;
        if (hole >= p.Length || p[hole] <= 0) return [body];
        return [body, p.Length > hole + 1 ? new(Rectangle(p[hole]*unit, p[hole+1]*unit), 0, true) : new([default], p[hole]*unit, true)];
    }

    private static PcbShape[] Expand(string[] macro, double[] args, double unit, GerberBudget budget)
    {
        Dictionary<int, double> vars = [];
        for (int i = 0; i < args.Length; i++) vars[i + 1] = args[i];
        List<PcbShape> shapes = [];
        foreach (var command in macro)
        {
            if (command.Length == 0 || command[0] == '0') continue;
            budget.Spend(command.Length);
            if (command[0] == '$')
            {
                int eq = command.IndexOf('=');
                if (eq < 2) throw new InvalidDataException("光圈宏变量错误。");
                vars[int.Parse(command[1..eq])] = new Expression(command[(eq+1)..], vars).Value();
                continue;
            }
            var p = command.Split(',').Select(s => new Expression(s, vars).Value()).ToArray();
            int code = (int)p[0];
            double rotation = code == 1 && p.Length == 5 ? 0 : p[^1];
            PcbPoint At(int i) => new(p[i], p[i+1]);
            void Add(PcbPoint[] points, double width = 0, bool? clear = null)
            {
                shapes.Add(new(points.Select(q => q.Rotate(rotation)*unit).ToArray(), width*unit, clear ?? p[1] == 0));
            }
            try
            {
                switch (code)
                {
                    case 1: Add([At(3)], p[2]); break;
                    case 2 or 20:
                        var a = At(3); var b = At(5); var v = b-a;
                        var n = new PcbPoint(-v.Y, v.X) * (p[2]/(2*Math.Max(v.Length, 1e-12)));
                        Add([a-n, a+n, b+n, b-n]);
                        break;
                    case 21 or 22:
                        var center = At(4) + (code == 22 ? At(2)*.5 : default);
                        Add(Rectangle(p[2],p[3]).Select(x => x+center).ToArray());
                        break;
                    case 4:
                        if (p[2] is < 3 or > 5000 || p.Length != 6 + (int)p[2]*2) throw new InvalidDataException("宏轮廓点数错误。");
                        Add(Enumerable.Range(0, (int)p[2]).Select(i => At(3+2*i)).ToArray());
                        break;
                    case 5: Add(Polygon(p[5], (int)p[2], 0).Select(x => x+At(3)).ToArray()); break;
                    case 7:
                        // Thermal relief: cut the annulus along both axes through its centre.
                        Add([At(1)], p[3], false);
                        Add([At(1)], p[4], true);
                        Add(Rectangle(p[3], p[5]).Select(x => x+At(1)).ToArray(), 0, true);
                        Add(Rectangle(p[5], p[3]).Select(x => x+At(1)).ToArray(), 0, true);
                        break;
                    default: throw new InvalidDataException($"暂不支持宏图元 {code}。");
                }
            }
            catch (IndexOutOfRangeException) { throw new InvalidDataException("宏图元参数不足。"); }
            if (shapes.Count > 512) throw new InvalidDataException("宏图元过多。");
        }
        if (shapes.Count == 0) throw new InvalidDataException("光圈宏为空。");
        return shapes.ToArray();
    }

    // Restricted arithmetic only, with bounded recursion for nested parentheses.
    private sealed class Expression(string source, Dictionary<int, double> vars)
    {
        private int _i;
        private char Next => _i < source.Length ? source[_i] : '\0';
        public double Value()
        {
            double v = Sum(0);
            if (_i != source.Length || !double.IsFinite(v)) throw new InvalidDataException("光圈宏表达式无效。");
            return v;
        }
        private double Sum(int depth)
        {
            double v = Product(depth);
            while (Next is '+' or '-') v += (source[_i++] == '+' ? 1 : -1) * Product(depth);
            return v;
        }
        private double Product(int depth)
        {
            double v = Factor(depth);
            while (Next is 'x' or 'X' or '/')
            {
                char op = source[_i++];
                double b = Factor(depth);
                v = op == '/' ? v/b : v*b;
            }
            return v;
        }
        private double Factor(int depth)
        {
            if (depth > 32) throw new InvalidDataException("光圈宏嵌套过深。");
            int sign = 1;
            if (Next is '+' or '-') sign = source[_i++] == '-' ? -1 : 1;
            if (Next == '(')
            {
                _i++;
                double v = Sum(depth+1);
                if (Next != ')') throw new InvalidDataException("光圈宏括号未闭合。");
                _i++;
                return sign*v;
            }
            bool variable = Next == '$';
            if (variable) _i++;
            int start = _i;
            while (char.IsAsciiDigit(Next) || Next == '.') _i++;
            var n = source[start.._i];
            return sign * (variable ? vars.GetValueOrDefault(int.Parse(n)) : Number(n));
        }
    }
}
