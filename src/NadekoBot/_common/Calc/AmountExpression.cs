namespace NadekoBot.Common.Calc;

public enum AmountKind : byte
{
    Invalid,
    Constant,
    NeedsBalance
}

// A currency amount: the math of .calc plus all, allin, half, N% of the balance and the k, kk, m, b suffixes.
public static class AmountExpression
{
    public const int MAX_LENGTH = 64;
    public const int MAX_DEPTH = 8;

    private const int MAX_PLAIN_DIGITS = 18;

    // Syntax only, with no I/O, so input which is no amount (a mention) costs no balance query.
    public static AmountKind Analyze(ReadOnlySpan<char> input)
        => Read(input, false, out _);

    // One pass: a Constant amount comes back at once, and NeedsBalance needs TryEvaluate with the balance.
    // A constant which is no valid amount ("-5", "1/0") is Invalid.
    public static AmountKind TryRead(ReadOnlySpan<char> input, out long amount)
        => Read(input, true, out amount);

    private static AmountKind Read(ReadOnlySpan<char> input, bool evaluate, out long amount)
    {
        amount = 0;
        input = input.Trim();
        if (input.IsEmpty || input.Length > MAX_LENGTH)
            return AmountKind.Invalid;

        if (TryPlainWhole(input, out amount))
            return AmountKind.Constant;

        Span<CalcOp> ops = stackalloc CalcOp[CalcParser.Capacity(input.Length)];
        if (!CalcParser.Compile(input, CalcMode.Amount, MAX_DEPTH, ops, out var info, out _))
            return AmountKind.Invalid;

        if (info.NeedsBalance)
            return AmountKind.NeedsBalance;

        if (!evaluate)
            return AmountKind.Constant;

        Span<CalcValue> stack = stackalloc CalcValue[info.Count];
        return CalcEvaluator.Evaluate(ops[..info.Count], stack, 0, out var value, out _) && TryToAmount(value, out amount)
            ? AmountKind.Constant
            : AmountKind.Invalid;
    }

    // The value is truncated toward zero. A negative value, or one above long.MaxValue, fails.
    public static bool TryEvaluate(ReadOnlySpan<char> input, long balance, out long amount)
    {
        amount = 0;
        input = input.Trim();
        if (input.IsEmpty || input.Length > MAX_LENGTH)
            return false;

        if (TryPlainWhole(input, out amount))
            return true;

        Span<CalcOp> ops = stackalloc CalcOp[CalcParser.Capacity(input.Length)];
        if (!CalcParser.Compile(input, CalcMode.Amount, MAX_DEPTH, ops, out var info, out _))
            return false;

        Span<CalcValue> stack = stackalloc CalcValue[info.Count];
        if (!CalcEvaluator.Evaluate(ops[..info.Count], stack, balance, out var value, out _))
            return false;

        return TryToAmount(value, out amount);
    }

    // Most amounts are a plain whole number, which needs no parser.
    private static bool TryPlainWhole(ReadOnlySpan<char> s, out long value)
    {
        value = 0;
        if (s.Length > MAX_PLAIN_DIGITS)
            return false;

        long acc = 0;
        foreach (var c in s)
        {
            if (!char.IsAsciiDigit(c))
                return false;

            acc = (acc * 10) + (c - '0');
        }

        value = acc;
        return true;
    }

    private static bool TryToAmount(in CalcValue v, out long amount)
    {
        amount = 0;
        if (v.IsNegative)
            return false;

        if (v.TrySnapWhole(out var whole))
        {
            if (whole > long.MaxValue)
                return false;

            amount = (long)whole;
            return true;
        }

        if (v.IsExact)
        {
            var t = decimal.Truncate(v.Dec);
            if (t > long.MaxValue)
                return false;

            amount = (long)t;
            return true;
        }

        // 9.223372036854775807E18 rounds up to 2^63 as a double, which is above long.MaxValue
        if (!(v.Dbl < 9.223372036854775807E18))
            return false;

        amount = (long)Math.Truncate(v.Dbl);
        return true;
    }
}
