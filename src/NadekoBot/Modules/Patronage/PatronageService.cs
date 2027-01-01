using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;

namespace NadekoBot.Modules.Patronage;

/// <inheritdoc cref="IPatronageService"/>
public sealed class PatronageService
    : IPatronageService,
        IReadyExecutor,
        INService
{
    public event Func<Patron, Task> OnNewPatronPayment = static delegate { return Task.CompletedTask; };
    public event Func<Patron, Patron, Task> OnPatronUpdated = static delegate { return Task.CompletedTask; };
    public event Func<Patron, Task> OnPatronRefunded = static delegate { return Task.CompletedTask; };

    // this has to run right before the command
    public int Priority
        => int.MinValue;

    private readonly PatronageConfig _pConf;
    private readonly DbService _db;
    private readonly DiscordSocketClient _client;
    private readonly ISubscriptionHandler _subsHandler;

    private readonly IBotCache _cache;
    private readonly IBotCredsProvider _creds;
    private readonly IMessageSenderService _sender;
    private readonly TimeProvider _time;

    public PatronageService(
        PatronageConfig pConf,
        DbService db,
        DiscordSocketClient client,
        ISubscriptionHandler subsHandler,
        IBotCache cache,
        IBotCredsProvider creds,
        IMessageSenderService sender,
        TimeProvider? timeProvider = null)
    {
        _pConf = pConf;
        _db = db;
        _client = client;
        _subsHandler = subsHandler;
        _sender = sender;
        _cache = cache;
        _creds = creds;
        _time = timeProvider ?? TimeProvider.System;
    }

    public Task OnReadyAsync()
    {
        if (_client.ShardId != 0)
            return Task.CompletedTask;

        return Task.WhenAll(LoadSubscribersLoopAsync());
    }

    private async Task LoadSubscribersLoopAsync()
    {
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        while (await timer.WaitForNextTickAsync())
        {
            try
            {
                if (!_pConf.IsEnabled)
                    continue;

                await foreach (var batch in _subsHandler.GetPatronsAsync())
                {
                    await ProcesssPatronsAsync(batch);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error processing patrons");
            }
        }
    }

    public async Task ProcesssPatronsAsync(IReadOnlyCollection<ISubscriberData> subscribersEnum)
    {
        // process only users who have discord accounts connected
        var subscribers = subscribersEnum.Where(x => x.UserId != 0).ToArray();

        if (subscribers.Length == 0)
            return;

        var todayDate = _time.GetUtcNow().UtcDateTime.Date;
        await using var ctx = _db.GetDbContext();

        // handle paid users
        foreach (var subscriber in subscribers.Where(x => x.ChargeStatus == SubscriptionChargeStatus.Paid && x.Cents > 0))
        {
            if (subscriber.LastCharge is null)
                continue;

            var lastChargeUtc = subscriber.LastCharge.Value.ToUniversalTime();
            var validThru = subscriber.PaidThru ?? lastChargeUtc.Date.AddMonths(1);

            // a monthly payment extends benefits which are still active by one month.
            // a longer term has a known end, so it only moves the end forward
            var (extendFrom, extendBy) = subscriber.PaidThru is null
                ? (todayDate, 1)
                : (validThru, 0);
            try
            {
                var dbPatron = await ctx.GetTable<PatronUser>()
                    .FirstOrDefaultAsync(x
                        => x.UniquePlatformUserId == subscriber.UniquePlatformUserId);

                if (dbPatron is null)
                {
                    // if the user is not in the database alrady
                    dbPatron = await ctx.GetTable<PatronUser>()
                        .InsertWithOutputAsync(() => new()
                        {
                            UniquePlatformUserId = subscriber.UniquePlatformUserId,
                            UserId = subscriber.UserId,
                            AmountCents = subscriber.Cents,
                            LastCharge = lastChargeUtc,
                            ValidThru = validThru,
                        });

                    // await tran.CommitAsync();

                    var newPatron = PatronUserToPatron(dbPatron);
                    _ = SendWelcomeMessage(newPatron);
                    await OnNewPatronPayment(newPatron);
                }
                else
                {
                    if ((dbPatron.LastCharge.Year, dbPatron.LastCharge.Month)
                            .CompareTo((lastChargeUtc.Year, lastChargeUtc.Month)) < 0)
                    {
                        // user is charged again for this month
                        await ctx.GetTable<PatronUser>()
                            .Where(x => x.UniquePlatformUserId
                                        == subscriber.UniquePlatformUserId)
                            .UpdateAsync(old => new()
                            {
                                UserId = subscriber.UserId,
                                AmountCents = subscriber.Cents,
                                LastCharge = lastChargeUtc,
                                ValidThru = old.ValidThru >= extendFrom
                                    ? old.ValidThru.AddMonths(extendBy)
                                    : validThru,
                            });


                        dbPatron.UserId = subscriber.UserId;
                        dbPatron.AmountCents = subscriber.Cents;
                        dbPatron.LastCharge = lastChargeUtc;
                        dbPatron.ValidThru = dbPatron.ValidThru >= extendFrom
                            ? dbPatron.ValidThru.AddMonths(extendBy)
                            : validThru;

                        await OnNewPatronPayment(PatronUserToPatron(dbPatron));
                        continue;
                    }

                    // the user switched to a longer term, or paid again after a refund in the same month
                    var isValidThruBehind = subscriber.PaidThru is null
                        ? dbPatron.ValidThru < todayDate && dbPatron.LastCharge < lastChargeUtc
                        : dbPatron.ValidThru < validThru;

                    if (dbPatron.AmountCents != subscriber.Cents // if user changed the amount 
                        || dbPatron.UserId != subscriber.UserId // if user updated user id
                        || isValidThruBehind)
                    {
                        var cents = subscriber.Cents;
                        var newValidThru = isValidThruBehind ? validThru : dbPatron.ValidThru;
                        // the user updated the pledge or changed the connected discord account
                        await ctx.GetTable<PatronUser>()
                            .Where(x => x.UniquePlatformUserId == subscriber.UniquePlatformUserId)
                            .UpdateAsync(old => new()
                            {
                                UserId = subscriber.UserId,
                                AmountCents = cents,
                                LastCharge = lastChargeUtc,
                                ValidThru = newValidThru,
                            });

                        var newPatron = dbPatron.Clone();
                        newPatron.AmountCents = cents;
                        newPatron.UserId = subscriber.UserId;
                        newPatron.LastCharge = lastChargeUtc;
                        newPatron.ValidThru = newValidThru;

                        // idk what's going on but UpdateWithOutputAsync doesn't work properly here
                        // nor does firstordefault after update. I'm not seeing something obvious
                        await OnPatronUpdated(
                            PatronUserToPatron(dbPatron),
                            PatronUserToPatron(newPatron));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex,
                    "Unexpected error occured while processing rewards for patron {UserId}",
                    subscriber.UserId);
            }
        }

        var expiredDate = DateTime.MinValue;
        foreach (var patron in subscribers.Where(x => x.ChargeStatus == SubscriptionChargeStatus.Refunded))
        {
            // if the subscription is refunded, Disable user's valid thru 
            var changedCount = await ctx.GetTable<PatronUser>()
                .Where(x => x.UniquePlatformUserId == patron.UniquePlatformUserId
                            && x.ValidThru >= todayDate)
                .UpdateAsync(old => new()
                {
                    ValidThru = expiredDate
                });

            if (changedCount == 0)
                continue;

            var updated = await ctx.GetTable<PatronUser>()
                .Where(x => x.UniquePlatformUserId == patron.UniquePlatformUserId)
                .FirstAsync();

            await OnPatronRefunded(PatronUserToPatron(updated));
        }

        // a partial refund ends a longer term early
        foreach (var subscriber in subscribers.Where(x => x.PaidThru is not null
                                                          && x.Cents == 0
                                                          && x.ChargeStatus != SubscriptionChargeStatus.Refunded))
        {
            await ctx.GetTable<PatronUser>()
                .Where(x => x.UniquePlatformUserId == subscriber.UniquePlatformUserId
                            && x.ValidThru > todayDate)
                .UpdateAsync(_ => new()
                {
                    ValidThru = todayDate
                });
        }
    }

    public async Task<Patron?> GetPatronAsync(ulong userId)
    {
        await using var ctx = _db.GetDbContext();

        // this can potentially return multiple users if the user
        // is subscribed on multiple platforms
        // or if there are multiple users on the same platform who connected the same discord account?!
        var users = await ctx.GetTable<PatronUser>()
            .Where(x => x.UserId == userId)
            .ToListAsync();

        // first find all active subscriptions
        // and return the one with the highest amount
        var maxActive = users.Where(x => !x.ValidThru.IsBeforeToday()).MaxBy(x => x.AmountCents);
        if (maxActive is not null)
            return PatronUserToPatron(maxActive);

        // if there are no active subs, return the one with the highest amount

        var max = users.MaxBy(x => x.AmountCents);
        if (max is null)
            return default; // no patron with that name

        return PatronUserToPatron(max);
    }

    public async Task<Patron?> AddManualPatronAsync(ulong userId, long cents)
    {
        if (userId == 0 || cents <= 0 || cents > int.MaxValue)
            return null;

        var lastChargeUtc = DateTime.UtcNow;
        var todayDate = lastChargeUtc.Date;
        var dateInOneMonth = todayDate.AddMonths(1);
        var platformId = $"manual:{userId}";
        var amountCents = (int)cents;

        await using var ctx = _db.GetDbContext();

        await ctx.GetTable<PatronUser>()
            .InsertOrUpdateAsync(
                () => new()
                {
                    UniquePlatformUserId = platformId,
                    UserId = userId,
                    AmountCents = amountCents,
                    LastCharge = lastChargeUtc,
                    ValidThru = dateInOneMonth,
                },
                old => new()
                {
                    UserId = userId,
                    AmountCents = amountCents,
                    LastCharge = lastChargeUtc,
                    ValidThru = old.ValidThru >= todayDate
                        ? old.ValidThru.AddMonths(1)
                        : dateInOneMonth,
                },
                () => new()
                {
                    UniquePlatformUserId = platformId,
                });

        var dbPatron = await ctx.GetTable<PatronUser>()
            .FirstAsync(x => x.UniquePlatformUserId == platformId);

        return PatronUserToPatron(dbPatron);
    }

    public async Task<IReadOnlyList<(PatronTier Tier, IReadOnlyList<(ulong UserId, string? Username)> Patrons)>> GetActivePatronsByTierAsync()
    {
        await using var ctx = _db.GetDbContext();

        var patrons = await ctx.GetTable<PatronUser>()
            .Where(x => x.ValidThru > DateTime.UtcNow)
            .LeftJoin(ctx.GetTable<DiscordUser>(),
                (p, du) => p.UserId == du.UserId,
                (p, du) => new
                {
                    p.UserId,
                    Username = du.Username,
                    p.AmountCents,
                    p.ValidThru,
                })
            .OrderByDescending(x => x.AmountCents)
            .ThenBy(x => x.UserId)
            .ToListAsyncLinqToDB();

        return patrons
            .GroupBy(x => CalculateTierFromCents(x.AmountCents))
            .Where(static g => g.Key != PatronTier.None)
            .OrderByDescending(static g => g.Key)
            .Select(static g => (
                Tier: g.Key,
                Patrons: (IReadOnlyList<(ulong UserId, string? Username)>)g
                    .Select(static x => (x.UserId, x.Username))
                    .ToList()))
            .ToList();
    }

    private static PatronTier CalculateTierFromCents(int amountCents)
        => amountCents switch
        {
            >= 10_000 => PatronTier.C,
            >= 5_000 => PatronTier.L,
            >= 2_000 => PatronTier.XX,
            >= 1_000 => PatronTier.X,
            >= 500 => PatronTier.V,
            >= 100 => PatronTier.I,
            _ => PatronTier.None,
        };

    private Func<string, ulong, TypedKey<int>> Limitkey
        => (name, userId) => new($"patron_limit:{userId}:{name}");

    public async Task<bool> LimitHitAsync(string name, ulong userId, int defaultMax)
    {
        if (!_pConf.IsEnabled)
            return true;

        var limit = await GetUserLimit(name, userId, defaultMax);

        if (limit == -1)
            return true;
        
        var timeUntilTomorrow = (DateTime.UtcNow.Date.AddDays(1) - DateTime.UtcNow);
        var soFar = await _cache.GetOrAddAsync(Limitkey(name, userId),
            () => Task.FromResult(0),
            expiry: timeUntilTomorrow);

        if (soFar >= limit)
            return false;

        await _cache.AddAsync(Limitkey(name, userId), soFar + 1, timeUntilTomorrow, overwrite: true);
        return true;
    }

    public async Task<int> GetUserLimit(string name, ulong userId, int defaultMax)
    {
        if (!_pConf.IsEnabled || _creds.GetCreds().OwnerIds.Contains(userId))
            return defaultMax;

        var data = _pConf.Data;

        var mPatron = await GetPatronAsync(userId);

        if (mPatron is not { } patron || !patron.IsActive)
        {
            if (data.Quotas.TryGetValue(PatronTier.I, out var limits)
                && limits.TryGetValue(name, out var limit))
                return limit;

            return 0;
        }

        if (data.Quotas.TryGetValue(patron.Tier, out var plimits)
            && plimits.TryGetValue(name, out var plimit))
            return plimit;

        return 0;
    }

    private Patron PatronUserToPatron(PatronUser user)
        => new Patron()
        {
            UniquePlatformUserId = user.UniquePlatformUserId,
            UserId = user.UserId,
            Amount = user.AmountCents,
            Tier = CalculateTier(user),
            PaidAt = user.LastCharge,
            ValidThru = user.ValidThru,
        };

    private PatronTier CalculateTier(PatronUser user)
    {
        if (user.ValidThru.IsBeforeToday())
            return PatronTier.None;

        return CalculateTierFromCents(user.AmountCents);
    }

    public int PercentBonus(Patron? maybePatron)
        => maybePatron is { } user && user.ValidThru > DateTime.UtcNow
            ? PercentBonus(user.Amount)
            : 0;

    public int PercentBonus(long amount)
        => amount switch
        {
            >= 10_000 => 100,
            >= 5_000 => 50,
            >= 2_000 => 25,
            >= 1_000 => 10,
            >= 500 => 5,
            _ => 0,
        };

    private async Task SendWelcomeMessage(Patron patron)
    {
        try
        {
            var user = (IUser)_client.GetUser(patron.UserId) ?? await _client.Rest.GetUserAsync(patron.UserId);
            if (user is null)
                return;

            var eb = _sender.CreateEmbed()
                .WithOkColor()
                .WithTitle("❤️ Thank you for supporting NadekoBot! ❤️")
                .WithDescription(
                    "Your donation has been processed and you will receive the rewards shortly.\n"
                    + "You can visit <https://www.patreon.com/join/nadekobot> to see rewards for your tier. 🎉")
                .AddField("Tier", Format.Bold(patron.Tier.ToString()), true)
                .AddField("Pledge", $"**{patron.Amount / 100.0f:N1}$**", true)
                .AddField("Expires",
                    patron.ValidThru.AddDays(1).ToShortAndRelativeTimestampTag(),
                    true)
                .AddField("Instructions",
                    """
                    *- Within the next **1-2 minutes** you will have all of the benefits of the Tier you've subscribed to.*
                    *- You can use the `.patron` command in this chat to check your current quota usage for the Patron-only commands*
                    """,
                    inline: false)
                .WithFooter($"platform id: {patron.UniquePlatformUserId}");

            await _sender.Response(user).Embed(eb).SendAsync();
        }
        catch
        {
            Log.Warning("Unable to send a \"Welcome\" message to the patron {UserId}", patron.UserId);
        }
    }

    public bool IsEnabled
        => _pConf.IsEnabled;
}