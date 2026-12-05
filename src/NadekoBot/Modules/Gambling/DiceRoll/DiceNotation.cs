using System.Globalization;
using System.Text;

namespace NadekoBot.Modules.Gambling.Dice;

public enum DiceErrorKind : byte
{
    None,
    Syntax,
    TooLong,
    LabelTooLong,
    TooDeep,
    TooManyGroups,
    GroupDice,
    TotalDice,
    Sides,
    AlwaysExplodes,
    AlwaysRerolls,
    NumberTooLarge,
    DivideByZero,
    Overflow,
    Repeat,
    ModifierTwice,
    FailureWithoutSuccess,
    AdvantageWithoutD20,
    RangeOrder,
    RangeTooLarge
}

// Pos and Len mark the text where the reading stopped. Example is correct notation for the same kind of input.
public readonly record struct DiceError(DiceErrorKind Kind, int Pos, int Len, string Example)
{
    public static readonly DiceError None = new(DiceErrorKind.None, 0, 0, string.Empty);

    public bool IsError
        => Kind != DiceErrorKind.None;
}

public sealed class DiceNotationException(DiceError error) : Exception(error.Kind.ToString())
{
    public DiceError Error { get; } = error;
}

public enum DiceCompareOp : byte
{
    Equal,
    AtLeast,
    AtMost
}

// Roll20 comparisons: ">N" is N or more and "<N" is N or less.
public readonly record struct DiceCompare(DiceCompareOp Op, int Value)
{
    public bool Matches(int value)
        => Op switch
        {
            DiceCompareOp.AtLeast => value >= Value,
            DiceCompareOp.AtMost => value <= Value,
            _ => value == Value
        };

    public bool MatchesAll(int min, int max)
        => Op switch
        {
            DiceCompareOp.AtLeast => min >= Value,
            DiceCompareOp.AtMost => max <= Value,
            _ => min == Value && max == Value
        };

    public void AppendTo(StringBuilder sb, bool explicitEqual)
    {
        if (Op == DiceCompareOp.AtLeast)
            sb.Append('>');
        else if (Op == DiceCompareOp.AtMost)
            sb.Append('<');
        else if (explicitEqual)
            sb.Append('=');

        sb.Append(Value.ToString(CultureInfo.InvariantCulture));
    }
}

public enum DiceKeepKind : byte
{
    KeepHighest,
    KeepLowest,
    DropHighest,
    DropLowest
}

public readonly record struct DiceKeep(DiceKeepKind Kind, int Count);

public sealed class DiceGroup
{
    public int Count { get; set; }
    public int Sides { get; set; }
    public bool Fate { get; set; }
    public DiceCompare? Reroll { get; set; }
    public bool RerollOnce { get; set; }
    public bool Explodes { get; set; }
    public DiceCompare? ExplodeOn { get; set; }
    public DiceKeep? Keep { get; set; }
    public DiceCompare? Success { get; set; }
    public DiceCompare? Failure { get; set; }
    public int Pos { get; set; }
    public int Len { get; set; }

    public int Min
        => Fate ? -1 : 1;

    public int Max
        => Fate ? 1 : Sides;

    public bool IsD20
        => !Fate && Sides == 20;

    public bool IsPlainD20
        => IsD20
           && Count == 1
           && Reroll is null
           && !Explodes
           && Keep is null
           && Success is null
           && Failure is null;

    // The modifiers show in the order the roller applies them.
    public void AppendTo(StringBuilder sb)
    {
        sb.Append(Count.ToString(CultureInfo.InvariantCulture)).Append('d');
        if (Fate)
            sb.Append('F');
        else
            sb.Append(Sides.ToString(CultureInfo.InvariantCulture));

        if (Reroll is { } reroll)
        {
            sb.Append(RerollOnce ? "ro" : "r");
            reroll.AppendTo(sb, false);
        }

        if (Explodes)
        {
            sb.Append('!');
            ExplodeOn?.AppendTo(sb, false);
        }

        if (Keep is { } keep)
        {
            sb.Append(keep.Kind switch
                {
                    DiceKeepKind.KeepHighest => "kh",
                    DiceKeepKind.KeepLowest => "kl",
                    DiceKeepKind.DropHighest => "dh",
                    _ => "dl"
                })
                .Append(keep.Count.ToString(CultureInfo.InvariantCulture));
        }

        Success?.AppendTo(sb, true);

        if (Failure is { } failure)
        {
            sb.Append('f');
            failure.AppendTo(sb, false);
        }
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        AppendTo(sb);
        return sb.ToString();
    }
}

