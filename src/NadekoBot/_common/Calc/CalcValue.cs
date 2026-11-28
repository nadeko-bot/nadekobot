using System.Numerics;

namespace NadekoBot.Common.Calc;

// An exact decimal while the math allows it, else a double.
public readonly struct CalcValue
{
    private const int SNAP_ULPS = 16;

    public readonly decimal Dec;
    public readonly double Dbl;
    public readonly bool IsExact;

    private CalcValue(decimal d)
    {
        Dec = d;
        Dbl = 0;
        IsExact = true;
    }

    private CalcValue(double d)
    {
        Dec = 0;
        Dbl = d;
        IsExact = false;
    }

    public static CalcValue Exact(decimal d)
        => new(d);

    // -0 becomes 0, so no result shows as "-0".
    public static CalcValue Approx(double d)
        => new(d == 0 ? 0d : d);

    public double AsDouble
        => IsExact ? (double)Dec : Dbl;

    public bool IsNegative
        => IsExact ? Dec < 0 : Dbl < 0;

    // Rounding noise such as 99.999...9 (from 100/3*3) or 2.0000000000000004 (from sqrt(2)^2) counts as whole.
    public bool TrySnapWhole(out decimal whole)
    {
        whole = 0;
        if (IsExact)
        {
            var r = decimal.Round(Dec);
            if (r == Dec || (r != 0 && Math.Abs(Dec - r) <= Math.Abs(r) * 1e-24m))
            {
                whole = r;
                return true;
            }

            return false;
        }

        if (!double.IsFinite(Dbl) || Math.Abs(Dbl) >= CalcMath.DECIMAL_LIMIT)
            return false;

        // A few ulps of noise only: a relative tolerance would round 3141592653589.793 up to a whole number.
        var rd = Math.Round(Dbl);
        var ard = Math.Abs(rd);
        if (rd == Dbl || (rd != 0 && Math.Abs(Dbl - rd) <= SNAP_ULPS * (Math.BitIncrement(ard) - ard)))
        {
            whole = WholeToDecimal(rd);
            return true;
        }

        return false;
    }

    // A cast of a double to decimal keeps only 15 digits; a whole double converts exactly this way.
    private static decimal WholeToDecimal(double whole)
        => Math.Abs(whole) < 9e18 ? (long)whole : (decimal)new BigInteger(whole);
}
