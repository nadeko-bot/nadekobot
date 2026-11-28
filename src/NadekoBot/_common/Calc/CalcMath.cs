using System.Numerics;

namespace NadekoBot.Common.Calc;

// Exact decimal math which falls back to double on overflow or on loss of precision.
public static class CalcMath
{
    public const double DECIMAL_LIMIT = 7.9e28;

    // Below this a decimal keeps fewer than 15 significant digits, so the value becomes a double.
    public const double TINY_DOUBLE = 1e-13;
    private const decimal TINY = 1e-13m;

    public const int MAX_FACTORIAL = 170;
    private const int MAX_EXACT_FACTORIAL = 27;
    public const int MAX_NCR = 10_000;
    public const int MAX_SHIFT = 63;
    public const int MAX_ROUND_DIGITS = 15;
    private const long MAX_EXACT_EXPONENT = 1_000_000_000;
    private const double DEG_TO_RAD = Math.PI / 180;
    private const double RAD_TO_DEG = 180 / Math.PI;

    private static readonly BigInteger _maxDecimal = new(decimal.MaxValue);
    private static readonly Int128 _maxDecimalInt = (Int128)decimal.MaxValue;

    public static CalcErrorKind Unary(CalcOpCode code, CalcValue a, out CalcValue r)
    {
        switch (code)
        {
            case CalcOpCode.Neg:
                return a.IsExact ? Ok(CalcValue.Exact(-a.Dec), out r) : FromDouble(-a.Dbl, out r);
            case CalcOpCode.BitNot:
            {
                r = default;
                var k = TryLong(a, out var l);
                return k == CalcErrorKind.None ? Ok(CalcValue.Exact(~l), out r) : k;
            }
            case CalcOpCode.Fact:
                return Factorial(a, out r);
            case CalcOpCode.Percent:
                return Div(a, CalcValue.Exact(100m), out r);
            case CalcOpCode.Deg:
                return FromDouble(a.AsDouble * DEG_TO_RAD, out r);
            default:
                r = default;
                return CalcErrorKind.Syntax;
        }
    }

    public static CalcErrorKind Binary(CalcOpCode code, CalcValue a, CalcValue b, out CalcValue r)
    {
        switch (code)
        {
            case CalcOpCode.Add:
                return Add(a, b, out r);
            case CalcOpCode.Sub:
                return Add(a, Negate(b), out r);
            case CalcOpCode.Mul or CalcOpCode.Of:
                return Mul(a, b, out r);
            case CalcOpCode.Div:
                return Div(a, b, out r);
            case CalcOpCode.Mod:
                return Mod(a, b, out r);
            case CalcOpCode.Pow:
                return Pow(a, b, out r);
            case CalcOpCode.AddPercent or CalcOpCode.SubPercent:
            {
                var k = Mul(a, b, out var part);
                if (k != CalcErrorKind.None)
                {
                    r = default;
                    return k;
                }

                return Add(a, code == CalcOpCode.AddPercent ? part : Negate(part), out r);
            }
            case CalcOpCode.And or CalcOpCode.Or or CalcOpCode.Xor:
            {
                r = default;
                var k = TryLong(a, out var x);
                if (k != CalcErrorKind.None)
                    return k;

                k = TryLong(b, out var y);
                if (k != CalcErrorKind.None)
                    return k;

                return Ok(CalcValue.Exact(code switch
                    {
                        CalcOpCode.And => x & y,
                        CalcOpCode.Or => x | y,
                        _ => x ^ y
                    }),
                    out r);
            }
            case CalcOpCode.Shl or CalcOpCode.Shr:
                return Shift(code, a, b, out r);
            default:
                r = default;
                return CalcErrorKind.Syntax;
        }
    }