public abstract class DiceNode(int pos, int len)
{
    public int Pos { get; } = pos;
    public int Len { get; } = len;
}

public sealed class DiceNumberNode(long value, int pos, int len) : DiceNode(pos, len)
{
    public long Value { get; } = value;
}

public sealed class DiceGroupNode(DiceGroup group) : DiceNode(group.Pos, group.Len)
{
    public DiceGroup Group { get; } = group;
}

public sealed class DiceNegateNode(DiceNode operand, int pos) : DiceNode(pos, 1)
{
    public DiceNode Operand { get; } = operand;
}

public sealed class DiceParenNode(DiceNode inner, int pos, int len) : DiceNode(pos, len)
{
    public DiceNode Inner { get; } = inner;
}

public sealed class DiceBinaryNode(char op, DiceNode left, DiceNode right, int pos) : DiceNode(pos, 1)
{
    public char Op { get; } = op;
    public DiceNode Left { get; } = left;
    public DiceNode Right { get; } = right;
}

public sealed class DiceExpression
{
    public required string Input { get; init; }
    public required DiceNode Root { get; init; }
    public required IReadOnlyList<DiceGroup> Groups { get; init; }
    public required int Repeat { get; init; }

    // The expression as the bot read it, after the advantage words.
    public required string Text { get; init; }
    public string? Label { get; init; }
}

public readonly record struct DiceParseResult(string Input, DiceExpression? Expression, DiceError Error);

// Recursive descent without backtracking: a failed modifier word after a space goes back only to that space,
// and the rest of the text becomes the label. So the time grows linearly with the length of the text.
public sealed class DiceParser
{
    public const int MAX_EXPRESSION_LENGTH = 200;
    public const int MAX_LABEL_LENGTH = 100;
    public const int MAX_GROUPS = 20;
    public const int MAX_GROUP_DICE = 100;
    public const int MAX_TOTAL_DICE = 200;
    public const int MAX_SIDES = 100_000;
    public const int MAX_NUMBER = 1_000_000;
    public const int MAX_DEPTH = 10;
    public const int MAX_REPEAT = 10;
    public const int MAX_REROLLS = 10;
    public const int MAX_EXPLOSIONS = 10;

    // Digits stop adding here, so a long number cannot overflow before the limit check.
    private const long DIGITS_CAP = 1_000_000_000;

    public const string EXAMPLE_BASIC = "1d20+5";
    public const string EXAMPLE_LABEL = "1d20+5 to hit";
    public const string EXAMPLE_DIVIDE = "1d20/2";
    private const string EXAMPLE_PARENS = "(1d8+2)*2";
    private const string EXAMPLE_DICE = "2d6";
    private const string EXAMPLE_SIDES = "1d20";
    private const string EXAMPLE_GROUPS = "1d20+1d4+2";
    private const string EXAMPLE_REPEAT = "6x 4d6dl1";
    private const string EXAMPLE_REROLL = "2d6ro<2";
    private const string EXAMPLE_EXPLODE = "3d6!";
    private const string EXAMPLE_KEEP = "4d6kh3";
    private const string EXAMPLE_SUCCESS = "5d10>8f1";
    private const string EXAMPLE_TWICE = "4d6r1kh3";
    private const string EXAMPLE_ADVANTAGE = "1d20+5 adv";

    private enum ModifierKind : byte
    {
        Reroll,
        RerollOnce,
        Explode,
        Keep,
        Success,
        Failure
    }

