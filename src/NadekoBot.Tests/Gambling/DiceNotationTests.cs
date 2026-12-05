using System;
using System.Collections.Generic;
using System.Linq;
using NadekoBot.Modules.Gambling.Dice;
using NUnit.Framework;
using static NadekoBot.Modules.Gambling.Dice.DiceErrorKind;

namespace NadekoBot.Tests.Gambling;

public sealed class DiceNotationTests
{
    // Gives the scripted dice in order, then the fallback. Without a fallback, an extra die fails the test.
    private sealed class FixedDice(int? fallback, params int[] values) : IDiceRandom
    {
        private readonly Queue<int> _values = new(values);

        public int Left
            => _values.Count;

        public int Next(int min, int max)
        {
            if (!_values.TryDequeue(out var value))
            {
                if (fallback is not { } f)
                    throw new AssertionException("The roll used more dice than the case gives.");

                value = f;
            }

            Assert.That(value, Is.InRange(min, max), "A scripted die is outside the sides of its group.");
            return value;
        }
    }

    private static DiceRollResult Roll(string input, params int[] dice)
        => DiceRoller.Roll(input, new FixedDice(null, dice));

    [Test]
    public void Notation_RollsEachFormWithItsRules()
    {
        (string Input, int[] Dice, long Total, string Text)[] cases =
        [
            ("d20", [13], 13, "1d20"),
            ("2d6+3", [2, 5], 10, "2d6 + 3"),
            ("1 + 2 * 3", [], 7, "1 + 2 * 3"),
            ("(1+2)*3", [], 9, "(1 + 2) * 3"),
            ("10-2-3", [], 5, "10 - 2 - 3"),
            ("7/2", [], 3, "7 / 2"),
            ("-7/2", [], -4, "-7 / 2"),
            ("-1000000", [], -1_000_000, "-1000000"),
            ("d%", [57], 57, "1d100"),
            ("4dF", [-1, 0, 1, 1], 1, "4dF"),
            // a reroll once keeps the new die, also when it matches again
            ("2d6ro<2", [1, 2, 5], 7, "2d6ro<2"),
            ("1d6r<2", [1, 2, 1, 6], 6, "1d6r<2"),
            ("1d20r1", [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1], 1, "1d20r1"),
            ("3d6!", [6, 6, 4, 2, 3], 21, "3d6!"),
            ("1d6!", [6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6], 66, "1d6!"),
            ("2d20kh", [5, 17], 17, "2d20kh1"),
            ("4d6dl1", [3, 1, 4, 6], 13, "4d6dl1"),
            ("4d6kl1", [3, 1, 4, 6], 1, "4d6kl1"),
            ("4d6dh1", [3, 1, 4, 6], 8, "4d6dh1"),
            ("3d6kh5", [2, 3, 4], 9, "3d6kh5"),
            ("3d6dl5", [2, 3, 4], 0, "3d6dl5"),
            ("5d10>8", [9, 3, 10, 8, 1], 3, "5d10>8"),
            ("5d10>8f1", [9, 3, 10, 8, 1], 2, "5d10>8f1"),
            ("5d10<3", [9, 3, 10, 8, 1], 2, "5d10<3"),
            ("1d20+5 adv", [3, 18], 23, "2d20kh1 + 5"),
            ("D20 DIS", [3, 18], 3, "2d20kl1"),
            ("adv", [7, 12], 12, "2d20kh1"),
            ("4D6 KH3 Strength", [3, 1, 4, 6], 13, "4d6kh3"),
            // a word after a group which is only modifiers is read as modifiers
            ("1d20 r1 lucky", [1, 15], 15, "1d20r1")
        ];

        foreach (var (input, dice, total, text) in cases)
        {
            var rng = new FixedDice(null, dice);
            var res = DiceRoller.Roll(input, rng);
            Assert.That(res.Error.Kind, Is.EqualTo(None), input);
            Assert.That(res.Rolls.Single().Total, Is.EqualTo(total), input);
            Assert.That(res.Expression!.Text, Is.EqualTo(text), input);
            Assert.That(rng.Left, Is.Zero, input);
        }

        var labeled = Roll("1d20+5 to hit", 10);
        Assert.That(labeled.Rolls.Single().Total, Is.EqualTo(15));
        Assert.That(labeled.Expression!.Label, Is.EqualTo("to hit"));
        Assert.That(Roll("4D6 KH3 Strength", 3, 1, 4, 6).Expression!.Label, Is.EqualTo("Strength"));
        Assert.That(Roll("1d20 2nd attack", 4).Expression!.Label, Is.EqualTo("2nd attack"));

        var repeat = Roll("3x 1d6", 1, 2, 3);
        Assert.That(repeat.Expression!.Repeat, Is.EqualTo(3));
        Assert.That(repeat.Rolls.Select(x => x.Total), Is.EqualTo(new long[] { 1, 2, 3 }));

        // only a kept d20 can be a crit
        var crit = Roll("2d20kh1", 20, 1).Rolls.Single().Groups.Single().Dice;
        Assert.That(crit.Select(x => (x.Value, x.Dropped, x.Crit)),
            Is.EqualTo(new[] { (20, false, DiceCrit.Hit), (1, true, DiceCrit.None) }));

        (string Input, int Min, int Max)[] ranges =
        [
            ("10", 0, 10), ("-10", -10, 0), ("5-15", 5, 15), ("-5--1", -5, -1), ("-3-3", -3, 3),
            ("2147483647", 0, int.MaxValue), ("-2147483648-2147483647", int.MinValue, int.MaxValue)
        ];

        foreach (var (input, min, max) in ranges)
        {
            Assert.That(DiceRange.Parse(input, out var lo, out var hi).Kind, Is.EqualTo(None), input);
            Assert.That((lo, hi), Is.EqualTo((min, max)), input);
        }
    }

