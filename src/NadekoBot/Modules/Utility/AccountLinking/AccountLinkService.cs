using System.Security.Cryptography;
using System.Text.RegularExpressions;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NadekoBot.Common.Configs;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using NadekoBot.Db.UserData;
using NadekoBot.Services.Currency;

namespace NadekoBot.Modules.Utility.AccountLinking;

public enum LinkCodeStatus : byte
{
    Valid,
    Wrong,
    SamePlatform,
    TooManyTries
}

public enum LinkResult : byte
{
    Linked,
    AlreadyLinked,
    UnfinishedGame,
    OwnsClub
}

public sealed record LinkCode(ulong UserId, string Name);

public readonly record struct MemberLinked(ulong FluxerId, ulong DiscordId);

public readonly record struct LinkedData(long Wallet, long Bank, long Xp);

public sealed partial class AccountLinkService : INService, IReadyExecutor, IExecOnMessage
{
    public const int MAX_WRONG_TRIES = 5;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

    // Work which began before the link can still write a row for the Fluxer id, for example a payout or a queue of XP.
    private static readonly TimeSpan _settleTime = TimeSpan.FromMinutes(15);

    private const int CODE_LENGTH = 8;

    // Without letters and numbers which look the same.
    private const string CODE_LETTERS = "abcdefghjkmnpqrstuvwxyz23456789";

    private static readonly TypedKey<MemberLinked> _linkedKey = new("account.linked");
    private static readonly TxData _txData = new(UserMerge.TX_TYPE, "fluxer");

    private readonly DbService _db;
    private readonly IBotCache _cache;
    private readonly IPubSub _pubSub;
    private readonly AccountLinks _links;
    private readonly ShardData _shardData;
    private readonly PlatformClients _clients;
    private readonly BotConfigService _config;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;

    // Before each service which can stop the message.
    public int Priority
        => int.MaxValue;

    public AccountLinkService(
        DbService db,
        IBotCache cache,
        IPubSub pubSub,
        AccountLinks links,
        ShardData shardData,
        PlatformClients clients,
        BotConfigService config,
        IServiceProvider services,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _cache = cache;
        _pubSub = pubSub;
        _links = links;
        _shardData = shardData;
        _clients = clients;
        _config = config;
        _services = services;
        _time = timeProvider ?? TimeProvider.System;

        _pubSub.Sub(_linkedKey, OnMemberLinkedAsync);
    }

