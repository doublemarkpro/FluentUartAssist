using System.Text.RegularExpressions;
using static FluentUartAssist.Core.GerberAperture;

namespace FluentUartAssist.Core;

internal static class Excellon
{
    public static void Read(string source, GerberLayer layer, GerberBudget budget)
    {
        Dictionary<int, double> tools = [];
        PcbPoint current = default;
        bool router = false, cut = false, relative = false, padRight = false, declared = false;
        int tool = 0, digits = 2, fraction = 4;
        double unit = 25.4;
        var format = Regex.Match(source, @"(?i)FILE_FORMAT\s*=\s*(\d)[:.](\d)");
        using var reader = new StringReader(source);
        while (reader.ReadLine() is { } line)
        {
            budget.Spend(1);
            if (line.Length > 65536) throw new InvalidDataException("钻孔指令过长。");
            string s = line.Split(';', 2)[0].Trim().Replace(" ", "").ToUpperInvariant();
            if (s is "" or "%") continue;
            if (s.StartsWith("M30") || s == "M00") break;
            if (s.StartsWith("METRIC") || s.StartsWith("INCH") || s is "M71" or "M72")
            {
                bool metric = s.StartsWith("METRIC") || s == "M71";
                unit = metric ? 1 : 25.4;
                if (!declared || s.StartsWith("METRIC") || s.StartsWith("INCH"))
                {
                    // Excellon LZ retains leading zeros, the reverse of Gerber FS.
                    padRight = s.Contains(",LZ");
                    var zeros = Regex.Match(s, @"(0+)\.(0+)");
                    digits = zeros.Success ? zeros.Groups[1].Length : metric ? 3 : 2;
                    fraction = zeros.Success ? zeros.Groups[2].Length : metric ? 3 : 4;
                    if (format.Success)
                    {
                        digits = int.Parse(format.Groups[1].Value);
                        fraction = int.Parse(format.Groups[2].Value);
                    }
                    else if (!zeros.Success && source.Contains("X") && Regex.IsMatch(source, @"[XY][-+]?\d+(?=[XY\r\n])"))
                        layer.Warnings.Add($"钻孔整数坐标按 {digits}:{fraction} 解释，请核对对位。");
                }
                declared = true;
                continue;
            }
            var t = Regex.Match(s, @"^T(\d+)");
            if (t.Success)
            {
                tool = int.Parse(t.Groups[1].Value);
                var diam = Regex.Match(s, @"C([\d.]+)");
                if (diam.Success) tools[tool] = Number(diam.Groups[1].Value)*unit;
                continue;
            }
            if (s is "G91" or "ICI,ON") { relative = true; continue; }
            if (s is "G90" or "ICI,OFF") { relative = false; continue; }
            if (Regex.IsMatch(s, "^G0?5(?![0-9])")) router = cut = false;
            if (s is "M15") cut = true;
            if (s is "M16" or "M17") cut = false;
            bool move = Regex.IsMatch(s, "^G0?0(?![0-9])");
            if (move) router = true;
            if (!s.Contains('X') && !s.Contains('Y')) continue;
            if (s.StartsWith("R") || Regex.IsMatch(s, @"^G0?[23](?![0-9])"))
                throw new InvalidDataException("尚不支持钻孔重复或圆弧铣槽。");
            if (!tools.TryGetValue(tool, out double width) || !(width > 0))
                throw new InvalidDataException($"钻头 T{tool} 未指定直径。");
            PcbPoint ReadPair(string part)
            {
                double Axis(string key, double before)
                {
                    var match = Regex.Match(part, key + @"([-+]?[\d.]+)");
                    if (!match.Success) return before;
                    return (relative ? before : 0) + GerberParser.Coordinate(match.Groups[1].Value, digits, fraction, padRight, unit);
                }
                return new(Axis("X", current.X), Axis("Y", current.Y));
            }
            var slot = s.Split("G85", 2);
            var start = current;
            current = ReadPair(slot[0]);
            if (slot.Length == 2)
            {
                start = current;
                current = ReadPair(slot[1]);
            }
            else if (move || router && !cut) continue;
            if (router || slot.Length == 2) layer.Add(new(default, [new([start, current], width)]), budget);
            else layer.Add(new(current, [new([default], width)], Flash:true), budget);
        }
        if (!declared) layer.Warnings.Add("钻孔未声明单位，默认英寸。");
    }
}