    [Test]
    public void BadInput_NamesTheLimitAndWhereTheReadingStopped()
    {
        (string Input, DiceErrorKind Kind, int Pos)[] cases =
        [
            ("2d6+x", Syntax, 4),
            ("2d6k3", Syntax, 4),
            ("(1+2", Syntax, 4),
            ("1d20+5to hit", Syntax, 6),
            ("6x", Syntax, 2),
            ("1" + string.Concat(Enumerable.Repeat("+1", 100)), TooLong, 200),
            ("1d6 " + new string('a', 101), LabelTooLong, 4),
            (string.Join("+", Enumerable.Repeat("d6", 21)), TooManyGroups, 60),
            ("101d6", GroupDice, 0),
            ("0d6", GroupDice, 0),
            ("2x 100d6+d6", TotalDice, 9),
            ("1d0", Sides, 2),
            ("1d100001", Sides, 2),
            ("1d1!", AlwaysExplodes, 3),
            ("1d6!>1", AlwaysExplodes, 3),
            ("1d6r<6", AlwaysRerolls, 3),
            ("1000001", NumberTooLarge, 0),
            ("1/0", DivideByZero, 1),
            ("1000000*1000000*1000000*1000000", Overflow, 23),
            ("((((((((((( 1 )))))))))))", TooDeep, 10),
            ("11x d6", Repeat, 0),
            ("2d6r1r2", ModifierTwice, 5),
            ("5d10f1", FailureWithoutSuccess, 0),
            ("1d6 adv", AdvantageWithoutD20, 4),
            // a label cannot start with dice, or with an operator and a number
            ("2 d6", Syntax, 2),
            ("1d20 2d6 fire", Syntax, 5),
            ("1d20 adv + 5", Syntax, 9)
        ];

        foreach (var (input, kind, pos) in cases)
        {
            var err = DiceRoller.Roll(input, new FixedDice(1)).Error;
            Assert.That((err.Kind, err.Pos), Is.EqualTo((kind, pos)), input);
            Assert.That(err.Example, Is.Not.Empty, input);
        }

        // the error reply shows only the text around a long marked part
        var longLabel = DiceRoller.Roll("1d20 " + new string('a', 3000), new FixedDice(null));
        var longRange = new string('0', 3000) + "5-1";
        var rangeError = DiceRange.Parse(longRange, out _, out _);
        Assert.That((longLabel.Error.Kind, rangeError.Kind), Is.EqualTo((LabelTooLong, RangeOrder)));
        Assert.That(DiceRollFormatter.ErrorMarker(longLabel.Input, longLabel.Error.Pos, longLabel.Error.Len).Length,
            Is.LessThan(300));
        Assert.That(DiceRollFormatter.ErrorMarker(longRange, rangeError.Pos, rangeError.Len).Length, Is.LessThan(300));

        // rerolls and explosions count toward the 200 dice of a command
        var exploding = DiceRoller.Roll("100d6!", new FixedDice(6));
        Assert.That((exploding.Error.Kind, exploding.Error.Pos), Is.EqualTo((TotalDice, 0)));

        (string Input, DiceErrorKind Kind, int Pos)[] ranges =
        [
            ("5-1", RangeOrder, 0), ("2147483648", RangeTooLarge, 0), ("1--2147483649", RangeTooLarge, 2),
            ("1-x", Syntax, 2), ("+5", Syntax, 0)
        ];

        foreach (var (input, kind, pos) in ranges)
        {
            var err = DiceRange.Parse(input, out _, out _);
            Assert.That((err.Kind, err.Pos), Is.EqualTo((kind, pos)), input);
        }
    }

