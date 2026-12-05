using System.Globalization;
using System.Text;
using NadekoBot.Common.Calc;

namespace NadekoBot.Modules.Gambling.Dice;

// Localized parts of the reply. MoreDice gets the number of dice which the reply leaves out.
public sealed record DiceRollTexts(string Total, string CritHit, string CritMiss, Func<int, string> MoreDice);

public static class DiceRollFormatter
{
    // One roll shows a line for each dice group and a total line. A repeat shows one line for each roll.
    // A total of more than one dice group also shows its math, as in "7 + 3 = 10".
    public static string Format(
        DiceRollResult result,
        bool sorted,
        DiceRollTexts texts,
        int maxLength = EmbedBuilder.MaxDescriptionLength)
    {
        // 10 repeats of a long expression can make the math alone too long, and then the lines show only the totals.
        var text = Fit(result, sorted, texts, true, maxLength)
                   ?? Fit(result, sorted, texts, false, maxLength)
                   ?? new Renderer(result, sorted, texts, false, 0).Render();

        // The limits of the parser keep the parts without dice and math far below an embed description.
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    // The parts without dice always show, so the dice get the room which is left.
    private static string? Fit(DiceRollResult result, bool sorted, DiceRollTexts texts, bool math, int maxLength)
    {
        var full = new Renderer(result, sorted, texts, math, int.MaxValue).Render();
        if (full.Length <= maxLength)
            return full;

        var bare = new Renderer(result, sorted, texts, math, 0).Render();
        return bare.Length <= maxLength
            ? new Renderer(result, sorted, texts, math, maxLength - bare.Length).Render()
            : null;
    }

    // How much of the text an error shows on each side of the place where the reading stopped.
    public const int ERROR_CONTEXT = 40;

    // The marker and the text on each side of it are cut, so a long input cannot make the error reply too long.
    public static string ErrorMarker(string input, int pos, int len)
    {
        len = Math.Min(len, ERROR_CONTEXT);
        var start = Math.Max(0, pos - ERROR_CONTEXT);
        var end = Math.Min(input.Length, pos + Math.Max(len, 1) + ERROR_CONTEXT);
        if (start > 0 && char.IsLowSurrogate(input[start]))
            start++;
        if (end < input.Length && char.IsLowSurrogate(input[end]))
            end++;

        var before = start > 0 ? "..." : string.Empty;
        var after = end < input.Length ? "..." : string.Empty;
        var markLen = Math.Min(len, end - pos);
        return CalcFormatter.Marker(before + input[start..end] + after, before.Length + pos - start, markLen);
    }

    private sealed class Renderer(DiceRollResult result, bool sorted, DiceRollTexts texts, bool showMath, int budget)
    {
        private readonly StringBuilder _sb = new();
        private int _totalDice;
        private int _used;
        private int _shown;
        private int _lineCost;
        private bool _cut;

        public string Render()
        {
            var expression = result.Expression!;
            foreach (var roll in result.Rolls)
            {
                foreach (var group in roll.Groups)
                    _totalDice += group.Dice.Count;
            }

            _sb.Append('`');
            if (expression.Repeat > 1)
                _sb.Append(Invariant(expression.Repeat)).Append("x ");
            _sb.Append(expression.Text).Append('`');

            var single = result.Rolls.Count == 1;
            for (var i = 0; i < result.Rolls.Count; i++)
            {
                var roll = result.Rolls[i];
                if (single)
                {
                    // the first line already shows an expression which is one dice group
                    var named = expression.Root is not DiceGroupNode;
                    foreach (var group in roll.Groups)
                        AppendGroup(group, named ? "\n`" + group.Group + "` " : "\n");

                    _sb.Append('\n').Append(texts.Total).Append(": ");
                }
                else
                {
                    _sb.Append("\n#").Append(Invariant(i + 1)).Append(": ");
                    var lineStart = _sb.Length;

                    // the " = " after the dice is paid with the first die of the line
                    _lineCost = 3;
                    var named = roll.Groups.Count > 1;
                    for (var j = 0; j < roll.Groups.Count; j++)
                    {
                        var group = roll.Groups[j];
                        var head = (j > 0 ? " " : string.Empty) + (named ? "`" + group.Group + "` " : string.Empty);
                        AppendGroup(group, head);
                    }

                    _lineCost = 0;
                    if (_sb.Length > lineStart)
                        _sb.Append(" = ");
                }

                if (MathText(roll) is { } math)
                    _sb.Append(math).Append(" = ");

                _sb.Append("**").Append(Invariant(roll.Total)).Append("**");
                AppendCritNote(roll);
            }

            return _sb.ToString();
        }

        // "7 + 3" for "2d6 + 3". Null for one dice group, and when the math would only repeat the total ("-1d6").
        private string? MathText(DiceRoll roll)
        {
            var root = result.Expression!.Root;
            var node = root;
            while (node is DiceParenNode paren)
                node = paren.Inner;

            if (!showMath || node is DiceGroupNode)
                return null;

            var sb = new StringBuilder();
            DiceParser.Write(root, sb, group => GroupValue(roll, group));
            var math = sb.ToString();
            return string.Equals(math, Invariant(roll.Total), StringComparison.Ordinal) ? null : math;
        }

        // A negative value is in parentheses, so "3 - (-2)" does not read as "3 - -2".
        private static string GroupValue(DiceRoll roll, DiceGroup group)
        {
            foreach (var rolled in roll.Groups)
            {
                if (ReferenceEquals(rolled.Group, group))
                    return rolled.Value < 0 ? "(" + Invariant(rolled.Value) + ")" : Invariant(rolled.Value);
            }

            throw new InvalidOperationException("The roll has no value for a dice group of its expression.");
        }

        private void AppendGroup(DiceGroupRoll group, string head)
        {
            if (_cut)
                return;

            IReadOnlyList<RolledDie> dice = sorted
                ? group.Dice.OrderBy(static d => d.Value).ToList()
                : group.Dice;

            // a success count is not the sum of the dice, so the line shows it
            var tail = group.Group.Success is null ? string.Empty : " → " + Invariant(group.Value);

            for (var k = 0; k < dice.Count; k++)
            {
                var text = DieText(dice[k], group.Group.Fate);
                var cost = (k == 0 ? head.Length + _lineCost : 2)
                           + text.Length
                           + (k == dice.Count - 1 ? tail.Length : 0);

                if (_used + cost > budget)
                {
                    // a group line which did not start yet gets the note as its own line
                    _cut = true;
                    _sb.Append(k == 0 && head.StartsWith('\n') ? '\n' : ' ').Append(texts.MoreDice(_totalDice - _shown));
                    return;
                }

                _used += cost;
                if (k == 0)
                    _lineCost = 0;

                _sb.Append(k == 0 ? head : ", ").Append(text);
                _shown++;
            }

            _sb.Append(tail);
        }

        private void AppendCritNote(DiceRoll roll)
        {
            var hit = false;
            var miss = false;
            foreach (var group in roll.Groups)
            {
                foreach (var die in group.Dice)
                {
                    hit |= die.Crit == DiceCrit.Hit;
                    miss |= die.Crit == DiceCrit.Miss;
                }
            }

            if (!hit && !miss)
                return;

            _sb.Append(" (");
            if (hit)
                _sb.Append(texts.CritHit);
            if (hit && miss)
                _sb.Append(", ");
            if (miss)
                _sb.Append(texts.CritMiss);
            _sb.Append(')');
        }
    }

    private static string DieText(RolledDie die, bool fate)
    {
        var sb = new StringBuilder();
        if (die.Rerolled is { } old)
        {
            foreach (var value in old)
                sb.Append("~~").Append(Face(value, fate)).Append("~~ ");
        }

        var face = die.Exploded ? Face(die.Value, fate) + "!" : Face(die.Value, fate);
        if (die.Dropped)
            sb.Append("~~").Append(face).Append("~~");
        else if (die.Crit != DiceCrit.None)
            sb.Append("**").Append(face).Append("**");
        else
            sb.Append(face);

        return sb.ToString();
    }

    private static string Face(int value, bool fate)
        => !fate
            ? Invariant(value)
            : value switch
            {
                < 0 => "[-]",
                0 => "[ ]",
                _ => "[+]"
            };

    private static string Invariant(long value)
        => value.ToString(CultureInfo.InvariantCulture);
}