    private readonly record struct DiceModifier(ModifierKind Kind, int Pos, int Len, DiceCompare? Test, DiceKeep Keep);

    private readonly string _s;
    private readonly List<DiceGroup> _groups = [];
    private int _pos;
    private int _depth;

    private DiceParser(string s)
        => _s = s;

    public static DiceParseResult Parse(string input)
    {
        var text = input.Trim();
        try
        {
            return new(text, new DiceParser(text).ParseAll(), DiceError.None);
        }
        catch (DiceNotationException ex)
        {
            var error = ex.Error;

            // The reading went past the length limit before it found this error.
            if (text.Length > MAX_EXPRESSION_LENGTH
                && error.Pos >= MAX_EXPRESSION_LENGTH
                && error.Kind != DiceErrorKind.LabelTooLong)
                error = new(DiceErrorKind.TooLong, MAX_EXPRESSION_LENGTH, 0, EXAMPLE_LABEL);

            return new(text, null, error);
        }
    }

    public static long ReadDigits(string s, ref int pos, long cap)
    {
        long value = 0;
        while (pos < s.Length && char.IsAsciiDigit(s[pos]))
        {
            if (value < cap)
                value = Math.Min(cap, (value * 10) + (s[pos] - '0'));
            pos++;
        }

        return value;
    }

    public static DiceNotationException Error(DiceErrorKind kind, int pos, int len, string example)
        => new(new(kind, pos, len, example));

    private DiceExpression ParseAll()
    {
        var repeat = ParseRepeat();

        DiceNode root;
        bool? advantage = null;
        var advPos = 0;
        var advLen = 0;
        if (TryReadAdvantage(_pos, out var isAdvantage, out var advEnd))
        {
            // ".roll adv" alone rolls one d20 with advantage
            var group = new DiceGroup
            {
                Count = 1,
                Sides = 20,
                Pos = _pos,
                Len = advEnd - _pos
            };
            AddGroup(group);
            root = new DiceGroupNode(group);
            (advantage, advPos, advLen) = (isAdvantage, _pos, advEnd - _pos);
            _pos = advEnd;
        }
        else
        {
            root = ParseSum();

            var save = _pos;
            if (SkipSpaces() && TryReadAdvantage(_pos, out isAdvantage, out advEnd))
            {
                (advantage, advPos, advLen) = (isAdvantage, _pos, advEnd - _pos);
                _pos = advEnd;
            }
            else
                _pos = save;
        }

        if (_pos > MAX_EXPRESSION_LENGTH)
            throw Error(DiceErrorKind.TooLong, MAX_EXPRESSION_LENGTH, 0, EXAMPLE_LABEL);

        string? label = null;
        if (_pos < _s.Length)
        {
            // "1d20+5x" is a typo, not the label "x"
            if (!char.IsWhiteSpace(_s[_pos]))
                throw Error(DiceErrorKind.Syntax, _pos, 1, EXAMPLE_LABEL);

            SkipSpaces();
            CheckLabelStart(_pos);
            label = CleanLabel(_s.AsSpan(_pos));
            if (label.Length > MAX_LABEL_LENGTH)
                throw Error(DiceErrorKind.LabelTooLong, _pos, label.Length, EXAMPLE_LABEL);
        }

        if (advantage is { } adv)
            ApplyAdvantage(adv, advPos, advLen);

        CheckTotalDice(repeat);

        var sb = new StringBuilder();
        Write(root, sb);

        return new()
        {
            Input = _s,
            Root = root,
            Groups = _groups,
            Repeat = repeat,
            Text = sb.ToString(),
            Label = label
        };
    }

