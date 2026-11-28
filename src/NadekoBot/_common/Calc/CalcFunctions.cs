namespace NadekoBot.Common.Calc;

public enum CalcFunc : byte
{
    None,
    Sqrt,
    Cbrt,
    Root,
    Pow,
    Exp,
    Ln,
    Log,
    Log2,
    Log10,
    Abs,
    Sign,
    Round,
    Floor,
    Ceil,
    Trunc,
    Min,
    Max,
    Sin,
    Cos,
    Tan,
    Asin,
    Acos,
    Atan,
    Atan2,
    Sinh,
    Cosh,
    Tanh,
    Degrees,
    Radians,
    Gcd,
    Lcm,
    Ncr,
    Npr
}

public enum CalcNameKind : byte
{
    Unknown,
    Function,
    Constant,
    Balance,
    Half,
    Operator,
    Deg
}

public readonly record struct CalcFuncInfo(string Signature, byte MinArgs, byte MaxArgs);

public static class CalcFunctions
{
    public const int MAX_ARGS = 32;
    private const int MAX_NAME_LENGTH = 16;
    private const double PHI = 1.6180339887498948482;

    private static readonly CalcFuncInfo[] _infos = BuildInfos();

    public static CalcFuncInfo Get(CalcFunc func)
        => _infos[(int)func];

    private static CalcFuncInfo[] BuildInfos()
    {
        var infos = new CalcFuncInfo[(int)CalcFunc.Npr + 1];
        infos[(int)CalcFunc.Sqrt] = new("sqrt(x)", 1, 1);
        infos[(int)CalcFunc.Cbrt] = new("cbrt(x)", 1, 1);
        infos[(int)CalcFunc.Root] = new("root(x, n)", 2, 2);
        infos[(int)CalcFunc.Pow] = new("pow(x, y)", 2, 2);
        infos[(int)CalcFunc.Exp] = new("exp(x)", 1, 1);
        infos[(int)CalcFunc.Ln] = new("ln(x)", 1, 1);
        infos[(int)CalcFunc.Log] = new("log(x[, base])", 1, 2);
        infos[(int)CalcFunc.Log2] = new("log2(x)", 1, 1);
        infos[(int)CalcFunc.Log10] = new("log10(x)", 1, 1);
        infos[(int)CalcFunc.Abs] = new("abs(x)", 1, 1);
        infos[(int)CalcFunc.Sign] = new("sign(x)", 1, 1);
        infos[(int)CalcFunc.Round] = new("round(x[, digits])", 1, 2);
        infos[(int)CalcFunc.Floor] = new("floor(x)", 1, 1);
        infos[(int)CalcFunc.Ceil] = new("ceil(x)", 1, 1);
        infos[(int)CalcFunc.Trunc] = new("trunc(x)", 1, 1);
        infos[(int)CalcFunc.Min] = new("min(a, b, ...)", 1, MAX_ARGS);
        infos[(int)CalcFunc.Max] = new("max(a, b, ...)", 1, MAX_ARGS);
        infos[(int)CalcFunc.Sin] = new("sin(x)", 1, 1);
        infos[(int)CalcFunc.Cos] = new("cos(x)", 1, 1);
        infos[(int)CalcFunc.Tan] = new("tan(x)", 1, 1);
        infos[(int)CalcFunc.Asin] = new("asin(x)", 1, 1);
        infos[(int)CalcFunc.Acos] = new("acos(x)", 1, 1);
        infos[(int)CalcFunc.Atan] = new("atan(x)", 1, 1);
        infos[(int)CalcFunc.Atan2] = new("atan2(y, x)", 2, 2);
        infos[(int)CalcFunc.Sinh] = new("sinh(x)", 1, 1);
        infos[(int)CalcFunc.Cosh] = new("cosh(x)", 1, 1);
        infos[(int)CalcFunc.Tanh] = new("tanh(x)", 1, 1);
        infos[(int)CalcFunc.Degrees] = new("degrees(x)", 1, 1);
        infos[(int)CalcFunc.Radians] = new("radians(x)", 1, 1);
        infos[(int)CalcFunc.Gcd] = new("gcd(a, b, ...)", 1, MAX_ARGS);
        infos[(int)CalcFunc.Lcm] = new("lcm(a, b, ...)", 1, MAX_ARGS);
        infos[(int)CalcFunc.Ncr] = new("ncr(n, k)", 2, 2);
        infos[(int)CalcFunc.Npr] = new("npr(n, k)", 2, 2);
        return infos;
    }