    [Test]
    public void Reply_MarksTheDiceAndShortensALongList()
    {
        var texts = new DiceRollTexts("Total", "critical hit", "critical miss", n => $"... and {n} more dice");

        string Show(string input, bool sorted, params int[] dice)
            => DiceRollFormatter.Format(Roll(input, dice), sorted, texts);

        // .roll lists the dice from lowest to highest, .rolluo in the order rolled
        Assert.That(Show("4d6dl1", true, 3, 1, 4, 6), Does.Contain("~~1~~, 3, 4, 6"));
        Assert.That(Show("4d6dl1", false, 3, 1, 4, 6), Does.Contain("3, ~~1~~, 4, 6"));
        Assert.That(Show("1d6r1", true, 1, 4), Does.Contain("~~1~~ 4"));
        Assert.That(Show("3d6!", false, 6, 4, 2, 3), Does.Contain("6!, 4, 2, 3"));
        Assert.That(Show("3dF", false, -1, 0, 1), Does.Contain("[-], [ ], [+]"));

        var crit = Show("2d20kh1+5", true, 20, 1);
        Assert.That(crit, Does.StartWith("`2d20kh1 + 5`"));
        Assert.That(crit, Does.Contain("~~1~~, **20**"));
        Assert.That(crit, Does.EndWith("\nTotal: 20 + 5 = **25** (critical hit)"));
        Assert.That(crit, Does.Not.Contain("critical miss"));
        Assert.That(Show("1d20", true, 1), Does.Contain("**1**").And.Contain("critical miss"));

        var repeat = Show("3x 1d6", true, 1, 2, 3);
        Assert.That(repeat, Does.StartWith("`3x 1d6`"));
        Assert.That(repeat, Does.Contain("\n#2: 2 = **2**"));

        // a total of more than one dice group shows its math, with the success count as the value of a group
        Assert.That(Show("2d6+3", true, 2, 5), Does.EndWith("\nTotal: 7 + 3 = **10**"));
        Assert.That(Show("(1d8+2)*2", true, 5), Does.EndWith("\nTotal: (5 + 2) * 2 = **14**"));
        Assert.That(Show("1d20+5 adv", true, 4, 11), Does.EndWith("\nTotal: 11 + 5 = **16**"));
        Assert.That(Show("2d6-1d4", true, 2, 5, 3), Does.EndWith("\nTotal: 7 - 3 = **4**"));
        Assert.That(Show("5d10>8+1", true, 9, 3, 10, 8, 1), Does.EndWith("\nTotal: 3 + 1 = **4**"));
        Assert.That(Show("1d6-4dF", true, 3, -1, -1, 0, 1), Does.EndWith("\nTotal: 3 - (-1) = **4**"));
        Assert.That(Show("3d6", true, 1, 2, 3), Does.EndWith("\nTotal: **6**"));
        Assert.That(Show("5d10>8", true, 9, 3, 10, 8, 1), Does.EndWith("\nTotal: **3**"));
        Assert.That(Show("4dF", true, -1, 0, 1, 1), Does.EndWith("\nTotal: **1**"));
        Assert.That(Show("2x 2d6+3", true, 2, 5, 6, 6), Does.EndWith("\n#1: 2, 5 = 7 + 3 = **10**\n#2: 6, 6 = 12 + 3 = **15**"));
        Assert.That(Show("2x 1d20+1d4+2", true, 11, 3, 20, 1), Does.EndWith(
            "\n#2: `1d20` **20** `1d4` 1 = 20 + 1 + 2 = **23** (critical hit)"));

        // the list ends early, and the total stays
        var many = DiceRoller.Roll("100d6", new FixedDice(3));
        var shortened = DiceRollFormatter.Format(many, true, texts, 150);
        Assert.That(shortened.Length, Is.LessThanOrEqualTo(150));
        Assert.That(shortened, Does.Contain("more dice"));
        Assert.That(shortened, Does.EndWith("Total: **300**"));

        var repeated = DiceRoller.Roll("10x 20d100000", new FixedDice(99_999));
        var lines = DiceRollFormatter.Format(repeated, false, texts, 400);
        Assert.That(lines.Length, Is.LessThanOrEqualTo(400));
        Assert.That(lines, Does.Contain("\n#10: **1999980**"));

        // 10 lines of long math do not fit, so the lines show only the dice and the totals
        var longMath = DiceRoller.Roll("10x 1d6" + string.Concat(Enumerable.Repeat("+1", 96)), new FixedDice(3));
        var mathless = DiceRollFormatter.Format(longMath, true, texts);
        Assert.That(mathless.Length, Is.LessThanOrEqualTo(4096));
        Assert.That(mathless, Does.EndWith("\n#9: 3 = **99**\n#10: 3 = **99**"));
    }
}
