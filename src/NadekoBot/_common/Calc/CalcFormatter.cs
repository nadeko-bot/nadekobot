using System.Globalization;
using System.Text;

namespace NadekoBot.Common.Calc;

public static class CalcFormatter
{
    private const int SIGNIFICANT_DIGITS = 15;
    private const double SCIENTIFIC_ABOVE = 1e15;
    private const double SCIENTIFIC_BELOW = 1e-6;
    private const int MAX_DENOMINATOR = 10_000;
    private const int MAX_DECIMALS = 28;
    private const string SCIENTIFIC_FORMAT = "0.##############E+0";

    private const int PREC_UNARY = 7;
    private const int PREC_POW = 8;
    private const int PREC_POSTFIX = 9;
    private const int PREC_ATOM = 10;

    private static readonly string[] _fixedFormats = BuildFixedFormats();

    private static string[] BuildFixedFormats()
    {
        var formats = new string[MAX_DECIMALS + 1];
        formats[0] = "0";
        for (var i = 1; i < formats.Length; i++)
            formats[i] = "0." + new string('#', i);

        return formats;
    }

    // Invariant digits without group separators, so a member can paste the result back.
    // rounded is true when the text does not show the exact value.
    public static string FormatValue(in CalcValue v, out bool rounded)
    {
        var inv = CultureInfo.InvariantCulture;
        rounded = false;
        if (v.IsExact)
        {
            var d = v.Dec;
            if (decimal.Truncate(d) == d)
                return d.ToString("0", inv);

            rounded = true;
            if (v.TrySnapWhole(out var w))
                return w.ToString("0", inv);

            var abs = Math.Abs((double)d);
            if (abs is >= SCIENTIFIC_ABOVE or < SCIENTIFIC_BELOW)
                return Scientific((double)d);

            var decimals = Math.Clamp(SIGNIFICANT_DIGITS - 1 - (int)Math.Floor(Math.Log10(abs)), 0, MAX_DECIMALS);
            var r = decimal.Round(d, decimals, MidpointRounding.AwayFromZero);
            rounded = r != d;
            return r.ToString(_fixedFormats[decimals], inv);
        }

        var x = v.Dbl;
        if (x == 0)
            return "0";

        rounded = true;
        var ax = Math.Abs(x);
        if (ax < SCIENTIFIC_ABOVE && v.TrySnapWhole(out var wd))
            return wd.ToString("0", inv);

        if (ax is >= SCIENTIFIC_ABOVE or < SCIENTIFIC_BELOW)
            return Scientific(x);

        var dec = Math.Clamp(SIGNIFICANT_DIGITS - 1 - (int)Math.Floor(Math.Log10(ax)), 0, MAX_DECIMALS);
        return x.ToString(_fixedFormats[dec], inv);
    }

