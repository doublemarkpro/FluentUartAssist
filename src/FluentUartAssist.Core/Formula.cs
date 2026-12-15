using System.Globalization;

namespace FluentUartAssist.Core;

// A closed grammar. Only the raw field value x, numeric literals and the listed operators are accepted.
public static class Formula
{
    public static Func<double, double> Compile(string text)
    {
        if (text == null || text.Length > 160) throw new ArgumentException("公式最多 160 字符。");
        if (string.IsNullOrWhiteSpace(text)) return x => x;
        int i = 0;
        void Skip() { while (i < text.Length && char.IsWhiteSpace(text[i])) i++; }
        bool Eat(string token)
        {
            Skip();
            if (!text.AsSpan(i).StartsWith(token, StringComparison.Ordinal)) return false;
            i += token.Length;
            return true;
        }
        ArgumentException Error() => new($"公式第 {i + 1} 位无效。仅支持 x、数值、括号、算术与位运算。");

        Func<double, double> Atom(int depth)
        {
            if (depth > 24) throw new ArgumentException("公式嵌套过深。");
            if (Eat("("))
            {
                var inner = Parse(1, depth + 1);
                if (!Eat(")")) throw Error();
                return inner;
            }
            if (Eat("-")) { var inner = Atom(depth + 1); return x => -inner(x); }
            if (Eat("+")) return Atom(depth + 1);
            if (Eat("~")) { var inner = Atom(depth + 1); return x => ~Integer(inner(x)); }
            if (Eat("x") || Eat("X")) return x => x;
            if (Eat("0x") || Eat("0X"))
            {
                int pos = i;
                while (i < text.Length && char.IsAsciiHexDigit(text[i])) i++;
                if (!ulong.TryParse(text.AsSpan(pos, i - pos), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out ulong result) || result > 9007199254740991) throw Error();
                return _ => result;
            }
            int start = i;
            while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
            if (!double.TryParse(text.AsSpan(start, i - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out double c) || !double.IsFinite(c)) throw Error();
            return _ => c;
        }
        Func<double, double> Parse(int min, int depth)
        {
            var left = Atom(depth);
            while (true)
            {
                Skip();
                if (i >= text.Length) break;
                int priority = text[i] switch { '|' => 1, '^' => 2, '&' => 3, '<' or '>' => 4,
                    '+' or '-' => 5, '*' or '/' or '%' => 6, _ => 0 };
                if (priority < min) break;
                char op = text[i++];
                if (priority == 4 && (i >= text.Length || text[i++] != op)) throw Error();
                var lhs = left;
                var rhs = Parse(priority + 1, depth + 1);
                left = x => Apply(op, lhs(x), rhs(x));
            }
            return left;
        }
        var compiled = Parse(1, 0);
        if (i != text.Length) throw Error();
        return compiled;
    }

    private static long Integer(double n) =>
        Math.Abs(n) <= 9007199254740991 && n == Math.Truncate(n) ? (long)n :
            throw new ArithmeticException("位运算需要精确整数");

    private static int Shift(double n) => n is >= 0 and <= 63 ? (int)Integer(n) : throw new ArithmeticException("移位超出范围");

    private static double Apply(char op, double a, double b)
    {
        double v = op switch
        {
            '+' => a + b, '-' => a - b, '*' => a * b, '/' => a / b, '%' => a % b,
            '<' => Integer(a) << Shift(b), '>' => Integer(a) >> Shift(b),
            '&' => Integer(a) & Integer(b), '^' => Integer(a) ^ Integer(b), '|' => Integer(a) | Integer(b),
            _ => throw new ArgumentException("未知运算符。")
        };
        return double.IsFinite(v) ? v : throw new ArithmeticException("除零或溢出");
    }
}