    // "2 d6" and "1d20 adv + 5" are broken notation, but a label which starts with a word ("to hit", "2nd") is text.
    private void CheckLabelStart(int p)
    {
        if (StartsDiceGroup(p))
            throw Error(DiceErrorKind.Syntax, p, 1, EXAMPLE_DICE);

        if (_s[p] is not ('+' or '-' or '*' or '/'))
            return;

        var q = p + 1;
        while (q < _s.Length && char.IsWhiteSpace(_s[q]))
            q++;

        if (q < _s.Length && (char.IsAsciiDigit(_s[q]) || StartsDiceGroup(q)))
            throw Error(DiceErrorKind.Syntax, p, 1, EXAMPLE_ADVANTAGE);
    }

    // "d6", "2d6", "d%" or "dF", but not a word such as "dex" or "dfs"
    private bool StartsDiceGroup(int p)
    {
        while (p < _s.Length && char.IsAsciiDigit(_s[p]))
            p++;

        if (p + 1 >= _s.Length || _s[p] is not ('d' or 'D'))
            return false;

        var c = _s[p + 1];
        if (char.IsAsciiDigit(c) || c == '%')
            return true;

        return c is 'f' or 'F' && (p + 2 >= _s.Length || !char.IsAsciiLetter(_s[p + 2]));
    }

    private int ParseRepeat()
    {
        var end = 0;
        while (end < _s.Length && char.IsAsciiDigit(_s[end]))
            end++;

        if (end == 0 || end >= _s.Length || _s[end] is not ('x' or 'X'))
            return 1;

        var p = 0;
        var count = ReadDigits(_s, ref p, DIGITS_CAP);
        if (count is < 1 or > MAX_REPEAT)
            throw Error(DiceErrorKind.Repeat, 0, end, EXAMPLE_REPEAT);

        _pos = end + 1;
        SkipSpaces();
        if (_pos >= _s.Length)
            throw Error(DiceErrorKind.Syntax, _pos, 0, EXAMPLE_REPEAT);

        return (int)count;
    }

    private bool TryReadAdvantage(int pos, out bool isAdvantage, out int end)
    {
        end = pos;
        while (end < _s.Length && char.IsAsciiLetter(_s[end]))
            end++;

        isAdvantage = false;
        if (end == pos || (end < _s.Length && !char.IsWhiteSpace(_s[end])))
            return false;

        var word = _s.AsSpan(pos, end - pos);
        if (word.Equals("adv", StringComparison.OrdinalIgnoreCase)
            || word.Equals("advantage", StringComparison.OrdinalIgnoreCase))
        {
            isAdvantage = true;
            return true;
        }

        return word.Equals("dis", StringComparison.OrdinalIgnoreCase)
               || word.Equals("disadvantage", StringComparison.OrdinalIgnoreCase);
    }

    private DiceNode ParseSum()
    {
        var left = ParseProduct();
        while (TryReadOperator('+', '-', out var op, out var opPos))
            left = new DiceBinaryNode(op, left, ParseProduct(), opPos);

        return left;
    }

    private DiceNode ParseProduct()
    {
        var left = ParseUnary();
        while (TryReadOperator('*', '/', out var op, out var opPos))
            left = new DiceBinaryNode(op, left, ParseUnary(), opPos);

        return left;
    }

    // The spaces before a missing operator stay unread, so the caller can find the label after them.
    private bool TryReadOperator(char a, char b, out char op, out int opPos)
    {
        var save = _pos;
        SkipSpaces();
        if (_pos < _s.Length && (_s[_pos] == a || _s[_pos] == b))
        {
            op = _s[_pos];
            opPos = _pos;
            _pos++;
            return true;
        }

        _pos = save;
        op = default;
        opPos = -1;
        return false;
    }

    private DiceNode ParseUnary()
    {
        SkipSpaces();
        List<int>? minus = null;
        while (_pos < _s.Length && _s[_pos] == '-')
        {
            (minus ??= []).Add(_pos);
            _pos++;
            SkipSpaces();
        }

        var node = ParsePrimary();
        if (minus is not null)
        {
            for (var i = minus.Count - 1; i >= 0; i--)
                node = new DiceNegateNode(node, minus[i]);
        }

        return node;
    }

