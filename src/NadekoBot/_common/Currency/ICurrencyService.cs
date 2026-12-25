using NadekoBot.Db.Models;
using NadekoBot.Services.Currency;

namespace NadekoBot.Services;

public interface ICurrencyService
{
    Task<IWallet> GetWalletAsync(ulong userId, CurrencyType type = CurrencyType.Default);

    Task AddBulkAsync(
        IReadOnlyCollection<ulong> userIds,
        long amount,
        TxData? txData,
        CurrencyType type = CurrencyType.Default);

    Task RemoveBulkAsync(
        IReadOnlyCollection<ulong> userIds,
        long amount,
        TxData? txData,
        CurrencyType type = CurrencyType.Default);

    Task AddAsync(
        ulong userId,
        long amount,
        TxData? txData);

    Task AddAsync(
        IUser user,
        long amount,
        TxData? txData);

    Task<bool> RemoveAsync(
        ulong userId,
        long amount,
        TxData? txData);

    Task<bool> RemoveAsync(
        IUser user,
        long amount,
        TxData? txData);

    Task<IReadOnlyList<DiscordUser>> GetTopRichest(IReadOnlyList<ulong> ignoreIds, int page = 0, int perPage = 9);

    Task<IReadOnlyList<CurrencyTransaction>> GetTransactionsAsync(
        ulong userId,
        int page,
        int perPage = 15);

    Task<int> GetTransactionsCountAsync(ulong userId);

    Task<bool> TransferAsync(
        IMessageSenderService sender,
        IUser from,
        IUser to,
        long amount,
        string? note,
        string formattedAmount);

    // Takes amount * toIds.Count from the giver and gives amount to each id, all or nothing.
    Task<bool> TransferToManyAsync(
        ulong fromId,
        IReadOnlyCollection<ulong> toIds,
        long amount,
        TxData fromTx,
        TxData toTx);

    Task<long> GetBalanceAsync(ulong userId);
}