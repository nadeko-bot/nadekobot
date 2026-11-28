namespace NadekoBot.Common.Calc;

public static class CalcEvaluator
{
    // The stack needs one slot for each op in the worst case.
    public static bool Evaluate(
        ReadOnlySpan<CalcOp> ops,
        Span<CalcValue> stack,
        decimal balance,
        out CalcValue result,
        out CalcError error)
    {
        var sp = 0;
        for (var i = 0; i < ops.Length; i++)
        {
            ref readonly var op = ref ops[i];
            CalcErrorKind kind;
            switch (op.Code)
            {
                case CalcOpCode.Const:
                    stack[sp++] = op.Value;
                    continue;
                case CalcOpCode.Balance:
                    stack[sp++] = CalcValue.Exact(balance);
                    continue;
                case CalcOpCode.Half:
                    stack[sp++] = CalcValue.Exact(balance / 2);
                    continue;
                case CalcOpCode.BalancePercent:
                    stack[sp++] = CalcValue.Exact(balance * op.Value.Dec / 100);
                    continue;
                case CalcOpCode.Neg or CalcOpCode.BitNot or CalcOpCode.Fact or CalcOpCode.Percent or CalcOpCode.Deg:
                    kind = CalcMath.Unary(op.Code, stack[sp - 1], out stack[sp - 1]);
                    break;
                case CalcOpCode.Call:
                {
                    var argc = op.Argc;
                    kind = CalcMath.Call(op.Func, stack.Slice(sp - argc, argc), out var r);
                    sp -= argc;
                    stack[sp++] = r;
                    break;
                }
                default:
                {
                    var b = stack[--sp];
                    kind = CalcMath.Binary(op.Code, stack[sp - 1], b, out stack[sp - 1]);
                    break;
                }
            }

            if (kind != CalcErrorKind.None)
            {
                result = default;
                error = new(kind, op.Pos, op.Len, op.Func);
                return false;
            }
        }

        result = stack[0];
        error = default;
        return true;
    }
}