    private DiceNode ParsePrimary()
    {
        if (_pos >= _s.Length)
            throw Error(DiceErrorKind.Syntax, _pos, 0, EXAMPLE_BASIC);

        var c = _s[_pos];
        if (c == '(')
        {
            var open = _pos;
            if (++_depth > MAX_DEPTH)
                throw Error(DiceErrorKind.TooDeep, open, 1, EXAMPLE_PARENS);

            _pos++;
            var inner = ParseSum();
            SkipSpaces();
            if (_pos >= _s.Length || _s[_pos] != ')')
                throw Error(DiceErrorKind.Syntax, _pos, _pos < _s.Length ? 1 : 0, EXAMPLE_PARENS);

            _pos++;
            _depth--;
            return new DiceParenNode(inner, open, _pos - open);
        }

        if (char.IsAsciiDigit(c))
        {
            var start = _pos;
            var value = ReadDigits(_s, ref _pos, DIGITS_CAP);
            if (_pos < _s.Length && _s[_pos] is 'd' or 'D')
                return ParseDice(start, value);

            if (value > MAX_NUMBER)
                throw Error(DiceErrorKind.NumberTooLarge, start, _pos - start, EXAMPLE_BASIC);

            return new DiceNumberNode(value, start, _pos - start);
        }

        if (c is 'd' or 'D')
            return ParseDice(_pos, 1);

        throw Error(DiceErrorKind.Syntax, _pos, 1, EXAMPLE_BASIC);
    }

    private DiceGroupNode ParseDice(int start, long count)
    {
        if (count is < 1 or > MAX_GROUP_DICE)
            throw Error(DiceErrorKind.GroupDice, start, _pos - start, EXAMPLE_DICE);

        _pos++;

        var group = new DiceGroup
        {
            Count = (int)count,
            Pos = start
        };

        if (_pos < _s.Length && _s[_pos] == '%')
        {
            group.Sides = 100;
            _pos++;
        }
        else if (_pos < _s.Length && _s[_pos] is 'f' or 'F')
        {
            group.Fate = true;
            _pos++;
        }
        else if (_pos < _s.Length && char.IsAsciiDigit(_s[_pos]))
        {
            var sidesStart = _pos;
            var sides = ReadDigits(_s, ref _pos, DIGITS_CAP);
            if (sides is < 1 or > MAX_SIDES)
                throw Error(DiceErrorKind.Sides, sidesStart, _pos - sidesStart, EXAMPLE_SIDES);

            group.Sides = (int)sides;
        }
        else
            throw Error(DiceErrorKind.Syntax, _pos, _pos < _s.Length ? 1 : 0, EXAMPLE_DICE);

        ParseModifiers(group);
        group.Len = _pos - start;

        if (group.Failure is not null && group.Success is null)
            throw Error(DiceErrorKind.FailureWithoutSuccess, start, group.Len, EXAMPLE_SUCCESS);

        AddGroup(group);
        return new DiceGroupNode(group);
    }

    private void ParseModifiers(DiceGroup group)
    {
        while (_pos < _s.Length)
        {
            var c = _s[_pos];
            if (IsModifierStart(c))
            {
                if (!TryReadModifier(ref _pos, out var mod, out var failPos))
                    throw Error(DiceErrorKind.Syntax, failPos, failPos < _s.Length ? 1 : 0, ExampleForModifier(c));

                ApplyModifier(group, mod);
            }
            else if (!char.IsWhiteSpace(c) || !TryReadSpacedModifiers(group))
                return;
        }
    }

    // "4d6 kh3": a word after a space is read as modifiers only when the whole word is modifiers.
    // Otherwise it is the start of the label, as in "1d20 for damage".
    private bool TryReadSpacedModifiers(DiceGroup group)
    {
        var p = _pos;
        while (p < _s.Length && char.IsWhiteSpace(_s[p]))
            p++;

        List<DiceModifier>? mods = null;
        while (p < _s.Length && IsModifierStart(_s[p]))
        {
            if (!TryReadModifier(ref p, out var mod, out _))
                return false;

            (mods ??= []).Add(mod);
        }

        if (mods is null || !IsBoundary(p))
            return false;

        foreach (var mod in mods)
            ApplyModifier(group, mod);

        _pos = p;
        return true;
    }

