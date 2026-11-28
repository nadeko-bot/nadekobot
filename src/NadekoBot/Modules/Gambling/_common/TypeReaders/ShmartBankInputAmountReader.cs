using NadekoBot.Modules.Gambling.Bank;

namespace NadekoBot.Common.TypeReaders;

public sealed class ShmartBankInputAmountReader : BaseShmartInputAmountReader
{
    private readonly IBankService _bank;

    public ShmartBankInputAmountReader(IBankService bank, DbService db, IBotStrings strings)
        : base(db, strings)
    {
        _bank = bank;
    }

    protected override Task<long> Cur(ICommandContext ctx)
        => _bank.GetBalanceAsync(ctx.User.Id);
}
