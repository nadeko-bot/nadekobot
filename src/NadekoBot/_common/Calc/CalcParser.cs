using System.Globalization;

namespace NadekoBot.Common.Calc;

// Precedence climbing over the span. It writes a postfix program into the caller's buffer and allocates nothing.
public ref struct CalcParser
{
    private const int PREC_OR = 1;
    private const int PREC_XOR = 2;
    private const int PREC_AND = 3;
    private const int PREC_SHIFT = 4;
    private const int PREC_ADD = 5;
    private const int PREC_MUL = 6;

    private readonly ReadOnlySpan<char> _s;
    private readonly CalcMode _mode;
    private readonly int _maxDepth;
    private readonly Span<CalcOp> _ops;
    private int _count;
    private int _pos;
    private int _depth;
    private bool _needsBalance;
    private bool _usesBases;
    private CalcError _error;

    private CalcParser(ReadOnlySpan<char> s, CalcMode mode, int maxDepth, Span<CalcOp> ops)
    {
        _s = s;
        _mode = mode;
        _maxDepth = maxDepth;
        _ops = ops;
    }

    // Each character adds at most one op, and an implicit * adds one more before a name or "(".
    public static int Capacity(int length)
        => 2 * length + 2;

    public static bool Compile(
        ReadOnlySpan<char> input,
        CalcMode mode,
        int maxDepth,
        Span<CalcOp> ops,
        out CalcInfo info,
        out CalcError error)
    {
        if (input.Length > short.MaxValue)
        {
            info = default;
            error = new(CalcErrorKind.TooLong, 0, 0);
            return false;
        }

        var p = new CalcParser(input, mode, maxDepth, ops);
        var ok = p.ParseBinary(PREC_OR) && p.ExpectEnd();
        info = new()
        {
            Count = p._count,
            NeedsBalance = p._needsBalance,
            UsesBases = p._usesBases
        };
        error = ok ? default : p._error;
        return ok;
    }

    private bool ParseBinary(int minPrec)
    {
        if (!ParseUnary())
            return false;

        while (PeekBinary(out var code, out var prec, out var len) && prec >= minPrec)
        {
            var opPos = _pos;
            var leftIsPercent = _ops[_count - 1].Code == CalcOpCode.Percent;
            if (code == CalcOpCode.Of && (_count == 0 || _ops[_count - 1].Code != CalcOpCode.Percent))
                return Fail(CalcErrorKind.Syntax, opPos, len);

            _pos += len;
            if (!ParseBinary(prec + 1))
                return false;

            // "230 + 15%" adds 15% of 230, but "10% + 20%" adds two percents
            if (code is CalcOpCode.Add or CalcOpCode.Sub && !leftIsPercent && _ops[_count - 1].Code == CalcOpCode.Percent)
                code = code == CalcOpCode.Add ? CalcOpCode.AddPercent : CalcOpCode.SubPercent;

            if (code is CalcOpCode.And or CalcOpCode.Or or CalcOpCode.Xor or CalcOpCode.Shl or CalcOpCode.Shr)
                _usesBases = true;

            if (!Emit(code, opPos, len))
                return false;
        }

        return true;
    }

    private bool PeekBinary(out CalcOpCode code, out int prec, out int len)
    {
        SkipSpaces();
        code = CalcOpCode.Mul;
        prec = PREC_MUL;
        len = 1;
        if (_pos >= _s.Length)
            return false;

        var c = _s[_pos];
        switch (c)
        {
            case '|':
                (code, prec) = (CalcOpCode.Or, PREC_OR);
                return true;
            case '&':
                (code, prec) = (CalcOpCode.And, PREC_AND);
                return true;
            case '<' when Next() == '<':
                (code, prec, len) = (CalcOpCode.Shl, PREC_SHIFT, 2);
                return true;
            case '>' when Next() == '>':
                (code, prec, len) = (CalcOpCode.Shr, PREC_SHIFT, 2);
                return true;
            case '+':
                (code, prec) = (CalcOpCode.Add, PREC_ADD);
                return true;
            case '-' or '−':
                (code, prec) = (CalcOpCode.Sub, PREC_ADD);
                return true;
            case '*' or '×' or '·':
                return true;
            case '/' or '÷':
                code = CalcOpCode.Div;
                return true;
            case '(':
                len = 0;
                return true;
        }

        if (!IsNameStart(c))
            return false;

        var nameLen = NameLength(_pos);
        var kind = CalcFunctions.Classify(_s.Slice(_pos, nameLen), _mode, out _, out var op, out _);
        if (kind == CalcNameKind.Deg)
            return false;

        if (kind == CalcNameKind.Operator)
        {
            code = op;
            len = nameLen;
            prec = op switch
            {
                CalcOpCode.Or => PREC_OR,
                CalcOpCode.Xor => PREC_XOR,
                CalcOpCode.And => PREC_AND,
                _ => PREC_MUL
            };
            return true;
        }

        // a name right after a value multiplies: "2pi"
        len = 0;
        return true;
    }

    private bool ParseUnary()
    {
        SkipSpaces();
        while (_pos < _s.Length && _s[_pos] == '+')
        {
            _pos++;
            SkipSpaces();
        }

        if (_pos < _s.Length && _s[_pos] is '-' or '−' or '~')
        {
            var p = _pos++;
            var not = _s[p] == '~';
            if (!ParseUnary())
                return false;

            _usesBases |= not;
            return Emit(not ? CalcOpCode.BitNot : CalcOpCode.Neg, p, 1);
        }

        return ParsePower();
    }

    // "^" is right to left and takes a sign: 2^3^2 is 2^9, 2^-1 is 0.5, -2^2 is -4.
    private bool ParsePower()
    {
        if (!ParsePostfix())
            return false;

        SkipSpaces();
        if (_pos >= _s.Length || _s[_pos] != '^')
            return true;

        var p = _pos++;
        return ParseUnary() && Emit(CalcOpCode.Pow, p, 1);
    }

    private bool ParsePostfix()
    {
        var first = _count;
        if (!ParsePrimary(out var isLiteral))
            return false;

        while (true)
        {
            SkipSpaces();
            if (_pos >= _s.Length)
                return true;

            var c = _s[_pos];
            if (c == '!')
            {
                if (!Emit(CalcOpCode.Fact, _pos++, 1))
                    return false;
            }
            else if (c == '%')
            {
                if (_mode == CalcMode.Amount)
                {
                    // An amount takes N% of the balance, N being one number from 0 to 100.
                    ref var lit = ref _ops[_count - 1];
                    if (!isLiteral
                        || _count - first != 1
                        || !lit.Value.IsExact
                        || lit.Value.Dec is < 0m or > 100m)
                        return Fail(CalcErrorKind.Syntax, _pos, 1);

                    lit.Code = CalcOpCode.BalancePercent;
                    lit.Len = (short)(_pos + 1 - lit.Pos);
                    _needsBalance = true;
                    _pos++;
                }
                else if (!Emit(CalcOpCode.Percent, _pos++, 1))
                {
                    return false;
                }
            }
            else if (c == '°')
            {
                if (!Emit(CalcOpCode.Deg, _pos++, 1))
                    return false;
            }
            else if (IsNameStart(c)
                     && NameLength(_pos) is var len
                     && CalcFunctions.Classify(_s.Slice(_pos, len), _mode, out _, out _, out _) == CalcNameKind.Deg)
            {
                if (!Emit(CalcOpCode.Deg, _pos, len))
                    return false;

                _pos += len;
            }
            else
            {
                return true;
            }

            isLiteral = false;
        }
    }

    private bool ParsePrimary(out bool isLiteral)
    {
        isLiteral = false;
        SkipSpaces();
        if (_pos >= _s.Length)
            return Fail(CalcErrorKind.Syntax, _pos, 0);

        var c = _s[_pos];
        if (char.IsAsciiDigit(c) || (c == '.' && _pos + 1 < _s.Length && char.IsAsciiDigit(_s[_pos + 1])))
        {
            isLiteral = true;
            return ParseNumber();
        }

        if (c == '(')
        {
            if (!EnterDepth(_pos))
                return false;

            _pos++;
            if (!ParseBinary(PREC_OR))
                return false;

            SkipSpaces();
            if (_pos >= _s.Length || _s[_pos] != ')')
                return Fail(CalcErrorKind.Syntax, _pos, _pos < _s.Length ? 1 : 0);

            _pos++;
            _depth--;
            return true;
        }

        if (!IsNameStart(c))
            return Fail(CalcErrorKind.Syntax, _pos, 1);

        var start = _pos;
        var len = NameLength(start);
        var kind = CalcFunctions.Classify(_s.Slice(start, len), _mode, out var func, out _, out var constant);
        switch (kind)
        {
            case CalcNameKind.Constant:
                _pos += len;
                return Emit(CalcOpCode.Const, start, len, CalcValue.Approx(constant));
            case CalcNameKind.Balance:
            case CalcNameKind.Half:
                _pos += len;
                _needsBalance = true;
                return Emit(kind == CalcNameKind.Balance ? CalcOpCode.Balance : CalcOpCode.Half, start, len);
            case CalcNameKind.Function:
                _pos += len;
                return ParseCall(func, start, len);
            case CalcNameKind.Unknown:
                return Fail(CalcErrorKind.UnknownName, start, len);
            default:
                return Fail(CalcErrorKind.Syntax, start, len);
        }
    }

    private bool ParseCall(CalcFunc func, int nameStart, int nameLen)
    {
        SkipSpaces();
        if (_pos >= _s.Length || _s[_pos] != '(')
            return Fail(CalcErrorKind.Syntax, nameStart, nameLen);

        if (!EnterDepth(_pos))
            return false;

        _pos++;
        var argc = 0;
        SkipSpaces();
        if (_pos < _s.Length && _s[_pos] == ')')
        {
            _pos++;
        }
        else
        {
            while (true)
            {
                if (argc == CalcFunctions.MAX_ARGS)
                    return Fail(CalcErrorKind.ArgCount, nameStart, nameLen, func);

                if (!ParseBinary(PREC_OR))
                    return false;

                argc++;
                SkipSpaces();
                if (_pos < _s.Length && _s[_pos] == ',')
                {
                    _pos++;
                    continue;
                }

                if (_pos < _s.Length && _s[_pos] == ')')
                {
                    _pos++;
                    break;
                }

                return Fail(CalcErrorKind.Syntax, _pos, _pos < _s.Length ? 1 : 0);
            }
        }

        _depth--;
        var info = CalcFunctions.Get(func);
        if (argc < info.MinArgs || argc > info.MaxArgs)
            return Fail(CalcErrorKind.ArgCount, nameStart, nameLen, func);

        if (!Emit(CalcOpCode.Call, nameStart, nameLen))
            return false;

        ref var op = ref _ops[_count - 1];
        op.Func = func;
        op.Argc = (byte)argc;
        return true;
    }

    private bool ParseNumber()
    {
        var start = _pos;
        if (_s[start] == '0' && start + 2 < _s.Length)
        {
            var p = _s[start + 1];
            if (p is 'x' or 'X' && char.IsAsciiHexDigit(_s[start + 2]))
                return ParseBased(start, 4);

            if (p is 'b' or 'B' && _s[start + 2] is '0' or '1')
                return ParseBased(start, 1);
        }

        var i = SkipDigits(start);
        if (i < _s.Length && _s[i] == '.')
            i = SkipDigits(i + 1);

        if (i < _s.Length && _s[i] is 'e' or 'E')
        {
            var j = i + 1;
            if (j < _s.Length && _s[j] is '+' or '-')
                j++;

            if (j < _s.Length && char.IsAsciiDigit(_s[j]))
                i = SkipDigits(j);
        }

        _pos = i;
        if (!TryParseLiteral(_s[start..i], out var value))
            return Fail(CalcErrorKind.TooLarge, start, i - start);

        if (_mode == CalcMode.Amount && !TryApplySuffix(ref value))
            return Fail(CalcErrorKind.TooLarge, start, _pos - start);

        return Emit(CalcOpCode.Const, start, _pos - start, value);
    }

    private int SkipDigits(int i)
    {
        while (i < _s.Length)
        {
            if (char.IsAsciiDigit(_s[i]))
                i++;
            else if (_s[i] == '_' && i > 0 && char.IsAsciiDigit(_s[i - 1])
                     && i + 1 < _s.Length && char.IsAsciiDigit(_s[i + 1]))
                i++;
            else
                break;
        }

        return i;
    }

    private static bool TryParseLiteral(ReadOnlySpan<char> text, out CalcValue value)
    {
        if (TryParsePlain(text, out value))
            return true;

        Span<char> buf = stackalloc char[text.Length];
        var n = 0;
        foreach (var ch in text)
        {
            if (ch != '_')
                buf[n++] = ch;
        }

        var digits = buf[..n];
        if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d))
            return false;

        var abs = Math.Abs(d);
        if ((abs == 0 || abs is >= CalcMath.TINY_DOUBLE and < CalcMath.DECIMAL_LIMIT)
            && decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var m))
            value = CalcValue.Exact(m);
        else
            value = CalcValue.Approx(d);

        return true;
    }

    // The number parsers of .NET cost about 150 ns for "100". Up to 19 digits with at most 12 after the point
    // give the same decimal as decimal.Parse; an exponent or a longer literal takes the full path.
    private static bool TryParsePlain(ReadOnlySpan<char> text, out CalcValue value)
    {
        value = default;
        ulong mantissa = 0;
        var digits = 0;
        var scale = -1;
        foreach (var ch in text)
        {
            if (char.IsAsciiDigit(ch))
            {
                if (++digits > 19)
                    return false;

                mantissa = (mantissa * 10) + (uint)(ch - '0');
                if (scale >= 0)
                    scale++;
            }
            else if (ch == '.' && scale < 0)
            {
                scale = 0;
            }
            else if (ch != '_')
            {
                return false;
            }
        }

        if (digits == 0 || scale > 12)
            return false;

        value = CalcValue.Exact(new decimal(
            (int)(uint)mantissa,
            (int)(uint)(mantissa >> 32),
            0,
            false,
            (byte)Math.Max(scale, 0)));
        return true;
    }

    // k, kk, m, b directly after a number; "2km", "2kkk" and "2k5" are no suffix and fail as names.
    private bool TryApplySuffix(ref CalcValue value)
    {
        if (_pos >= _s.Length)
            return true;

        var c = char.ToLowerInvariant(_s[_pos]);
        decimal mult;
        int len;
        if (c == 'k' && _pos + 1 < _s.Length && char.ToLowerInvariant(_s[_pos + 1]) == 'k')
            (mult, len) = (1_000_000m, 2);
        else if (c == 'k')
            (mult, len) = (1_000m, 1);
        else if (c == 'm')
            (mult, len) = (1_000_000m, 1);
        else if (c == 'b')
            (mult, len) = (1_000_000_000m, 1);
        else
            return true;

        var after = _pos + len;
        if (after < _s.Length && char.IsAsciiLetterOrDigit(_s[after]))
            return true;

        _pos = after;
        return CalcMath.Binary(CalcOpCode.Mul, value, CalcValue.Exact(mult), out value) == CalcErrorKind.None;
    }

    private bool ParseBased(int start, int bits)
    {
        var i = start + 2;
        ulong acc = 0;
        var limit = ulong.MaxValue >> bits;
        while (i < _s.Length)
        {
            var ch = _s[i];
            if (ch == '_' && i + 1 < _s.Length && DigitOf(_s[i + 1], bits) >= 0)
            {
                i++;
                continue;
            }

            var d = DigitOf(ch, bits);
            if (d < 0)
                break;

            if (acc > limit)
                return Fail(CalcErrorKind.TooLarge, start, i + 1 - start);

            acc = (acc << bits) | (uint)d;
            i++;
        }

        _pos = i;
        _usesBases = true;
        return Emit(CalcOpCode.Const, start, i - start, CalcValue.Exact(acc));
    }

    private static int DigitOf(char c, int bits)
    {
        if (bits == 1)
            return c is '0' or '1' ? c - '0' : -1;

        if (char.IsAsciiDigit(c))
            return c - '0';

        c = (char)(c | 0x20);
        return c is >= 'a' and <= 'f' ? c - 'a' + 10 : -1;
    }

    private bool ExpectEnd()
    {
        SkipSpaces();
        return _pos >= _s.Length || Fail(CalcErrorKind.Syntax, _pos, 1);
    }

    private bool EnterDepth(int pos)
        => ++_depth <= _maxDepth || Fail(CalcErrorKind.TooLong, pos, 1);

    private bool Emit(CalcOpCode code, int pos, int len, CalcValue value = default)
    {
        if (_count >= _ops.Length)
            return Fail(CalcErrorKind.TooLong, 0, 0);

        ref var op = ref _ops[_count++];
        op = default;
        op.Code = code;
        op.Value = value;
        op.Pos = (short)pos;
        op.Len = (short)len;
        return true;
    }

    private bool Fail(CalcErrorKind kind, int pos, int len, CalcFunc func = CalcFunc.None)
    {
        _error = new(kind, pos, len, func);
        return false;
    }

    private char Next()
        => _pos + 1 < _s.Length ? _s[_pos + 1] : '\0';

    private void SkipSpaces()
    {
        while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos]))
            _pos++;
    }

    private static bool IsNameStart(char c)
        => char.IsAsciiLetter(c) || c is 'π' or 'τ' or 'φ';

    private int NameLength(int start)
    {
        if (!char.IsAsciiLetter(_s[start]))
            return 1;

        var i = start + 1;
        while (i < _s.Length && char.IsAsciiLetterOrDigit(_s[i]))
            i++;

        return i - start;
    }
}