    public static CalcErrorKind Call(CalcFunc func, ReadOnlySpan<CalcValue> args, out CalcValue r)
    {
        r = default;
        var x = args[0];
        switch (func)
        {
            case CalcFunc.Sqrt:
                return x.IsNegative ? CalcErrorKind.Domain : FromDouble(Math.Sqrt(x.AsDouble), out r);
            case CalcFunc.Cbrt:
                return FromDouble(Math.Cbrt(x.AsDouble), out r);
            case CalcFunc.Root:
                return Root(x.AsDouble, args[1].AsDouble, out r);
            case CalcFunc.Pow:
                return Pow(x, args[1], out r);
            case CalcFunc.Exp:
                return FromDouble(Math.Exp(x.AsDouble), out r);
            case CalcFunc.Ln:
                return Log(x.AsDouble, Math.E, out r);
            case CalcFunc.Log:
                return Log(x.AsDouble, args.Length > 1 ? args[1].AsDouble : 10d, out r);
            case CalcFunc.Log2:
                return Log(x.AsDouble, 2d, out r);
            case CalcFunc.Log10:
                return Log(x.AsDouble, 10d, out r);
            case CalcFunc.Abs:
                return x.IsExact ? Ok(CalcValue.Exact(Math.Abs(x.Dec)), out r) : FromDouble(Math.Abs(x.Dbl), out r);
            case CalcFunc.Sign:
                return Ok(CalcValue.Exact(x.IsExact ? Math.Sign(x.Dec) : Math.Sign(x.Dbl)), out r);
            case CalcFunc.Round:
                return Round(x, args.Length > 1 ? args[1] : CalcValue.Exact(0m), out r);
            case CalcFunc.Floor:
                return x.IsExact
                    ? Ok(CalcValue.Exact(decimal.Floor(x.Dec)), out r)
                    : FromDouble(Math.Floor(x.Dbl), out r);
            case CalcFunc.Ceil:
                return x.IsExact
                    ? Ok(CalcValue.Exact(decimal.Ceiling(x.Dec)), out r)
                    : FromDouble(Math.Ceiling(x.Dbl), out r);
            case CalcFunc.Trunc:
                return x.IsExact
                    ? Ok(CalcValue.Exact(decimal.Truncate(x.Dec)), out r)
                    : FromDouble(Math.Truncate(x.Dbl), out r);
            case CalcFunc.Min or CalcFunc.Max:
            {
                var best = x;
                for (var i = 1; i < args.Length; i++)
                {
                    var c = Compare(args[i], best);
                    if (func == CalcFunc.Min ? c < 0 : c > 0)
                        best = args[i];
                }

                return Ok(best, out r);
            }
            case CalcFunc.Sin:
                return FromDouble(Math.Sin(x.AsDouble), out r);
            case CalcFunc.Cos:
                return FromDouble(Math.Cos(x.AsDouble), out r);
            case CalcFunc.Tan:
                return FromDouble(Math.Tan(x.AsDouble), out r);
            case CalcFunc.Asin:
                return FromDouble(Math.Asin(x.AsDouble), out r);
            case CalcFunc.Acos:
                return FromDouble(Math.Acos(x.AsDouble), out r);
            case CalcFunc.Atan:
                return FromDouble(Math.Atan(x.AsDouble), out r);
            case CalcFunc.Atan2:
                return FromDouble(Math.Atan2(x.AsDouble, args[1].AsDouble), out r);
            case CalcFunc.Sinh:
                return FromDouble(Math.Sinh(x.AsDouble), out r);
            case CalcFunc.Cosh:
                return FromDouble(Math.Cosh(x.AsDouble), out r);
            case CalcFunc.Tanh:
                return FromDouble(Math.Tanh(x.AsDouble), out r);
            case CalcFunc.Degrees:
                return FromDouble(x.AsDouble * RAD_TO_DEG, out r);
            case CalcFunc.Radians:
                return FromDouble(x.AsDouble * DEG_TO_RAD, out r);
            case CalcFunc.Gcd:
                return Gcd(args, out r);
            case CalcFunc.Lcm:
                return Lcm(args, out r);
            case CalcFunc.Ncr or CalcFunc.Npr:
                return Combinatorics(func == CalcFunc.Ncr, x, args[1], out r);
            default:
                return CalcErrorKind.Syntax;
        }
    }

