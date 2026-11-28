using System.Runtime.InteropServices;

namespace NadekoBot.Common.Calc;

public enum CalcMode : byte
{
    Calc,
    Amount
}

public enum CalcErrorKind : byte
{
    None,
    Syntax,
    UnknownName,
    ArgCount,
    DivideByZero,
    Domain,
    TooLarge,
    NotInteger,
    TooLong
}

// Pos and Len mark the text of the error in the input. Func names the function for ArgCount.
public readonly record struct CalcError(CalcErrorKind Kind, int Pos, int Len, CalcFunc Func = CalcFunc.None)
{
    public bool IsError
        => Kind != CalcErrorKind.None;
}

public enum CalcOpCode : byte
{
    Const,
    Balance,
    Half,
    BalancePercent,
    Neg,
    BitNot,
    Fact,
    Percent,
    Deg,
    Add,
    Sub,
    AddPercent,
    SubPercent,
    Mul,
    Div,
    Mod,
    Of,
    Pow,
    And,
    Or,
    Xor,
    Shl,
    Shr,
    Call
}

[StructLayout(LayoutKind.Auto)]
public struct CalcOp
{
    public CalcValue Value;
    public CalcOpCode Code;
    public CalcFunc Func;
    public byte Argc;
    public short Pos;
    public short Len;
}

public struct CalcInfo
{
    public int Count;
    public bool NeedsBalance;
    public bool UsesBases;
}
