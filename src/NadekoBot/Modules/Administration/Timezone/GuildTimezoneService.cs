#nullable disable
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Db.Models;
using NadekoBot.Common.ModuleBehaviors;

namespace NadekoBot.Modules.Administration.Services;

public sealed class GuildTimezoneService : ITimezoneService, IReadyExecutor, INService
{
    private readonly ConcurrentDictionary<ulong, TimeZoneInfo> _timezones = new();
    private readonly DbService _db;
    private readonly IReplacementPatternStore _repStore;
    private readonly ShardData _shardData;
    private readonly DiscordSocketClient _client;
    private readonly BotConfigService _bcs;

    private sealed record ResolvedZone(string Id, TimeZoneInfo Zone);

    private volatile ResolvedZone _botDefault = new(null, null);

    public GuildTimezoneService(
        DbService db,
        IReplacementPatternStore repStore,
        ShardData shardData,
        DiscordSocketClient client,
        BotConfigService bcs)
    {
        _db = db;
        _repStore = repStore;
        _shardData = shardData;
        _client = client;
        _bcs = bcs;
    }

    private static TimeZoneInfo TryGetById(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch
        {
            return null;
        }
    }

    private const int MAX_QUERY_LENGTH = 64;

    // Members type the query. On linux the system lookup reads a file named after the id, so text goes to it
    // only when it is a known Windows id or has the shape of a zone name ("US/Eastern", "Etc/GMT+5").
    public static TimeZoneInfo TryFindTimeZone(string input)
    {
        var query = input.AsSpan().Trim();
        if (query.IsEmpty || query.Length > MAX_QUERY_LENGTH)
            return null;

        var zones = TimeZoneInfo.GetSystemTimeZones();
        TimeZoneInfo caseMatch = null;
        foreach (var tz in zones)
        {
            if (query.Equals(tz.Id, StringComparison.Ordinal))
                return tz;

            if (caseMatch is null && query.Equals(tz.Id, StringComparison.InvariantCultureIgnoreCase))
                caseMatch = tz;
        }

        // the system list has neither Windows ids nor old aliases such as "US/Eastern" or "Etc/UTC"
        var id = query.ToString();
        if ((TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out _) || IsZoneNameShape(query))
            && TryGetById(id) is { } exact)
            return exact;

        if (caseMatch is not null)
            return caseMatch;

        TimeZoneInfo cityMatch = null;
        var cityMatches = 0;
        foreach (var tz in zones)
        {
            var zoneId = tz.Id.AsSpan();
            var city = zoneId[(zoneId.LastIndexOf('/') + 1)..];
            if (city.Length == query.Length && CityEquals(city, query))
            {
                cityMatch = tz;
                cityMatches++;
            }
        }