    public static CalcErrorKind FromDouble(double d, out CalcValue r)
    {
        r = default;
        if (double.IsNaN(d))
            return CalcErrorKind.Domain;

        if (double.IsInfinity(d))
            return CalcErrorKind.TooLarge;

        r = CalcValue.Approx(d);
        return CalcErrorKind.None;
    }

    private static CalcErrorKind Ok(CalcValue v, out CalcValue r)
    {
        r = v;
        return CalcErrorKind.None;
    }

    private static CalcValue Negate(CalcValue v)
        => v.IsExact ? CalcValue.Exact(-v.Dec) : CalcValue.Approx(-v.Dbl);

    private static bool LostPrecision(decimal r, bool operandsNonZero)
        => r == 0 ? operandsNonZero : Math.Abs(r) < TINY;

    private static CalcErrorKind Add(CalcValue a, CalcValue b, out CalcValue r)
    {
        if (a.IsExact && b.IsExact && TryAdd(a.Dec, b.Dec, out var s))
            return Ok(CalcValue.Exact(s), out r);

        return FromDouble(a.AsDouble + b.AsDouble, out r);
    }

    private static CalcErrorKind Mul(CalcValue a, CalcValue b, out CalcValue r)
    {
        if (a.IsExact && b.IsExact && TryMul(a.Dec, b.Dec, out var m) && !LostPrecision(m, a.Dec != 0 && b.Dec != 0))
            return Ok(CalcValue.Exact(m), out r);

        return FromDouble(a.AsDouble * b.AsDouble, out r);
    }

    private static CalcErrorKind Div(CalcValue a, CalcValue b, out CalcValue r)
    {
        r = default;
        if (b.IsExact ? b.Dec == 0 : b.Dbl == 0)
            return CalcErrorKind.DivideByZero;

        if (a.IsExact && b.IsExact && TryDiv(a.Dec, b.Dec, out var q) && !LostPrecision(q, a.Dec != 0))
            return Ok(CalcValue.Exact(q), out r);

        return FromDouble(a.AsDouble / b.AsDouble, out r);
    }

    // The result takes the sign of the divisor: -7 mod 3 is 2.
    private static CalcErrorKind Mod(CalcValue a, CalcValue b, out CalcValue r)
    {
        r = default;
        if (b.IsExact ? b.Dec == 0 : b.Dbl == 0)
            return CalcErrorKind.DivideByZero;

        if (a.IsExact && b.IsExact)
        {
            var m = a.Dec % b.Dec;
            if (m != 0 && (m < 0) != (b.Dec < 0))
                m += b.Dec;

            return Ok(CalcValue.Exact(m), out r);
        }

        var x = a.AsDouble;
        var y = b.AsDouble;
        var d = x % y;
        if (d != 0 && (d < 0) != (y < 0))
            d += y;

        return FromDouble(d, out r);
    }

    private static CalcErrorKind Pow(CalcValue a, CalcValue b, out CalcValue r)
    {
        r = default;
        if (a.IsExact && b.IsExact && decimal.Truncate(b.Dec) == b.Dec && Math.Abs(b.Dec) <= MAX_EXACT_EXPONENT)
        {
            var n = (long)b.Dec;
            if (a.Dec == 0 && n < 0)
                return CalcErrorKind.DivideByZero;

            if (TryPowExact(a.Dec, Math.Abs(n), out var p))
            {
                if (n >= 0 && !LostPrecision(p, a.Dec != 0))
                    return Ok(CalcValue.Exact(p), out r);

                if (n < 0 && TryDiv(1m, p, out var inv) && !LostPrecision(inv, true))
                    return Ok(CalcValue.Exact(inv), out r);
            }
        }

        var bx = a.AsDouble;
        var ex = b.AsDouble;
        if (bx == 0 && ex < 0)
            return CalcErrorKind.DivideByZero;

        return FromDouble(Math.Pow(bx, ex), out r);
    }

