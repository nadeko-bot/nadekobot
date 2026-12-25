using System.Text;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Gambling.Blackjack;
using NadekoBot.Modules.Gambling.Common.AnimalRacing;
using NadekoBot.Modules.Games;
using NadekoBot.Services.Currency;

namespace NadekoBot.Db.UserData;

public enum UserMergeResult : byte
{
    Merged,
    UnfinishedGame,
    OwnsClub
}

/// <summary>Moves everything of one account to another one. A second run moves only what came after the first.</summary>
public static class UserMerge
{
    public const string TX_TYPE = "link";

    private static readonly string[] _statements = BuildStatementsInternal();

    /// <summary>The caller owns the transaction, and rolls it back when the result is not Merged.</summary>
    public static async Task<UserMergeResult> RunAsync(NadekoContext ctx, ulong from, ulong to, bool refuseUnfinishedGames, TxData txData)
    {
        if (refuseUnfinishedGames
            && (await ctx.GetTable<BlackjackStake>().CountAsyncLinqToDB(x => x.UserId == from) > 0
                || await ctx.GetTable<AnimalRaceEntry>().CountAsyncLinqToDB(x => x.UserId == from) > 0))
            return UserMergeResult.UnfinishedGame;

        if (!await MergeDiscordUserInternalAsync(ctx, from, to, txData))
            return UserMergeResult.OwnsClub;

        await using var lctx = ctx.CreateLinqToDBConnection();
        var ids = new[]
        {
            new DataParameter("from", (long)from, DataType.Int64),
            new DataParameter("to", (long)to, DataType.Int64)
        };
        foreach (var sql in _statements)
            await lctx.ExecuteAsync(sql, ids);

        return UserMergeResult.Merged;
    }

    // Returns false when each account needs its own club.
    private static async Task<bool> MergeDiscordUserInternalAsync(NadekoContext ctx, ulong from, ulong to, TxData txData)
    {
        var users = ctx.GetTable<DiscordUser>();
        var source = await users
            .Where(x => x.UserId == from)
            .Select(static x => new { x.Id, x.CurrencyAmount, x.TotalXp, x.ClubId, x.IsClubAdmin })
            .FirstOrDefaultAsyncLinqToDB();
        if (source is null)
            return true;

        var target = await users
            .Where(x => x.UserId == to)
            .Select(static x => new { x.Id, x.ClubId })
            .FirstOrDefaultAsyncLinqToDB();
        if (target is null)
        {
            await users.Where(x => x.Id == source.Id).Set(static x => x.UserId, to).UpdateAsync();
            return true;
        }

        var clubs = ctx.GetTable<ClubInfo>();
        if (target.ClubId is not null && await clubs.CountAsyncLinqToDB(x => x.OwnerId == source.Id) > 0)
            return false;

        await clubs.Where(x => x.OwnerId == source.Id).Set(static x => x.OwnerId, target.Id).UpdateAsync();
        if (target.ClubId is null && source.ClubId is not null)
        {
            await users
                .Where(x => x.Id == target.Id)
                .Set(static x => x.ClubId, source.ClubId)
                .Set(static x => x.IsClubAdmin, source.IsClubAdmin)
                .UpdateAsync();
        }

        await MoveClubRowsInternalAsync(ctx, source.Id, target.Id, target.ClubId ?? source.ClubId);

        await users
            .Where(x => x.Id == target.Id)
            .Set(static x => x.TotalXp, x => x.TotalXp + source.TotalXp)
            .UpdateAsync();
        if (source.CurrencyAmount > 0)
            await DefaultWallet.AddAsync(ctx, to, source.CurrencyAmount, txData);

        await users.Where(x => x.Id == source.Id).DeleteAsync();
        return true;
    }

    private static async Task MoveClubRowsInternalAsync(NadekoContext ctx, int from, int to, int? clubId)
    {
        var bans = ctx.GetTable<ClubBans>();
        await bans
            .Where(x => x.UserId == from && bans.Any(o => o.UserId == to && o.ClubId == x.ClubId))
            .DeleteAsync();
        await bans.Where(x => x.UserId == from).Set(static x => x.UserId, to).UpdateAsync();

        // A member of a club has no open applications.
        var applicants = ctx.GetTable<ClubApplicants>();
        if (clubId is not null)
        {
            // The club took one of the two accounts, so the ban of the other one ends.
            await bans.Where(x => x.UserId == to && x.ClubId == clubId).DeleteAsync();
            await applicants.Where(x => x.UserId == from || x.UserId == to).DeleteAsync();
        }
        else
        {
            await applicants
                .Where(x => x.UserId == from && applicants.Any(o => o.UserId == to && o.ClubId == x.ClubId))
                .DeleteAsync();
            await applicants.Where(x => x.UserId == from).Set(static x => x.UserId, to).UpdateAsync();
            await applicants
                .Where(x => x.UserId == to && bans.Any(o => o.UserId == to && o.ClubId == x.ClubId))
                .DeleteAsync();
        }
    }

    private static string[] BuildStatementsInternal()
    {
        var result = new List<string>
        {
            // One background, one frame, one pole and so on is in use. Any number of potions can work at the same time.
            StopUsingInternal("XpShopOwnedItem", "IsUsing", null),
            StopUsingInternal("UserFishItem", "IsEquipped", $" AND s.\"ItemType\" <> {(int)FishItemType.Potion}")
        };

        foreach (var rule in UserMergeRules.All)
        {
            var extra = rule.ExtraWhere is { } where ? $" AND {where}" : string.Empty;
            if (rule.Key is { } key)
            {
                var same = new StringBuilder($"t.\"{rule.UserColumn}\" = @to AND s.\"{rule.UserColumn}\" = @from");
                foreach (var column in key)
                    same.Append($" AND t.\"{column}\" IS s.\"{column}\"");

                var set = (rule.Sum ?? []).Select(static x => $"\"{x}\" = t.\"{x}\" + s.\"{x}\"")
                    .Concat((rule.Max ?? []).Select(static x => $"\"{x}\" = MAX(t.\"{x}\", s.\"{x}\")"))
                    .ToArray();
                if (set.Length > 0)
                    result.Add($"UPDATE \"{rule.Table}\" AS t SET {string.Join(", ", set)} FROM \"{rule.Table}\" AS s WHERE {same}");

                result.Add($"DELETE FROM \"{rule.Table}\" AS s WHERE s.\"{rule.UserColumn}\" = @from{extra}"
                           + $" AND EXISTS (SELECT 1 FROM \"{rule.Table}\" AS t WHERE {same})");
            }

            result.Add($"UPDATE \"{rule.Table}\" SET \"{rule.UserColumn}\" = @to WHERE \"{rule.UserColumn}\" = @from{extra}");
        }

        // Nobody can back or manage themselves.
        result.Add("DELETE FROM \"WaifuFan\" WHERE \"UserId\" = @to AND \"WaifuUserId\" = @to");
        result.Add("UPDATE \"WaifuInfo\" SET \"ManagerUserId\" = NULL WHERE \"UserId\" = @to AND \"ManagerUserId\" = @to");
        return [.. result];
    }

    private static string StopUsingInternal(string table, string column, string? extra)
        => $"UPDATE \"{table}\" AS s SET \"{column}\" = 0 WHERE s.\"UserId\" = @from AND s.\"{column}\"{extra}"
           + $" AND EXISTS (SELECT 1 FROM \"{table}\" AS t WHERE t.\"UserId\" = @to AND t.\"ItemType\" = s.\"ItemType\" AND t.\"{column}\")";
}