    public const string OPERATOR_LIST = """
        `+` `-` `*` `/` `mod` `2^3` `5!`
        `%` `15% of 230` `230 + 15%` `°` / `deg`
        `&` / `and` `|` / `or` `xor` `~` `<<` `>>`
        `2.5` `1_000` `1e5` `0xff` `0b1010` `2pi` `3(4+5)`
        """;

    public const string CONSTANT_LIST = "`pi` / `π`, `e`, `tau` / `τ`, `phi` / `φ`";

    public static string FunctionList { get; } = BuildFunctionList();

    private static string BuildFunctionList()
    {
        var parts = new List<string>(_infos.Length);
        for (var i = 1; i < _infos.Length; i++)
        {
            var sig = _infos[i].Signature;
            parts.Add((CalcFunc)i switch
            {
                CalcFunc.Ceil => "`ceil(x)` / `ceiling(x)`",
                CalcFunc.Trunc => "`trunc(x)` / `truncate(x)`",
                _ => $"`{sig}`"
            });
        }

        return string.Join(", ", parts);
    }

    public static CalcNameKind Classify(
        ReadOnlySpan<char> name,
        CalcMode mode,
        out CalcFunc func,
        out CalcOpCode op,
        out double constant)
    {
        func = CalcFunc.None;
        op = default;
        constant = 0;

        if (name.Length > MAX_NAME_LENGTH)
            return CalcNameKind.Unknown;

        Span<char> lower = stackalloc char[name.Length];
        name.ToLowerInvariant(lower);

        switch (lower)
        {
            case "pi" or "π":
                constant = Math.PI;
                return CalcNameKind.Constant;
            case "e":
                constant = Math.E;
                return CalcNameKind.Constant;
            case "tau" or "τ":
                constant = Math.Tau;
                return CalcNameKind.Constant;
            case "phi" or "φ":
                constant = PHI;
                return CalcNameKind.Constant;
            case "mod":
                op = CalcOpCode.Mod;
                return CalcNameKind.Operator;
            case "of":
                op = CalcOpCode.Of;
                return CalcNameKind.Operator;
            case "xor":
                op = CalcOpCode.Xor;
                return CalcNameKind.Operator;
            case "and":
                op = CalcOpCode.And;
                return CalcNameKind.Operator;
            case "or":
                op = CalcOpCode.Or;
                return CalcNameKind.Operator;
            case "deg":
                return CalcNameKind.Deg;
            case "all" or "allin" when mode == CalcMode.Amount:
                return CalcNameKind.Balance;
            case "half" when mode == CalcMode.Amount:
                return CalcNameKind.Half;
        }

        func = lower switch
        {
            "sqrt" => CalcFunc.Sqrt,
            "cbrt" => CalcFunc.Cbrt,
            "root" => CalcFunc.Root,
            "pow" => CalcFunc.Pow,
            "exp" => CalcFunc.Exp,
            "ln" => CalcFunc.Ln,
            "log" => CalcFunc.Log,
            "log2" => CalcFunc.Log2,
            "log10" => CalcFunc.Log10,
            "abs" => CalcFunc.Abs,
            "sign" => CalcFunc.Sign,
            "round" => CalcFunc.Round,
            "floor" => CalcFunc.Floor,
            "ceil" or "ceiling" => CalcFunc.Ceil,
            "trunc" or "truncate" => CalcFunc.Trunc,
            "min" => CalcFunc.Min,
            "max" => CalcFunc.Max,
            "sin" => CalcFunc.Sin,
            "cos" => CalcFunc.Cos,
            "tan" => CalcFunc.Tan,
            "asin" => CalcFunc.Asin,
            "acos" => CalcFunc.Acos,
            "atan" => CalcFunc.Atan,
            "atan2" => CalcFunc.Atan2,
            "sinh" => CalcFunc.Sinh,
            "cosh" => CalcFunc.Cosh,
            "tanh" => CalcFunc.Tanh,
            "degrees" => CalcFunc.Degrees,
            "radians" => CalcFunc.Radians,
            "gcd" => CalcFunc.Gcd,
            "lcm" => CalcFunc.Lcm,
            "ncr" => CalcFunc.Ncr,
            "npr" => CalcFunc.Npr,
            _ => CalcFunc.None
        };

        return func == CalcFunc.None ? CalcNameKind.Unknown : CalcNameKind.Function;
    }
}
