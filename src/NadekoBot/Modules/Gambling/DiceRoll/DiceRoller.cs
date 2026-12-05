namespace NadekoBot.Modules.Gambling.Dice;

public interface IDiceRandom
{
    // A whole number from min to max, both included.
    int Next(int min, int max);
}

public sealed class NadekoDiceRandom : IDiceRandom
{
    public static NadekoDiceRandom Instance { get; } = new();

    private readonly NadekoRandom _rng = new();

    public int Next(int min, int max)
        => _rng.Next(min, max + 1);
}

public enum DiceCrit : byte
{
    None,
    Hit,
    Miss
}

public sealed class RolledDie
{
    public int Value { get; set; }

    // The values which a reroll replaced, oldest first.
    public List<int>? Rerolled { get; set; }

    // The die matched the explosion test, so the next die of the group came from it.
    public bool Exploded { get; set; }
    public bool Dropped { get; set; }
    public DiceCrit Crit { get; set; }
}

public sealed record DiceGroupRoll(DiceGroup Group, IReadOnlyList<RolledDie> Dice, long Value);

public sealed record DiceRoll(long Total, IReadOnlyList<DiceGroupRoll> Groups);

public sealed class DiceRollResult
{
    public required string Input { get; init; }
    public DiceError Error { get; init; } = DiceError.None;
    public DiceExpression? Expression { get; init; }

    // One roll for each repeat.
    public IReadOnlyList<DiceRoll> Rolls { get; init; } = [];
}

// Applies the modifiers of a group in this order: rerolls, explosions, keep or drop, then counts.
public sealed class DiceRoller
{
    private const string EXAMPLE_OVERFLOW = "1000000*1000";

    private readonly IDiceRandom _rng;
    private int _rolled;
    private List<DiceGroupRoll> _groups = [];

    private DiceRoller(IDiceRandom rng)
        => _rng = rng;

    public static DiceRollResult Roll(string input, IDiceRandom rng)
    {
        var parsed = DiceParser.Parse(input);
        if (parsed.Expression is not { } expression)
        {
            return new()
            {
                Input = parsed.Input,
                Error = parsed.Error
            };
        }

        var roller = new DiceRoller(rng);
        var rolls = new List<DiceRoll>(expression.Repeat);
        try
        {
            for (var i = 0; i < expression.Repeat; i++)
            {
                roller._groups = new(expression.Groups.Count);
                var total = roller.Evaluate(expression.Root);
                rolls.Add(new(total, roller._groups));
            }
        }
        catch (DiceNotationException ex)
        {
            return new()
            {
                Input = parsed.Input,
                Error = ex.Error
            };
        }

        return new()
        {
            Input = parsed.Input,
            Expression = expression,
            Rolls = rolls
        };
    }

    // The parser limits the text to 200 characters and 10 levels of parentheses, so the recursion stays short.
    private long Evaluate(DiceNode node)
        => node switch
        {
            DiceNumberNode n => n.Value,
            DiceGroupNode g => RollGroup(g.Group),
            DiceNegateNode neg => Negate(Evaluate(neg.Operand), neg),
            DiceParenNode paren => Evaluate(paren.Inner),
            DiceBinaryNode bin => Binary(bin),
            _ => throw new ArgumentOutOfRangeException(nameof(node))
        };

    private static long Negate(long value, DiceNode node)
    {
        if (value == long.MinValue)
            throw DiceParser.Error(DiceErrorKind.Overflow, node.Pos, node.Len, EXAMPLE_OVERFLOW);

        return -value;
    }

    private long Binary(DiceBinaryNode bin)
    {
        var left = Evaluate(bin.Left);
        var right = Evaluate(bin.Right);

        if (bin.Op == '/')
        {
            if (right == 0)
                throw DiceParser.Error(DiceErrorKind.DivideByZero, bin.Pos, bin.Len, DiceParser.EXAMPLE_DIVIDE);

            if (left == long.MinValue && right == -1)
                throw DiceParser.Error(DiceErrorKind.Overflow, bin.Pos, bin.Len, EXAMPLE_OVERFLOW);

            // rounded down, so -7/2 is -4
            var quotient = left / right;
            if (left % right != 0 && (left < 0) != (right < 0))
                quotient--;

            return quotient;
        }

        try
        {
            return bin.Op switch
            {
                '+' => checked(left + right),
                '-' => checked(left - right),
                _ => checked(left * right)
            };
        }
        catch (OverflowException)
        {
            throw DiceParser.Error(DiceErrorKind.Overflow, bin.Pos, bin.Len, EXAMPLE_OVERFLOW);
        }
    }

    private long RollGroup(DiceGroup group)
    {
        var dice = new List<RolledDie>(group.Count);
        var explodeOn = group.ExplodeOn ?? new DiceCompare(DiceCompareOp.Equal, group.Max);

        for (var i = 0; i < group.Count; i++)
        {
            var die = new RolledDie { Value = Draw(group) };
            if (group.Reroll is { } reroll)
            {
                var limit = group.RerollOnce ? 1 : DiceParser.MAX_REROLLS;
                for (var n = 0; n < limit && reroll.Matches(die.Value); n++)
                {
                    (die.Rerolled ??= []).Add(die.Value);
                    die.Value = Draw(group);
                }
            }

            dice.Add(die);

            if (!group.Explodes)
                continue;

            // the new die follows the die which exploded, so ".rolluo" shows them in the order rolled
            var current = die;
            for (var n = 0; n < DiceParser.MAX_EXPLOSIONS && explodeOn.Matches(current.Value); n++)
            {
                current.Exploded = true;
                current = new RolledDie { Value = Draw(group) };
                dice.Add(current);
            }
        }

        if (group.Keep is { } keep)
            ApplyKeep(dice, keep);

        long value = 0;
        foreach (var die in dice)
        {
            if (die.Dropped)
                continue;

            if (group.IsD20)
                die.Crit = die.Value switch
                {
                    20 => DiceCrit.Hit,
                    1 => DiceCrit.Miss,
                    _ => DiceCrit.None
                };

            if (group.Success is { } success)
            {
                if (success.Matches(die.Value))
                    value++;

                if (group.Failure is { } failure && failure.Matches(die.Value))
                    value--;
            }
            else
                value += die.Value;
        }

        _groups.Add(new(group, dice, value));
        return value;
    }

    private int Draw(DiceGroup group)
    {
        if (_rolled >= DiceParser.MAX_TOTAL_DICE)
            throw DiceParser.Error(DiceErrorKind.TotalDice, group.Pos, group.Len, "6x 4d6dl1");

        _rolled++;
        return _rng.Next(group.Min, group.Max);
    }

    // A count larger than the group keeps or drops all dice.
    private static void ApplyKeep(List<RolledDie> dice, DiceKeep keep)
    {
        var order = new int[dice.Count];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;

        // lowest first, and the earlier die first on a tie
        Array.Sort(order, (a, b) => dice[a].Value != dice[b].Value
            ? dice[a].Value.CompareTo(dice[b].Value)
            : a.CompareTo(b));

        var n = order.Length;
        var count = Math.Min(keep.Count, n);
        var (from, to) = keep.Kind switch
        {
            DiceKeepKind.KeepHighest => (0, n - count),
            DiceKeepKind.KeepLowest => (count, n),
            DiceKeepKind.DropHighest => (n - count, n),
            _ => (0, count)
        };

        for (var i = from; i < to; i++)
            dice[order[i]].Dropped = true;
    }
}
