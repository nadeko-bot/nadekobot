using System.Buffers;

namespace NadekoBot.Common.Calc;

public readonly record struct CalcResult(CalcValue Value, CalcError Error, bool UsesBases, string? Echo);

// The .calc entry point. A program of up to STACK_OPS ops lives on the stack, a longer one in pooled arrays.
public static class CalcEngine
{
    public const int MAX_LENGTH = 300;
    public const int MAX_DEPTH = 32;
    private const int STACK_OPS = 128;

    public static bool TryEvaluate(ReadOnlySpan<char> input, out CalcValue value, out CalcError error)
        => Run(input, false, out value, out error, out _, out _);

    public static CalcResult Evaluate(ReadOnlySpan<char> input)
    {
        Run(input, true, out var value, out var error, out var usesBases, out var echo);
        return new(value, error, usesBases, echo);
    }

    private static bool Run(
        ReadOnlySpan<char> input,
        bool wantEcho,
        out CalcValue value,
        out CalcError error,
        out bool usesBases,
        out string? echo)
    {
        value = default;
        usesBases = false;
        echo = null;
        if (input.Length > MAX_LENGTH)
        {
            error = new(CalcErrorKind.TooLong, 0, 0);
            return false;
        }

        var capacity = CalcParser.Capacity(input.Length);
        CalcOp[]? rentedOps = null;
        CalcValue[]? rentedStack = null;
        try
        {
            var ops = capacity <= STACK_OPS
                ? stackalloc CalcOp[capacity]
                : (rentedOps = ArrayPool<CalcOp>.Shared.Rent(capacity)).AsSpan(0, capacity);

            if (!CalcParser.Compile(input, CalcMode.Calc, MAX_DEPTH, ops, out var info, out error))
                return false;

            var program = ops[..info.Count];
            var stack = info.Count <= STACK_OPS
                ? stackalloc CalcValue[info.Count]
                : (rentedStack = ArrayPool<CalcValue>.Shared.Rent(info.Count)).AsSpan(0, info.Count);

            if (!CalcEvaluator.Evaluate(program, stack, 0, out value, out error))
                return false;

            usesBases = info.UsesBases;
            if (wantEcho)
                echo = CalcFormatter.Echo(input, program);

            return true;
        }
        finally
        {
            if (rentedOps is not null)
                ArrayPool<CalcOp>.Shared.Return(rentedOps);

            if (rentedStack is not null)
                ArrayPool<CalcValue>.Shared.Return(rentedStack);
        }
    }
}
