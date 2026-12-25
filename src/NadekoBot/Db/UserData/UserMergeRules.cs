using System.Collections.Frozen;

namespace NadekoBot.Db.UserData;

/// <summary>
/// How the rows of one account join the rows of another one.
/// Key holds the other columns of a unique key with the user column. When both accounts have a row with the same key,
/// the row of the target stays, with the Sum columns added up and the higher value of the Max columns.
/// </summary>
public sealed record UserMergeRule(
    string Table,
    string UserColumn,
    string[]? Key = null,
    string[]? Sum = null,
    string[]? Max = null,
    string? ExtraWhere = null);

public static class UserMergeRules
{
    // The merge handles DiscordUser and the club tables on its own, because clubs point to the row and not to the member.
    public static readonly UserMergeRule[] All =
    [
        new("AnimalRaceEntry", "UserId", ["GuildId"]),
        new("AutoTranslateUsers", "UserId", ["ChannelId"]),
        new("BankUsers", "UserId", [], ["Balance"]),
        new("BlackjackStake", "UserId"),
        new("CurrencyTransactions", "UserId"),
        new("CurrencyTransactions", "OtherId"),
        new("FishCatch", "UserId", ["FishId"], ["Count"], ["MaxStars"]),
        new("GiveawayUser", "UserId", ["GiveawayId"]),
        new("LineUpUser", "UserId", ["GuildId", "ChannelId"]),
        new("MusicPlaylists", "AuthorId"),
        new("MutedUserId", "UserId", ["GuildId"]),
        new("NCPixel", "OwnerId"),
        new("Patrons", "UserId", []),
        new("PlantedCurrency", "UserId"),
        new("Quotes", "AuthorId"),
        new("Rakeback", "UserId", [], ["Amount"]),
        new("Reminders", "UserId"),
        new("Reminders", "ChannelId", ExtraWhere: "\"IsPrivate\""),
        new("RewardedUsers", "UserId"),
        new("ScheduledCommand", "UserId"),
        new("ShopEntry", "AuthorId"),
        new("SlowmodeIgnoredUser", "UserId", ["GuildId"]),
        new("StickyRoles", "UserId", ["GuildId"]),
        new("StreamRoleBlacklistedUser", "UserId"),
        new("StreamRoleWhitelistedUser", "UserId"),
        new("TempRole", "UserId", ["GuildId", "RoleId"]),
        new("TempVoiceChannel", "OwnerId"),
        new("Todos", "UserId"),
        new("TodosArchive", "UserId"),
        new("UnbanTimer", "UserId", ["GuildId"]),
        new("UnmuteTimer", "UserId", ["GuildId", "Type"]),
        new("UserBetStats", "UserId", ["Game"], ["WinCount", "LoseCount", "TotalBet", "PaidOut"], ["MaxWin", "MaxBet"]),
        new("UserFishItem", "UserId"),
        new("UserFishStats", "UserId", [], Max: ["Skill"]),
        new("UserNotifyBlock", "UserId", ["Type"]),
        new("UserQuest", "UserId", ["QuestNumber", "DateAssigned"]),
        new("UserReputation", "UserId", ["GuildId"], ["Reputation"]),
        new("UserRole", "UserId", ["GuildId", "RoleId"]),
        new("UserTimezone", "UserId", []),
        new("UserXpStats", "UserId", ["GuildId"], ["Xp"]),
        new("Warnings", "UserId"),

        // A cycle pays each fan a share of TotalBacked, so the balances and their total add up together.
        new("WaifuCycle", "WaifuUserId", ["CycleNumber"], ["TotalBacked"]),
        new("WaifuCycle", "ManagerUserId"),
        new("WaifuCycleSnapshot", "UserId", ["CycleNumber", "WaifuUserId"], ["SnapshotBalance"]),
        new("WaifuCycleSnapshot", "WaifuUserId", ["CycleNumber", "UserId"], ["SnapshotBalance"]),
        new("WaifuFan", "UserId", []),
        new("WaifuFan", "WaifuUserId"),
        new("WaifuGiftCount", "WaifuUserId", ["GiftItemId"], ["Count"]),
        new("WaifuInfo", "UserId", []),
        new("WaifuInfo", "ManagerUserId"),
        new("WaifuPendingPayout", "UserId", [], ["Amount"]),
        new("XpShopOwnedItem", "UserId", ["ItemType", "ItemKey"]),

        // These columns hold the id of a member, a role or a channel. Another column tells which one it is.
        new("AiAgentWhitelistEntry", "ItemId", ["Type"], ExtraWhere: "\"Type\" = 0"),
        new("Blacklist", "ItemId", ["Type"], ExtraWhere: "\"Type\" = 2"),
        new("LogIgnores", "LogItemId", ["GuildId", "ItemType"], ExtraWhere: "\"ItemType\" = 1"),
        new("Permissions", "PrimaryTargetId", ExtraWhere: "\"PrimaryTarget\" = 0"),
        new("XpExcludedItem", "ItemId", ["GuildId", "ItemType"], ExtraWhere: "\"ItemType\" = 0"),
    ];

    /// <summary>Columns with a name like a member's id, which the rules leave alone.</summary>
    public static readonly FrozenDictionary<string, string> NotMerged = new Dictionary<string, string>
    {
        ["DiscordUser.UserId"] = "the merge adds up the two rows",
        ["ClubApplicants.UserId"] = "the id of a DiscordUser row, which the merge moves",
        ["ClubBans.UserId"] = "the id of a DiscordUser row, which the merge moves",
        ["Clubs.OwnerId"] = "the id of a DiscordUser row, which the merge moves",
        ["LinkedAccount.FluxerUserId"] = "the link itself",
        ["LinkedAccount.DiscordUserId"] = "the link itself",
    }.ToFrozenDictionary();
}