    private bool IsBoundary(int p)
        => p >= _s.Length || char.IsWhiteSpace(_s[p]) || _s[p] is ')' or '+' or '-' or '*' or '/';

    private static bool IsModifierStart(char c)
        => c is 'r' or 'R' or '!' or 'k' or 'K' or 'd' or 'D' or 'f' or 'F' or '>' or '<' or '=';

    private static string ExampleForModifier(char c)
        => char.ToLowerInvariant(c) switch
        {
            'r' => EXAMPLE_REROLL,
            '!' => EXAMPLE_EXPLODE,
            'k' or 'd' => EXAMPLE_KEEP,
            _ => EXAMPLE_SUCCESS
        };

    private bool TryReadModifier(ref int pos, out DiceModifier mod, out int failPos)
    {
        var start = pos;
        var p = pos + 1;
        mod = default;
        failPos = -1;

        switch (char.ToLowerInvariant(_s[start]))
        {
            case 'r':
            {
                var once = p < _s.Length && _s[p] is 'o' or 'O';
                if (once)
                    p++;

                if (!TryReadCompare(ref p, true, out var test))
                {
                    failPos = p;
                    return false;
                }

                mod = new(once ? ModifierKind.RerollOnce : ModifierKind.Reroll, start, p - start, test, default);
                break;
            }
            case '!':
            {
                DiceCompare? on = null;
                if (p < _s.Length && (char.IsAsciiDigit(_s[p]) || _s[p] is '<' or '>' or '='))
                {
                    if (!TryReadCompare(ref p, true, out var test))
                    {
                        failPos = p;
                        return false;
                    }

                    on = test;
                }

                mod = new(ModifierKind.Explode, start, p - start, on, default);
                break;
            }
            case 'k':
            case 'd':
            {
                var side = p < _s.Length ? char.ToLowerInvariant(_s[p]) : '\0';
                if (side is not ('h' or 'l'))
                {
                    failPos = p;
                    return false;
                }

                p++;
                var count = p < _s.Length && char.IsAsciiDigit(_s[p])
                    ? ReadDigits(_s, ref p, DIGITS_CAP)
                    : 1;

                var kind = (char.ToLowerInvariant(_s[start]), side) switch
                {
                    ('k', 'h') => DiceKeepKind.KeepHighest,
                    ('k', _) => DiceKeepKind.KeepLowest,
                    (_, 'h') => DiceKeepKind.DropHighest,
                    _ => DiceKeepKind.DropLowest
                };

                mod = new(ModifierKind.Keep, start, p - start, null, new(kind, (int)count));
                break;
            }
            case 'f':
            {
                if (!TryReadCompare(ref p, true, out var test))
                {
                    failPos = p;
                    return false;
                }

                mod = new(ModifierKind.Failure, start, p - start, test, default);
                break;
            }
            default:
            {
                // '>', '<' or '=': a success count needs the sign, because "5d108" is a d108
                p = start;
                if (!TryReadCompare(ref p, false, out var test))
                {
                    failPos = p;
                    return false;
                }

                mod = new(ModifierKind.Success, start, p - start, test, default);
                break;
            }
        }

        pos = p;
        return true;
    }

    // On failure, p is where the reading stopped.
    private bool TryReadCompare(ref int p, bool allowBare, out DiceCompare test)
    {
        test = default;
        var op = DiceCompareOp.Equal;
        if (p < _s.Length && _s[p] is '>' or '<' or '=')
        {
            op = _s[p] switch
            {
                '>' => DiceCompareOp.AtLeast,
                '<' => DiceCompareOp.AtMost,
                _ => DiceCompareOp.Equal
            };
            p++;
        }
        else if (!allowBare)
            return false;

        if (p >= _s.Length || !char.IsAsciiDigit(_s[p]))
            return false;

        test = new(op, (int)ReadDigits(_s, ref p, DIGITS_CAP));
        return true;
    }