    public async Task OnReadyAsync()
    {
        if (!_shardData.IsFluxer)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _time);
        do
        {
            try
            {
                await SettleAsync();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not move the late data of linked accounts. The bot tries again");
            }
        } while (await timer.WaitForNextTickAsync());
    }

    public bool IsLinked(ulong userId)
        => _links.IsLinked(userId);

    /// <summary>A new code replaces the old code of the same member.</summary>
    public async Task<string> CreateCodeAsync(ulong userId, string name)
    {
        var code = RandomNumberGenerator.GetString(CODE_LETTERS, CODE_LENGTH);
        if (await _cache.GetOrDefaultAsync(OwnerKey(userId)) is { } old)
            await _cache.RemoveAsync(CodeKey(old));

        await _cache.AddAsync(OwnerKey(userId), code, CodeLifetime);
        await _cache.AddAsync(CodeKey(code), new LinkCode(userId, name), CodeLifetime);
        return code;
    }

    public async Task<bool> CancelCodeAsync(string code)
        => IsPossibleCode(code) && await _cache.RemoveAsync(CodeKey(code));

    // The command does not run in each channel, but everybody there can read the code.
    public async ValueTask<bool> ExecOnMessageAsync(IGuild? guild, IUserMessage msg)
    {
        if (guild is null || !_clients.HasBoth)
            return false;

        foreach (Match match in PostedCodeRegex().Matches(msg.Content))
            await CancelCodeAsync(match.Groups["code"].Value.ToLowerInvariant());

        return false;
    }

    /// <summary>A valid code works for the first caller only.</summary>
    public async Task<(LinkCodeStatus Status, LinkCode? Code)> TakeCodeAsync(ulong userId, string code)
    {
        // The place is taken before the code is read, so many tries at the same time cannot pass the limit.
        if (await TakeTryInternalAsync(userId) is not { } tryKey)
            return (LinkCodeStatus.TooManyTries, null);

        if (!IsPossibleCode(code) || await _cache.GetOrDefaultAsync(CodeKey(code)) is not { } found)
            return (LinkCodeStatus.Wrong, null);

        await _cache.RemoveAsync(tryKey);
        if (FluxerIdMap.IsFluxer(found.UserId) == FluxerIdMap.IsFluxer(userId))
            return (LinkCodeStatus.SamePlatform, null);

        return await CancelCodeAsync(code) ? (LinkCodeStatus.Valid, found) : (LinkCodeStatus.Wrong, null);
    }

    public async Task<LinkedData> GetDataAsync(ulong userId)
    {
        await using var ctx = _db.GetDbContext();
        var user = await ctx.GetTable<DiscordUser>()
            .Where(x => x.UserId == userId)
            .Select(static x => new { x.CurrencyAmount, x.TotalXp })
            .FirstOrDefaultAsyncLinqToDB();
        var bank = await ctx.GetTable<BankUser>()
            .Where(x => x.UserId == userId)
            .Select(static x => x.Balance)
            .FirstOrDefaultAsyncLinqToDB();

        return new(user?.CurrencyAmount ?? 0, bank, user?.TotalXp ?? 0);
    }

    public async Task<LinkResult> LinkAsync(ulong fluxerId, ulong discordId)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using (var ctx = _db.GetDbContext())
        {
            await using var tx = await ctx.Database.BeginTransactionAsync();
            var links = ctx.GetTable<LinkedAccount>();
            if (await links.CountAsyncLinqToDB(x => x.FluxerUserId == fluxerId || x.DiscordUserId == discordId) > 0)
                return LinkResult.AlreadyLinked;

            var merged = await UserMerge.RunAsync(ctx, fluxerId, discordId, true, _txData);
            if (merged != UserMergeResult.Merged)
                return merged == UserMergeResult.OwnsClub ? LinkResult.OwnsClub : LinkResult.UnfinishedGame;

            await links.InsertAsync(() => new LinkedAccount
            {
                FluxerUserId = fluxerId,
                DiscordUserId = discordId,
                DateAdded = now,
                IsSettled = false
            });
            await tx.CommitAsync();
        }

        _links.Add(fluxerId, discordId);
        Log.Information("Linked the Fluxer account {FluxerUserId} to the Discord account {DiscordUserId}", fluxerId, discordId);

        if (_config.Data.ForwardOptOutOwnerIds.Contains(fluxerId))
        {
            _config.ModifyConfig(x =>
            {
                x.ForwardOptOutOwnerIds.Remove(fluxerId);
                if (!x.ForwardOptOutOwnerIds.Contains(discordId))
                    x.ForwardOptOutOwnerIds.Add(discordId);
            });
        }

        await _pubSub.Pub(_linkedKey, new MemberLinked(fluxerId, discordId));
        return LinkResult.Linked;
    }

    /// <summary>Moves the data which came after the link. Returns the number of links which are done.</summary>
    public async Task<int> SettleAsync()
    {
        List<LinkedAccount> open;
        await using (var ctx = _db.GetDbContext())
        {
            open = await ctx.GetTable<LinkedAccount>()
                .Where(static x => !x.IsSettled)
                .ToListAsyncLinqToDB();
        }

        var settled = 0;
        foreach (var link in open)
        {
            await using var ctx = _db.GetDbContext();
            await using var tx = await ctx.Database.BeginTransactionAsync();
            var result = await UserMerge.RunAsync(ctx, link.FluxerUserId, link.DiscordUserId, false, _txData);
            if (result != UserMergeResult.Merged)
            {
                Log.Warning("Could not move the late data of the linked account {FluxerUserId}: {Result}", link.FluxerUserId, result);
                continue;
            }

            if (_time.GetUtcNow().UtcDateTime - link.DateAdded >= _settleTime)
            {
                settled += await ctx.GetTable<LinkedAccount>()
                    .Where(x => x.FluxerUserId == link.FluxerUserId)
                    .Set(static x => x.IsSettled, true)
                    .UpdateAsync();
            }

            await tx.CommitAsync();
        }

        return settled;
    }

    private async ValueTask OnMemberLinkedAsync(MemberLinked link)
    {
        foreach (var executor in _services.GetServices<IMemberLinkExecutor>())
        {
            try
            {
                await executor.OnMemberLinkedAsync(link.FluxerId, link.DiscordId);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "{Service} could not use the new link of an account", executor.GetType().Name);
            }
        }
    }

    private async Task<TypedKey<bool>?> TakeTryInternalAsync(ulong userId)
    {
        for (var i = 0; i < MAX_WRONG_TRIES; i++)
        {
            var key = new TypedKey<bool>($"link:try:{userId}:{i}");
            if (await _cache.AddAsync(key, true, CodeLifetime, overwrite: false))
                return key;
        }

        return null;
    }

    [GeneratedRegex(@"link(?:account)?\W+(?<code>[a-hjkmnp-z2-9]{8})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PostedCodeRegex();

    private static bool IsPossibleCode(string code)
        => code.Length == CODE_LENGTH && !code.AsSpan().ContainsAnyExcept(CODE_LETTERS);

    private static TypedKey<LinkCode> CodeKey(string code)
        => new($"link:code:{code}");

    private static TypedKey<string> OwnerKey(ulong userId)
        => new($"link:owner:{userId}");
}
