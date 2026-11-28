using NadekoBot.Common.Calc;
using NadekoBot.Db.Models;
using OneOf;

namespace NadekoBot.Common.TypeReaders;

public class BaseShmartInputAmountReader
{
    protected readonly DbService _db;
    private readonly IBotStrings _strings;

    public BaseShmartInputAmountReader(DbService db, IBotStrings strings)
    {
        _db = db;
        _strings = strings;
    }

    // A constant amount needs no balance, and input which is no amount (a mention) makes no balance query.
    public async ValueTask<OneOf<long, OneOf.Types.Error<string>>> ReadAsync(ICommandContext context, string input)
    {
        var kind = AmountExpression.TryRead(input, out var amount);
        if (kind == AmountKind.Invalid)
            return Invalid(context, input);

        if (kind == AmountKind.Constant)
            return amount;

        var balance = await Cur(context);
        if (!AmountExpression.TryEvaluate(input, balance, out amount))
            return Invalid(context, input);

        return amount;
    }

    protected virtual async Task<long> Cur(ICommandContext ctx)
    {
        await using var uow = _db.GetDbContext();
        return await uow.Set<DiscordUser>().GetUserCurrencyAsync(ctx.User.Id);
    }

    private OneOf.Types.Error<string> Invalid(ICommandContext ctx, string input)
    {
        var shown = input;
        if (input.Length > AmountExpression.MAX_LENGTH)
        {
            // do not cut an emoji in half
            var cut = char.IsHighSurrogate(input[AmountExpression.MAX_LENGTH - 1])
                ? AmountExpression.MAX_LENGTH - 1
                : AmountExpression.MAX_LENGTH;
            shown = input[..cut] + "...";
        }

        // a backtick would end the code span
        shown = shown.Replace('`', '\'');
        return new(_strings.GetText(strs.amount_invalid(Format.Code(shown)), ctx.Guild?.Id));
    }
}