    private static void ApplyModifier(DiceGroup group, in DiceModifier mod)
    {
        if (mod.Test is { Value: > MAX_NUMBER } || (mod.Kind == ModifierKind.Keep && mod.Keep.Count > MAX_NUMBER))
        {
            var example = mod.Kind switch
            {
                ModifierKind.Reroll or ModifierKind.RerollOnce => EXAMPLE_REROLL,
                ModifierKind.Explode => EXAMPLE_EXPLODE,
                ModifierKind.Keep => EXAMPLE_KEEP,
                _ => EXAMPLE_SUCCESS
            };
            throw Error(DiceErrorKind.NumberTooLarge, mod.Pos, mod.Len, example);
        }

        switch (mod.Kind)
        {
            case ModifierKind.Reroll:
            case ModifierKind.RerollOnce:
            {
                if (group.Reroll is not null)
                    throw Error(DiceErrorKind.ModifierTwice, mod.Pos, mod.Len, EXAMPLE_TWICE);

                var test = mod.Test!.Value;
                if (test.MatchesAll(group.Min, group.Max))
                    throw Error(DiceErrorKind.AlwaysRerolls, mod.Pos, mod.Len, EXAMPLE_REROLL);

                group.Reroll = test;
                group.RerollOnce = mod.Kind == ModifierKind.RerollOnce;
                break;
            }
            case ModifierKind.Explode:
            {
                if (group.Explodes)
                    throw Error(DiceErrorKind.ModifierTwice, mod.Pos, mod.Len, EXAMPLE_TWICE);

                var test = mod.Test ?? new DiceCompare(DiceCompareOp.Equal, group.Max);
                if (test.MatchesAll(group.Min, group.Max))
                    throw Error(DiceErrorKind.AlwaysExplodes, mod.Pos, mod.Len, EXAMPLE_EXPLODE);

                group.Explodes = true;
                group.ExplodeOn = mod.Test;
                break;
            }
            case ModifierKind.Keep:
            {
                if (group.Keep is not null)
                    throw Error(DiceErrorKind.ModifierTwice, mod.Pos, mod.Len, EXAMPLE_TWICE);

                group.Keep = mod.Keep;
                break;
            }
            case ModifierKind.Success:
            {
                if (group.Success is not null)
                    throw Error(DiceErrorKind.ModifierTwice, mod.Pos, mod.Len, EXAMPLE_TWICE);

                group.Success = mod.Test;
                break;
            }
            default:
            {
                if (group.Failure is not null)
                    throw Error(DiceErrorKind.ModifierTwice, mod.Pos, mod.Len, EXAMPLE_TWICE);

                group.Failure = mod.Test;
                break;
            }
        }
    }

    private void AddGroup(DiceGroup group)
    {
        if (_groups.Count >= MAX_GROUPS)
            throw Error(DiceErrorKind.TooManyGroups, group.Pos, group.Len, EXAMPLE_GROUPS);

        _groups.Add(group);
    }

    private void ApplyAdvantage(bool advantage, int pos, int len)
    {
        var any = false;
        foreach (var group in _groups)
        {
            if (!group.IsPlainD20)
                continue;

            group.Count = 2;
            group.Keep = new(advantage ? DiceKeepKind.KeepHighest : DiceKeepKind.KeepLowest, 1);
            any = true;
        }

        if (!any)
            throw Error(DiceErrorKind.AdvantageWithoutD20, pos, len, EXAMPLE_ADVANTAGE);
    }

    // Rerolls and explosions can add more dice, so the roller counts them again while it rolls.
    private void CheckTotalDice(int repeat)
    {
        long dice = 0;
        foreach (var group in _groups)
        {
            dice += group.Count;
            if (dice * repeat > MAX_TOTAL_DICE)
                throw Error(DiceErrorKind.TotalDice, group.Pos, group.Len, EXAMPLE_REPEAT);
        }
    }