        return cityMatches == 1 ? cityMatch : null;
    }

    // No '.', '\' or leading '/', so the id cannot name a file outside the zone folder.
    private static bool IsZoneNameShape(ReadOnlySpan<char> id)
    {
        if (id[0] == '/')
            return false;

        foreach (var c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('/' or '_' or '-' or '+'))
                return false;
        }

        return true;
    }

    // "UTC+01:00", "UTC-03:30"
    public static string FormatUtcOffset(TimeSpan offset)
        => $"UTC{(offset < TimeSpan.Zero ? '-' : '+')}{offset.Duration():hh\\:mm}";

    private static bool CityEquals(ReadOnlySpan<char> city, ReadOnlySpan<char> query)
    {
        for (var i = 0; i < city.Length; i++)
        {
            var q = query[i] == ' ' ? '_' : query[i];
            if (char.ToUpperInvariant(city[i]) != char.ToUpperInvariant(q))
                return false;
        }

        return true;
    }

    public TimeZoneInfo GetGuildTimeZone(ulong? guildId)
    {
        if (guildId is ulong gid && _timezones.TryGetValue(gid, out var tz))
            return tz;

        return null;
    }

    // Null when bot.yml has no default or one this system does not know.
    public TimeZoneInfo GetBotDefaultTimeZone()
    {
        var id = _bcs.Data.DefaultTimezone;
        var cached = _botDefault;
        if (cached.Id == id)
            return cached.Zone;

        var zone = string.IsNullOrWhiteSpace(id) ? null : TryGetById(id);
        if (zone is null && !string.IsNullOrWhiteSpace(id))
            Log.Warning("Unknown defaultTimezone '{Id}' in bot.yml. Servers without a timezone use UTC", id);

        _botDefault = new(id, zone);
        return zone;
    }

    public TimeZoneInfo GetTimeZoneOrDefault(ulong? guildId)
        => GetGuildTimeZone(guildId) ?? GetBotDefaultTimeZone();

    public async Task SetTimeZoneAsync(ulong guildId, TimeZoneInfo tz)
    {
        var tzId = tz?.Id;
        await using (var uow = _db.GetDbContext())
        {
            await uow.EnsureGuildConfigAsync(guildId);
            await uow.GetTable<GuildConfig>()
                .Where(x => x.GuildId == guildId)
                .Set(x => x.TimeZoneId, tzId)
                .UpdateAsync();
        }

        if (tz is null)
            _timezones.TryRemove(guildId, out _);
        else
            _timezones[guildId] = tz;
    }

    public TimeZoneInfo GetTimeZoneOrUtc(ulong? guildId)
        => GetTimeZoneOrDefault(guildId) ?? TimeZoneInfo.Utc;

    public async Task<TimeZoneInfo> GetUserTimeZoneAsync(ulong userId)
    {
        string id;
        await using (var ctx = _db.GetDbContext())
        {
            id = await ctx.GetTable<UserTimezone>()
                .Where(x => x.UserId == userId)
                .Select(x => x.TimeZoneId)
                .FirstOrDefaultAsyncLinqToDB();
        }

        return id is null ? null : TryGetById(id);
    }

    public async Task SetUserTimeZoneAsync(ulong userId, TimeZoneInfo tz)
    {
        ArgumentNullException.ThrowIfNull(tz);
        if (tz.Id.Length > UserTimezone.MAX_ID_LENGTH)
            throw new ArgumentException("The time zone id is too long", nameof(tz));

        await using var ctx = _db.GetDbContext();
        await using var lctx = ctx.CreateLinqToDBConnection();

        // linq2db InsertOrUpdate is an update, then an insert, so two shards can both insert
        await lctx.ExecuteAsync(
            """
            INSERT INTO "UserTimezone" ("UserId", "TimeZoneId")
            VALUES (@userId, @tzId)
            ON CONFLICT ("UserId") DO UPDATE SET "TimeZoneId" = excluded."TimeZoneId";
            """,
            new DataParameter("@userId", (long)userId, DataType.Int64),
            new DataParameter("@tzId", tz.Id, DataType.NVarChar));
    }

    public async Task<bool> RemoveUserTimeZoneAsync(ulong userId)
    {
        await using var ctx = _db.GetDbContext();
        return await ctx.GetTable<UserTimezone>()
            .Where(x => x.UserId == userId)
            .DeleteAsync() > 0;
    }

    public async Task OnReadyAsync()
    {
        await using (var uow = _db.GetDbContext())
        {
            var rows = await uow.GetTable<GuildConfig>()
                .Where(Queries.GuildOnShard<GuildConfig>(x => x.GuildId, _shardData.TotalShards, _shardData.ShardId))
                .Where(x => x.TimeZoneId != null)
                .Select(x => new { x.GuildId, x.TimeZoneId })
                .ToListAsyncLinqToDB();

            foreach (var row in rows)
            {
                if (TryGetById(row.TimeZoneId) is { } tz)
                    _timezones[row.GuildId] = tz;
            }
        }

        await _repStore.Register("%server.time%",
            (IGuild g) =>
            {
                var to = TimeZoneInfo.Local;
                if (g is not null)
                {
                    to = GetTimeZoneOrDefault(g.Id) ?? TimeZoneInfo.Local;
                }

                return TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.Utc, to).ToShortTimeString();
            });
    }
}