    private static bool TryPowExact(decimal x, long n, out decimal result)
    {
        result = 1m;
        var square = x;
        while (n > 0)
        {
            if ((n & 1) == 1 && !TryMul(result, square, out result))
                return false;

            n >>= 1;
            if (n > 0 && !TryMul(square, square, out square))
                return false;
        }

        return true;
    }

    // Below DECIMAL_LIMIT the double estimate proves that the decimal op cannot overflow; above it the value becomes a double.
    private static bool TryAdd(decimal a, decimal b, out decimal r)
    {
        var ok = Math.Abs((double)a + (double)b) < DECIMAL_LIMIT;
        r = ok ? a + b : 0;
        return ok;
    }

    private static bool TryMul(decimal a, decimal b, out decimal r)
    {
        var ok = Math.Abs((double)a * (double)b) < DECIMAL_LIMIT;
        r = ok ? a * b : 0;
        return ok;
    }

    private static bool TryDiv(decimal a, decimal b, out decimal r)
    {
        var ok = Math.Abs((double)a / (double)b) < DECIMAL_LIMIT;
        r = ok ? a / b : 0;
        return ok;
    }

    private static CalcErrorKind Root(double x, double n, out CalcValue r)
    {
        r = default;
        if (n == 0)
            return CalcErrorKind.Domain;

        if (x >= 0)
            return FromDouble(Math.Pow(x, 1 / n), out r);

        // an odd root of a negative number is negative: root(-8, 3) is -2
        if (Math.Truncate(n) != n || Math.Abs(n % 2) != 1)
            return CalcErrorKind.Domain;

        return FromDouble(-Math.Pow(-x, 1 / n), out r);
    }

    private static CalcErrorKind Log(double x, double b, out CalcValue r)
    {
        r = default;
        if (!(x > 0) || !(b > 0) || b == 1)
            return CalcErrorKind.Domain;

        double v;
        if (b == 10)
            v = Math.Log10(x);
        else if (b == 2)
            v = Math.Log2(x);
        else if (b == Math.E)
            v = Math.Log(x);
        else
            v = Math.Log(x) / Math.Log(b);

        return FromDouble(v, out r);
    }

    private static CalcErrorKind Round(CalcValue x, CalcValue digits, out CalcValue r)
    {
        r = default;
        if (!digits.TrySnapWhole(out var dw) || dw < 0 || dw > MAX_ROUND_DIGITS)
            return CalcErrorKind.Domain;

        var d = (int)dw;
        if (x.IsExact)
            return Ok(CalcValue.Exact(decimal.Round(x.Dec, d, MidpointRounding.AwayFromZero)), out r);

        return FromDouble(Math.Round(x.Dbl, d, MidpointRounding.AwayFromZero), out r);
    }

    private static int Compare(CalcValue a, CalcValue b)
        => a.IsExact && b.IsExact ? a.Dec.CompareTo(b.Dec) : a.AsDouble.CompareTo(b.AsDouble);

    private static CalcErrorKind TryWhole(CalcValue v, out decimal w)
    {
        if (v.TrySnapWhole(out w))
            return CalcErrorKind.None;

        return !v.IsExact && Math.Abs(v.Dbl) >= DECIMAL_LIMIT
            ? CalcErrorKind.TooLarge
            : CalcErrorKind.NotInteger;
    }

    private static CalcErrorKind TryLong(CalcValue v, out long l)
    {
        l = 0;
        var k = TryWhole(v, out var w);
        if (k != CalcErrorKind.None)
            return k;

        if (w < long.MinValue || w > long.MaxValue)
            return CalcErrorKind.TooLarge;

        l = (long)w;
        return CalcErrorKind.None;
    }

