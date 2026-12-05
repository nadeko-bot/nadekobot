using System.Globalization;
using NadekoBot.Modules.Gambling.Dice;

namespace NadekoBot.Modules.Gambling;

public partial class Gambling
{
    public partial class DiceRollCommands
    {
        private static readonly NadekoRandom _numberRng = new();

        // The replies answer the command message, and ping nobody, also not its author.
        private static readonly AllowedMentions _noPing = new(AllowedMentionTypes.None) { MentionRepliedUser = false };

        [Cmd]
        public Task Roll([Leftover] string expression)
            => RollNotationAsync(expression, true, "roll");

        [Cmd]
        public Task Rolluo([Leftover] string expression)
            => RollNotationAsync(expression, false, "rolluo");

        [Cmd]
        public async Task Nroll([Leftover] string range)
        {
            var input = range.Trim();
            var error = DiceRange.Parse(input, out var min, out var max);
            if (error.IsError)
            {
                await Response().Error(GetDiceErrorText(input, error, "nroll")).Mentions(_noPing).SendAsync();
                return;
            }

            var value = _numberRng.NextLong(min, (long)max + 1);
            var eb = CreateEmbed()
                     .WithOkColor()
                     .WithAuthor(ctx.User)
                     .WithDescription(GetText(strs.nroll_result(
                         Invariant(min),
                         Invariant(max),
                         Format.Bold(Invariant(value)))));

            await Response().Embed(eb).Mentions(_noPing).SendAsync();
        }

        private async Task RollNotationAsync(string expression, bool sorted, string command)
        {
            var result = DiceRoller.Roll(expression, NadekoDiceRandom.Instance);
            if (result.Error.IsError)
            {
                await Response().Error(GetDiceErrorText(result.Input, result.Error, command)).Mentions(_noPing).SendAsync();
                return;
            }

            var texts = new DiceRollTexts(
                GetText(strs.total),
                GetText(strs.dice_critical_hit),
                GetText(strs.dice_critical_miss),
                n => GetText(strs.dice_more(n)));

            var eb = CreateEmbed()
                     .WithOkColor()
                     .WithAuthor(ctx.User)
                     .WithDescription(DiceRollFormatter.Format(result, sorted, texts));

            // A title shows a mention as plain text, and the reply allows no mentions.
            if (result.Expression?.Label is { } label)
                eb.WithTitle(Format.Sanitize(label).SanitizeAllMentions());

            await Response().Embed(eb).Mentions(_noPing).SendAsync();
        }

        private string GetDiceErrorText(string input, DiceError error, string command)
        {
            var message = error.Kind switch
            {
                DiceErrorKind.TooLong => GetText(strs.dice_err_too_long(DiceParser.MAX_EXPRESSION_LENGTH)),
                DiceErrorKind.LabelTooLong => GetText(strs.dice_err_label(DiceParser.MAX_LABEL_LENGTH)),
                DiceErrorKind.TooDeep => GetText(strs.dice_err_depth(DiceParser.MAX_DEPTH)),
                DiceErrorKind.TooManyGroups => GetText(strs.dice_err_groups(DiceParser.MAX_GROUPS)),
                DiceErrorKind.GroupDice => GetText(strs.dice_err_group_dice(DiceParser.MAX_GROUP_DICE)),
                DiceErrorKind.TotalDice => GetText(strs.dice_err_total_dice(DiceParser.MAX_TOTAL_DICE)),
                DiceErrorKind.Sides => GetText(strs.dice_err_sides(N0(DiceParser.MAX_SIDES))),
                DiceErrorKind.AlwaysExplodes => GetText(strs.dice_err_always_explode),
                DiceErrorKind.AlwaysRerolls => GetText(strs.dice_err_always_reroll),
                DiceErrorKind.NumberTooLarge => GetText(strs.dice_err_number(N0(DiceParser.MAX_NUMBER))),
                DiceErrorKind.DivideByZero => GetText(strs.dice_err_div_zero),
                DiceErrorKind.Overflow => GetText(strs.dice_err_overflow(N0(long.MinValue), N0(long.MaxValue))),
                DiceErrorKind.Repeat => GetText(strs.dice_err_repeat(DiceParser.MAX_REPEAT)),
                DiceErrorKind.ModifierTwice => GetText(strs.dice_err_twice),
                DiceErrorKind.FailureWithoutSuccess => GetText(strs.dice_err_failure),
                DiceErrorKind.AdvantageWithoutD20 => GetText(strs.dice_err_no_d20),
                DiceErrorKind.RangeOrder => GetText(strs.nroll_err_order),
                DiceErrorKind.RangeTooLarge => GetText(strs.nroll_err_range(N0(int.MinValue), N0(int.MaxValue))),
                _ => GetText(strs.dice_err_syntax(error.Pos + 1))
            };

            var text = message
                       + "\n"
                       + DiceRollFormatter.ErrorMarker(input, error.Pos, error.Len)
                       + "\n"
                       + GetText(strs.dice_example(Format.Code($"{prefix}{command} {error.Example}")));

            // A long server prefix or translation must not stop the error reply.
            return text.Length <= EmbedBuilder.MaxDescriptionLength
                ? text
                : text[..EmbedBuilder.MaxDescriptionLength];
        }

        private string N0(long value)
            => value.ToString("N0", Culture);

        private static string Invariant(long value)
            => value.ToString(CultureInfo.InvariantCulture);
    }
}