    private static string Scientific(double x)
    {
        var s = x.ToString(SCIENTIFIC_FORMAT, CultureInfo.InvariantCulture);
        var e = s.IndexOf('E', StringComparison.Ordinal);
        var exp = int.Parse(s.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return $"{s[..e]} × 10^{exp.ToString(CultureInfo.InvariantCulture)}";
    }

    // A simple fraction which equals the exact value: 1/3 for 0.333...
    public static string? Fraction(in CalcValue v)
    {
        if (!v.IsExact || v.TrySnapWhole(out _) || Math.Abs(v.Dec) >= (decimal)SCIENTIFIC_ABOVE)
            return null;

        var x = Math.Abs(v.Dec);
        var tolerance = Math.Max(1m, x) * 1e-20m;
        decimal h0 = 0, h1 = 1, k0 = 1, k1 = 0;
        var y = x;
        for (var i = 0; i < 64; i++)
        {
            var a = decimal.Floor(y);
            if (k1 != 0 && a > MAX_DENOMINATOR)
                return null;

            var h2 = a * h1 + h0;
            var k2 = a * k1 + k0;
            if (k2 > MAX_DENOMINATOR)
                return null;

            if (Math.Abs(h2 / k2 - x) <= tolerance)
            {
                if (k2 == 1)
                    return null;

                var sign = v.Dec < 0 ? "-" : string.Empty;
                return $"{sign}{h2.ToString("0", CultureInfo.InvariantCulture)}/{k2.ToString("0", CultureInfo.InvariantCulture)}";
            }

            var frac = y - a;
            if (frac == 0)
                return null;

            y = 1 / frac;
            (h0, h1, k0, k1) = (h1, h2, k1, k2);
        }

        return null;
    }

    public static (string Hex, string Bin)? Bases(in CalcValue v)
    {
        if (!v.TrySnapWhole(out var w) || Math.Abs(w) > ulong.MaxValue)
            return null;

        var sign = w < 0 ? "-" : string.Empty;
        var mag = (ulong)Math.Abs(w);
        return ($"{sign}0x{mag.ToString("X", CultureInfo.InvariantCulture)}", $"{sign}0b{ToBinary(mag)}");
    }

    private static string ToBinary(ulong v)
    {
        if (v == 0)
            return "0";

        Span<char> buf = stackalloc char[64];
        var i = buf.Length;
        while (v != 0)
        {
            buf[--i] = (char)('0' + (int)(v & 1));
            v >>= 1;
        }

        return new string(buf[i..]);
    }

    // The input as the parser read it: each multiplication as ×, parentheses only where precedence needs them.
    public static string Echo(ReadOnlySpan<char> input, ReadOnlySpan<CalcOp> ops)
    {
        var stack = new List<(string Text, int Prec)>(ops.Length);
        foreach (ref readonly var op in ops)
        {
            switch (op.Code)
            {
                case CalcOpCode.Const or CalcOpCode.Balance or CalcOpCode.Half or CalcOpCode.BalancePercent:
                    stack.Add((Atom(input.Slice(op.Pos, op.Len)), PREC_ATOM));
                    break;
                case CalcOpCode.Neg or CalcOpCode.BitNot:
                {
                    var a = Pop(stack);
                    var sign = op.Code == CalcOpCode.Neg ? "-" : "~";
                    stack.Add((sign + Wrap(a, a.Prec < PREC_UNARY), PREC_UNARY));
                    break;
                }
                case CalcOpCode.Fact or CalcOpCode.Percent or CalcOpCode.Deg:
                {
                    var a = Pop(stack);
                    var sym = op.Code switch
                    {
                        CalcOpCode.Fact => "!",
                        CalcOpCode.Percent => "%",
                        _ => "°"
                    };
                    stack.Add((Wrap(a, a.Prec < PREC_POSTFIX) + sym, PREC_POSTFIX));
                    break;
                }
                case CalcOpCode.Call:
                {
                    var start = stack.Count - op.Argc;
                    var sb = new StringBuilder();
                    sb.Append(Atom(input.Slice(op.Pos, op.Len))).Append('(');
                    for (var i = start; i < stack.Count; i++)
                    {
                        if (i > start)
                            sb.Append(", ");

                        sb.Append(stack[i].Text);
                    }

                    sb.Append(')');
                    stack.RemoveRange(start, op.Argc);
                    stack.Add((sb.ToString(), PREC_ATOM));
                    break;
                }
                default:
                {
                    var b = Pop(stack);
                    var a = Pop(stack);
                    var (sym, prec) = BinaryInfo(op.Code);
                    var rightAssoc = op.Code == CalcOpCode.Pow;
                    var left = Wrap(a, rightAssoc ? a.Prec <= prec : a.Prec < prec);
                    var right = Wrap(b, rightAssoc ? b.Prec < prec : b.Prec <= prec);
                    stack.Add((left + sym + right, prec));
                    break;
                }
            }
        }

        return stack.Count == 0 ? string.Empty : stack[^1].Text;
    }

    private static (string Text, int Prec) Pop(List<(string Text, int Prec)> stack)
    {
        var item = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return item;
    }

    private static string Wrap((string Text, int Prec) item, bool parens)
        => parens ? "(" + item.Text + ")" : item.Text;

    // names are lower case, numbers stay as typed
    private static string Atom(ReadOnlySpan<char> text)
        => text.Length > 0 && !char.IsAsciiDigit(text[0]) && text[0] != '.'
            ? text.ToString().ToLowerInvariant()
            : text.ToString();

    private static (string Sym, int Prec) BinaryInfo(CalcOpCode code)
        => code switch
        {
            CalcOpCode.Or => (" | ", 1),
            CalcOpCode.Xor => (" xor ", 2),
            CalcOpCode.And => (" & ", 3),
            CalcOpCode.Shl => (" << ", 4),
            CalcOpCode.Shr => (" >> ", 4),
            CalcOpCode.Add or CalcOpCode.AddPercent => (" + ", 5),
            CalcOpCode.Sub or CalcOpCode.SubPercent => (" - ", 5),
            CalcOpCode.Mul => (" × ", 6),
            CalcOpCode.Div => (" / ", 6),
            CalcOpCode.Mod => (" mod ", 6),
            CalcOpCode.Of => (" of ", 6),
            _ => ("^", PREC_POW)
        };

    // The input with ^ under the error. Backticks would end the code block.
    public static string Marker(string input, int pos, int len)
    {
        var sb = new StringBuilder(input.Length + pos + len + 16);
        sb.Append("```\n");
        foreach (var c in input)
            sb.Append(c == '`' ? '\'' : char.IsControl(c) ? ' ' : c);

        sb.Append('\n').Append(' ', pos).Append('^', Math.Max(1, len)).Append("\n```");
        return sb.ToString();
    }
}