    private bool SkipSpaces()
    {
        var start = _pos;
        while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos]))
            _pos++;

        return _pos > start;
    }

    private static string CleanLabel(ReadOnlySpan<char> text)
    {
        var chars = text.ToArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i]))
                chars[i] = ' ';
        }

        return new(chars);
    }

    // The expression as the bot read it. groupText replaces each dice group, for the math of a total.
    public static void Write(DiceNode node, StringBuilder sb, Func<DiceGroup, string>? groupText = null)
    {
        switch (node)
        {
            case DiceNumberNode n:
                sb.Append(n.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case DiceGroupNode g:
                if (groupText is null)
                    g.Group.AppendTo(sb);
                else
                    sb.Append(groupText(g.Group));
                break;
            case DiceNegateNode neg:
                sb.Append('-');
                Write(neg.Operand, sb, groupText);
                break;
            case DiceParenNode paren:
                sb.Append('(');
                Write(paren.Inner, sb, groupText);
                sb.Append(')');
                break;
            case DiceBinaryNode bin:
                Write(bin.Left, sb, groupText);
                sb.Append(' ').Append(bin.Op).Append(' ');
                Write(bin.Right, sb, groupText);
                break;
        }
    }
}

// ".nroll": "N" is 0 to N (N to 0 when N is negative), "A-B" is A to B, and each side can be negative.
public static class DiceRange
{
    public const string EXAMPLE = "1-100";

    // Past the 32-bit range, so the check sees a long number as too large.
    private const long DIGITS_CAP = 100_000_000_000;

    public static DiceError Parse(string input, out int min, out int max)
    {
        var s = input.Trim();
        min = 0;
        max = 0;

        var p = 0;
        if (!TryReadSigned(s, ref p, out var first, out var firstStart))
            return Fail(DiceErrorKind.Syntax, s, p);

        var firstEnd = p;
        SkipSpaces(s, ref p);

        if (p >= s.Length)
        {
            if (!FitsInt32(first))
                return new(DiceErrorKind.RangeTooLarge, firstStart, firstEnd - firstStart, EXAMPLE);

            (min, max) = first >= 0 ? (0, (int)first) : ((int)first, 0);
            return DiceError.None;
        }

        if (s[p] != '-')
            return Fail(DiceErrorKind.Syntax, s, p);

        p++;
        SkipSpaces(s, ref p);
        if (!TryReadSigned(s, ref p, out var second, out var secondStart))
            return Fail(DiceErrorKind.Syntax, s, p);

        var secondEnd = p;
        if (p < s.Length)
            return Fail(DiceErrorKind.Syntax, s, p);

        if (!FitsInt32(first))
            return new(DiceErrorKind.RangeTooLarge, firstStart, firstEnd - firstStart, EXAMPLE);

        if (!FitsInt32(second))
            return new(DiceErrorKind.RangeTooLarge, secondStart, secondEnd - secondStart, EXAMPLE);

        if (first > second)
            return new(DiceErrorKind.RangeOrder, 0, s.Length, EXAMPLE);

        (min, max) = ((int)first, (int)second);
        return DiceError.None;
    }

    private static bool TryReadSigned(string s, ref int p, out long value, out int start)
    {
        start = p;
        value = 0;
        var negative = p < s.Length && s[p] == '-';
        if (negative)
            p++;

        if (p >= s.Length || !char.IsAsciiDigit(s[p]))
            return false;

        value = DiceParser.ReadDigits(s, ref p, DIGITS_CAP);
        if (negative)
            value = -value;

        return true;
    }

    private static void SkipSpaces(string s, ref int p)
    {
        while (p < s.Length && char.IsWhiteSpace(s[p]))
            p++;
    }

    private static bool FitsInt32(long value)
        => value is >= int.MinValue and <= int.MaxValue;

    private static DiceError Fail(DiceErrorKind kind, string s, int p)
        => new(kind, p, p < s.Length ? 1 : 0, EXAMPLE);
}