    private static CalcErrorKind Shift(CalcOpCode code, CalcValue a, CalcValue b, out CalcValue r)
    {
        r = default;
        var k = TryLong(a, out var x);
        if (k != CalcErrorKind.None)
            return k;

        if (TryLong(b, out var n) != CalcErrorKind.None || n < 0 || n > MAX_SHIFT)
            return CalcErrorKind.Domain;

        if (code == CalcOpCode.Shr)
            return Ok(CalcValue.Exact(x >> (int)n), out r);

        // a << n is a * 2^n, so a shift never wraps to a negative number
        return Mul(CalcValue.Exact(x), CalcValue.Exact(1UL << (int)n), out r);
    }

    private static CalcErrorKind Factorial(CalcValue a, out CalcValue r)
    {
        r = default;
        var k = TryWhole(a, out var w);
        if (k != CalcErrorKind.None)
            return k;

        if (w < 0)
            return CalcErrorKind.Domain;

        if (w > MAX_FACTORIAL)
            return CalcErrorKind.TooLarge;

        var n = (int)w;
        if (n <= MAX_EXACT_FACTORIAL)
        {
            var f = 1m;
            for (var i = 2; i <= n; i++)
                f *= i;

            return Ok(CalcValue.Exact(f), out r);
        }

        var fd = 1d;
        for (var i = 2; i <= n; i++)
            fd *= i;

        return FromDouble(fd, out r);
    }

    private static CalcErrorKind Combinatorics(bool choose, CalcValue nv, CalcValue kv, out CalcValue r)
    {
        r = default;
        var e = TryWhole(nv, out var nw);
        if (e != CalcErrorKind.None)
            return e;

        e = TryWhole(kv, out var kw);
        if (e != CalcErrorKind.None)
            return e;

        if (nw < 0 || kw < 0)
            return CalcErrorKind.Domain;

        if (nw > MAX_NCR)
            return CalcErrorKind.TooLarge;

        var n = (int)nw;
        if (kw > n)
            return Ok(CalcValue.Exact(0m), out r);

        var k = (int)kw;
        if (choose)
            k = Math.Min(k, n - k);

        // For ncr, c * (n-k+i) / i stays whole at each step. The product can pass the decimal range while the
        // result still fits, so it runs in Int128: at most decimal.MaxValue * MAX_NCR, far below Int128.MaxValue.
        Int128 exact = 1;
        var i = 1;
        while (i <= k && exact <= _maxDecimalInt)
        {
            exact *= n - k + i;
            if (choose)
                exact /= i;

            i++;
        }

        if (exact <= _maxDecimalInt)
            return Ok(CalcValue.Exact((decimal)exact), out r);

        var approx = (double)exact;
        for (; i <= k; i++)
        {
            approx = choose ? approx * (n - k + i) / i : approx * (n - k + i);
            if (double.IsInfinity(approx))
                return CalcErrorKind.TooLarge;
        }

        return FromDouble(approx, out r);
    }

    private static CalcErrorKind Gcd(ReadOnlySpan<CalcValue> args, out CalcValue r)
    {
        r = default;
        var acc = 0m;
        foreach (var arg in args)
        {
            var k = TryWhole(arg, out var w);
            if (k != CalcErrorKind.None)
                return k;

            acc = Gcd(acc, Math.Abs(w));
        }

        return Ok(CalcValue.Exact(acc), out r);
    }

    // BigInteger keeps the lcm exact past the decimal range, so each further argument still divides by the right gcd.
    private static CalcErrorKind Lcm(ReadOnlySpan<CalcValue> args, out CalcValue r)
    {
        r = default;
        var acc = BigInteger.One;
        foreach (var arg in args)
        {
            var k = TryWhole(arg, out var w);
            if (k != CalcErrorKind.None)
                return k;

            if (w == 0)
                return Ok(CalcValue.Exact(0m), out r);

            var bw = BigInteger.Abs(new BigInteger(w));
            acc = acc / BigInteger.GreatestCommonDivisor(acc, bw) * bw;
        }

        return acc <= _maxDecimal ? Ok(CalcValue.Exact((decimal)acc), out r) : FromDouble((double)acc, out r);
    }

    private static decimal Gcd(decimal a, decimal b)
    {
        while (b != 0)
            (a, b) = (b, a % b);

        return a;
    }
}
