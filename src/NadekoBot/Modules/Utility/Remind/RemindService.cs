#nullable disable
using System.Globalization;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using System.Text.RegularExpressions;

namespace NadekoBot.Modules.Utility.Services;

public class RemindService : INService, IReadyExecutor, IRemindService
{
    public const int MAX_REMINDERS_PER_USER = 10;
    public const int MAX_REMINDERS_PER_SERVER = 50;
    public static readonly TimeSpan MaxRemindTime = TimeSpan.FromDays(366);

    private static readonly Regex _relativeRegex =
        new(
            @"^(?:(?:in\s?)?\s*(?:(?<mo>\d+)(?:\s?(?:months?|mos?),?))?(?:(?:\sand\s|\s*)?(?<w>\d+)(?:\s?(?:weeks?|w),?))?(?:(?:\sand\s|\s*)?(?<d>\d+)(?:\s?(?:days?|d),?))?(?:(?:\sand\s|\s*)?(?<h>\d+)(?:\s?(?:hours?|h),?))?(?:(?:\sand\s|\s*)?(?<m>\d+)(?:\s?(?:minutes?|mins?|m),?))?)\s+(?:to:?\s+)?(?<what>(?:\r\n|[\r\n]|.)+)",
            RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly string[] _relativeGroups = ["mo", "w", "d", "h", "m"];

    // A 12-hour time comes first, so "6:30pm" is not read as "6:30" and a message which starts with "pm".
    private static string ClockPattern(string p)
        => $@"(?:(?<{p}h12>1[0-2]|0?[1-9])(?::(?<{p}m12>[0-5][0-9]))?\s?(?<{p}ampm>[ap]m)|(?<{p}h>[01]?[0-9]|2[0-3]):(?<{p}m>[0-5][0-9]))";

    // i: the time of an ISO date, a: a time after a date, b: a time before a date or alone
    private static readonly string[] _clockPrefixes = ["i", "a", "b"];

    private const string DATE_PATTERN = @"(?<day>[0-9]{1,2})\.(?<month>[0-9]{1,2})(?:\.(?<year>[0-9]{4}|[0-9]{2}))?";

    private static readonly Regex _clockRegex = new(
        $@"^(?:(?:at|on(?:\s+the)?)\s+)?(?:(?<iy>[0-9]{{4}})-(?<imo>[0-9]{{1,2}})-(?<iday>[0-9]{{1,2}})(?:(?:t|\s+){ClockPattern("i")})?|{DATE_PATTERN}(?:\s+{ClockPattern("a")})?|{ClockPattern("b")}(?:\s+{DATE_PATTERN})?)\s+(?:to:?\s+)?(?<what>[\s\S]+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly DiscordSocketClient _client;
    private readonly DbService _db;
    private readonly IBotCreds _creds;
    private readonly IMessageSenderService _sender;
    private readonly IPubSub _pubSub;
    private readonly TypedKey<bool> _addedKey = new("remind.added");

    private TaskCompletionSource<bool> _tcs;

    public RemindService(
        DiscordSocketClient client,
        DbService db,
        IBotCreds creds,
        IMessageSenderService sender,
        IPubSub pubSub)
    {
        _pubSub = pubSub;
        _client = client;
        _db = db;
        _creds = creds;
        _sender = sender;
    }

    private static readonly TimeSpan _loopRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _maxWait = TimeSpan.FromDays(30);

    // Reminders due within this window run together, so the loop never waits for less than it.
    private static readonly TimeSpan _dueWindow = TimeSpan.FromSeconds(2);

    public async Task OnReadyAsync()
    {
        await _pubSub.Sub(_addedKey,
            _ =>
            {
                _tcs?.TrySetResult(true);
                return default;
            });
        _ = Task.Run(ReminderLoopInternalAsync);
    }

    private async Task ReminderLoopInternalAsync()
    {
        while (true)
        {
            if (!await OnReminderLoopTickInternalAsync())
                await Task.Delay(_loopRetryDelay);
        }
    }

    // Returns false after an error, so the loop waits before the next try.
    private async Task<bool> OnReminderLoopTickInternalAsync()
    {
        try
        {
            var reminders = await GetRemindersBeforeAsync();
            if (reminders.Count == 0)
                return true;

            Log.Information("Executing {ReminderCount} reminders", reminders.Count);

            // make groups of 5, with 1.5 second in between each one to ensure against ratelimits
            foreach (var group in reminders.Chunk(5))
            {
                var executedReminders = group.ToList();
                await executedReminders.Select(ReminderTimerAction).WhenAll();
                await Task.Delay(1500);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error in reminder loop: {ErrorMessage}", ex.Message);
            return false;
        }

        return true;
    }

    private async Task RemoveReminders(IEnumerable<int> reminders)
    {
        await using var uow = _db.GetDbContext();
        await uow.GetTable<Reminder>()
            .DeleteAsync(x => reminders.Contains(x.Id));

        await uow.SaveChangesAsync();
    }

    // Zero means the reminder is due: it falls in the window which the delete takes.
    public static TimeSpan GetReminderWait(DateTime when, DateTime now)
    {
        if (when <= now + _dueWindow)
            return TimeSpan.Zero;

        var wait = when - now;
        return wait > _maxWait ? _maxWait : wait;
    }

    private async Task<IReadOnlyList<Reminder>> GetRemindersBeforeAsync()
    {
        while (true)
        {
            _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            DateTime? earliest;
            await using (var uow = _db.GetDbContext())
            {
                earliest = await uow.GetTable<Reminder>()
                    .Where(Queries.GuildOnShard<Reminder>(x => x.GuildId,
                        _creds.TotalShards,
                        _client.ShardId))
                    .OrderBy(x => x.When)
                    .Select(x => (DateTime?)x.When)
                    .FirstOrDefaultAsyncLinqToDB();
            }

            if (earliest is null)
            {
                await _tcs.Task;
                continue;
            }

            var now = DateTime.UtcNow;
            var wait = GetReminderWait(earliest.Value, now);
            if (wait > TimeSpan.Zero)
            {
                await Task.WhenAny(Task.Delay(wait), _tcs.Task);
                continue;
            }

            // The delete comes before the send, so a reminder which is due while Fluxer is offline would be lost.
            if (_creds.IsFluxer())
                await _client.WaitUntilOnlineAsync();

            var cutoff = now + _dueWindow;
            await using (var uow = _db.GetDbContext())
            {
                return await uow.GetTable<Reminder>()
                    .Where(Queries.GuildOnShard<Reminder>(x => x.GuildId,
                        _creds.TotalShards,
                        _client.ShardId))
                    .Where(x => x.When <= cutoff)
                    .DeleteWithOutputAsync();
            }
        }
    }

    public static bool TryParseRemindMessage(string input, out RemindObject obj)
    {
        obj = default;

        var cm = _clockRegex.Match(input);
        if (cm.Success)
        {
            if (string.IsNullOrWhiteSpace(cm.Groups["what"].Value) || !TryReadLocalTime(cm, out var local))
                return false;

            obj = new()
            {
                Local = local,
                What = cm.Groups["what"].Value
            };
            return true;
        }

        var m = _relativeRegex.Match(input);
        if (m.Length == 0)
            return false;

        var values = new Dictionary<string, int>();

        var what = m.Groups["what"].Value;

        if (string.IsNullOrWhiteSpace(what))
            return false;

        foreach (var groupName in _relativeGroups)
        {
            if (string.IsNullOrWhiteSpace(m.Groups[groupName].Value))
            {
                values[groupName] = 0;
                continue;
            }

            if (!int.TryParse(m.Groups[groupName].Value, out var value))
                return false;

            if (value < 1)
                return false;

            values[groupName] = value;
        }

        obj = new()
        {
            Time = new TimeSpan((30 * values["mo"]) + (7 * values["w"]) + values["d"], values["h"], values["m"], 0),
            What = what
        };

        return true;
    }

    private static bool TryReadLocalTime(Match m, out LocalRemindTime local)
    {
        local = default;

        int? day = null, month = null, year = null;
        if (m.Groups["iy"].Success)
        {
            year = ReadInt(m.Groups["iy"]);
            month = ReadInt(m.Groups["imo"]);
            day = ReadInt(m.Groups["iday"]);
        }
        else if (m.Groups["day"].Success)
        {
            day = ReadInt(m.Groups["day"]);
            month = ReadInt(m.Groups["month"]);
            if (m.Groups["year"].Success)
            {
                year = ReadInt(m.Groups["year"]);
                if (m.Groups["year"].Length == 2)
                    year += 2000;
            }
        }

        // a date with no time is 00:00
        var hour = 0;
        var minute = 0;
        var hasClock = false;
        foreach (var p in _clockPrefixes)
        {
            if (m.Groups[p + "h"].Success)
            {
                hour = ReadInt(m.Groups[p + "h"]);
                minute = ReadInt(m.Groups[p + "m"]);
                hasClock = true;
                break;
            }

            if (m.Groups[p + "h12"].Success)
            {
                // 12am is midnight and 12pm is noon
                hour = ReadInt(m.Groups[p + "h12"]) % 12;
                if (char.ToLowerInvariant(m.Groups[p + "ampm"].Value[0]) == 'p')
                    hour += 12;
                minute = m.Groups[p + "m12"].Success ? ReadInt(m.Groups[p + "m12"]) : 0;
                hasClock = true;
                break;
            }
        }

        if (month is null)
        {
            if (!hasClock)
                return false;

            local = new(hour, minute, null, null, null);
            return true;
        }

        // A day which no year has, such as 31.04, is not a date. 29.02 waits for the resolve, which knows the year.
        if (month is < 1 or > 12 || year is < 1 or > 9999 || day < 1 || day > DateTime.DaysInMonth(2000, month.Value))
            return false;

        local = new(hour, minute, day, month, year);
        return true;
    }

    private static int ReadInt(Group g)
        => int.Parse(g.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>
    /// Converts a clock time or a date, which the member wrote in their own time zone, to the UTC time of the reminder.
    /// A time without a date is the next time the clock shows it. A date without a year is the next such date.
    /// An ambiguous time (the hour which repeats when the clock goes back) is the second, standard-time occurrence.
    /// </summary>
    public static RemindTimeError ResolveLocalTime(
        LocalRemindTime spec,
        TimeZoneInfo zone,
        DateTime nowUtc,
        out DateTime whenUtc)
    {
        whenUtc = default;
        nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var nowLocal = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone), DateTimeKind.Unspecified);
        var time = new TimeSpan(spec.Hour, spec.Minute, 0);

        DateTime local;
        if (spec.Month is not { } month || spec.Day is not { } day)
        {
            local = nowLocal.Date + time;
            if (local <= nowLocal)
                local = local.AddDays(1);
        }
        else if (spec.Year is { } year)
        {
            if (day > DateTime.DaysInMonth(year, month))
                return RemindTimeError.InvalidDate;

            local = new DateTime(year, month, day, spec.Hour, spec.Minute, 0, DateTimeKind.Unspecified);
        }
        else
        {
            var y = nowLocal.Year;
            if (day > DateTime.DaysInMonth(y, month)
                || new DateTime(y, month, day, spec.Hour, spec.Minute, 0, DateTimeKind.Unspecified) <= nowLocal)
                y++;

            if (y > 9999 || day > DateTime.DaysInMonth(y, month))
                return RemindTimeError.InvalidDate;

            local = new DateTime(y, month, day, spec.Hour, spec.Minute, 0, DateTimeKind.Unspecified);
        }

        if (zone.IsInvalidTime(local))
            return RemindTimeError.InvalidTime;

        whenUtc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
        if (whenUtc <= nowUtc)
            return RemindTimeError.Passed;

        if (whenUtc - nowUtc > MaxRemindTime)
            return RemindTimeError.TooFar;

        return RemindTimeError.None;
    }

    private async Task ReminderTimerAction(Reminder r)
    {
        try
        {
            IMessageChannel ch;
            if (r.IsPrivate)
            {
                var user = (IUser)_client.GetUser(r.ChannelId)
                           ?? await _client.Rest.GetUserAsync(r.ChannelId);
                if (user is null)
                {
                    Log.Warning("Reminder {ReminderId} dropped because user {UserId} was not found", r.Id, r.ChannelId);
                    return;
                }
                ch = await user.CreateDMChannelAsync();
            }
            else
                ch = _client.GetGuild(r.GuildId)?.GetTextChannel(r.ChannelId);

            if (ch is null)
                return;

            var st = SmartText.CreateFrom(r.Message);

            var res = _sender.Response(ch)
                .UserBasedMentions(_client.GetGuild(r.GuildId)?.GetUser(r.UserId));

            if (st is SmartEmbedTextArray seta)
            {
                await res.Embeds(seta.GetEmbedBuilders()).SendAsync();
            }
            else
            {
                await res
                    .Embed(_sender.CreateEmbed(r.GuildId)
                        .WithOkColor()
                        .WithTitle("Reminder")
                        .AddField("Created At",
                            r.DateAdded.HasValue ? r.DateAdded.Value.ToLongDateString() : "?")
                        .AddField("By",
                            (await ch.GetUserAsync(r.UserId))?.ToString() ?? r.UserId.ToString()))
                    .Text(r.Message)
                    .SendAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error executing reminder {ReminderId}: {ErrorMessage}", r.Id, ex.Message);
        }
    }

    public struct RemindObject
    {
        public string What { get; set; }

        // The wait of a relative reminder, such as "1h30m". Not used when Local is set.
        public TimeSpan Time { get; set; }

        // A clock time or a date in the time zone of the author.
        public LocalRemindTime? Local { get; set; }
    }

    public async Task<bool> AddReminderAsync(
        ulong userId,
        ulong targetId,
        ulong? guildId,
        bool isPrivate,
        DateTime time,
        string message,
        ReminderType reminderType)
    {
        // A reminder from a DM has no server. The prefix alone gives it to the Fluxer side.
        var isDm = guildId is null or 0;
        var gid = isDm && FluxerIdMap.IsFluxer(targetId) ? FluxerIdMap.PREFIX : guildId ?? 0;
        var now = DateTime.UtcNow;
        int inserted;
        await using (var ctx = _db.GetDbContext())
        {
            if (reminderType != ReminderType.User)
            {
                inserted = await ctx.GetTable<Reminder>()
                    .InsertAsync(() => new Reminder
                    {
                        UserId = userId,
                        ChannelId = targetId,
                        GuildId = gid,
                        IsPrivate = isPrivate,
                        When = time,
                        Message = message,
                        Type = reminderType,
                        DateAdded = now
                    });
            }
            else
            {
                // The count and the insert are one statement, so parallel commands cannot pass the caps.
                // DM reminders all have the same server id, so the server cap does not apply to them.
                await using var lctx = ctx.CreateLinqToDBContext();
                var reminders = lctx.GetTable<Reminder>();
                inserted = await lctx.SelectQuery(() => 1)
                    .Where(_ => reminders.Count(r => r.UserId == userId && r.Type == ReminderType.User)
                                < MAX_REMINDERS_PER_USER
                                && (isDm
                                    || reminders.Count(r => r.GuildId == gid && r.Type == ReminderType.User)
                                    < MAX_REMINDERS_PER_SERVER))
                    .InsertAsync(reminders,
                        _ => new Reminder
                        {
                            UserId = userId,
                            ChannelId = targetId,
                            GuildId = gid,
                            IsPrivate = isPrivate,
                            When = time,
                            Message = message,
                            Type = ReminderType.User,
                            DateAdded = now
                        });
            }
        }

        if (inserted == 0)
            return false;

        _tcs?.TrySetResult(true);

        // A linked member can write on one platform and get the DM on the other one.
        if (!_creds.Owns(gid))
            await _pubSub.Pub(_addedKey, true);

        return true;
    }

    public async Task<List<Reminder>> GetServerReminders(int page, ulong guildId)
    {
        await using var uow = _db.GetDbContext();
        return uow.Set<Reminder>().RemindersForServer(guildId, page).ToList();
    }

    public async Task<List<Reminder>> GetUserReminders(int page, ulong userId)
    {
        await using var uow = _db.GetDbContext();
        return uow.Set<Reminder>().RemindersFor(userId, page).ToList();
    }

    private static readonly (string Id, string Cities)[] _promptZoneIds =
    [
        ("Pacific/Honolulu", "Honolulu"),
        ("America/Anchorage", "Anchorage"),
        ("America/Los_Angeles", "Los Angeles, Seattle, Vancouver"),
        ("America/Denver", "Denver, Calgary, Salt Lake City"),
        ("America/Chicago", "Chicago, Dallas, Winnipeg"),
        ("America/Mexico_City", "Mexico City, Guadalajara"),
        ("America/New_York", "New York, Toronto, Miami"),
        ("America/Bogota", "Bogota, Lima, Quito"),
        ("America/Halifax", "Halifax, Bermuda"),
        ("America/Sao_Paulo", "Sao Paulo, Rio de Janeiro, Brasilia"),
        ("America/Argentina/Buenos_Aires", "Buenos Aires, Montevideo"),
        ("Etc/UTC", "Coordinated Universal Time"),
        ("Europe/London", "London, Dublin, Lisbon"),
        ("Europe/Berlin", "Berlin, Paris, Rome"),
        ("Europe/Athens", "Athens, Bucharest, Kyiv"),
        ("Africa/Johannesburg", "Johannesburg, Harare"),
        ("Europe/Moscow", "Moscow, Istanbul, Minsk"),
        ("Asia/Dubai", "Dubai, Abu Dhabi, Muscat"),
        ("Asia/Karachi", "Karachi, Tashkent"),
        ("Asia/Kolkata", "Mumbai, Delhi, Kolkata"),
        ("Asia/Bangkok", "Bangkok, Jakarta, Hanoi"),
        ("Asia/Shanghai", "Beijing, Hong Kong, Singapore"),
        ("Asia/Tokyo", "Tokyo, Seoul"),
        ("Australia/Sydney", "Sydney, Melbourne, Canberra"),
        ("Pacific/Auckland", "Auckland, Wellington")
    ];

    private static readonly Lazy<IReadOnlyList<PromptZone>> _promptZones = new(LoadPromptZones);

    /// <summary>
    /// The zones which the bot offers to a member without a time zone, from west to east.
    /// </summary>
    public static IReadOnlyList<PromptZone> PromptZones
        => _promptZones.Value;

    private static IReadOnlyList<PromptZone> LoadPromptZones()
    {
        var zones = new List<PromptZone>(_promptZoneIds.Length);
        foreach (var (id, cities) in _promptZoneIds)
        {
            try
            {
                zones.Add(new(TimeZoneInfo.FindSystemTimeZoneById(id), cities));
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                Log.Warning("Time zone {TimeZoneId} is not on this system. The reminder prompt leaves it out", id);
            }
        }

        return zones;
    }
}

public sealed record PromptZone(TimeZoneInfo Zone, string Cities);

/// <summary>
/// A clock time or a date, without a time zone. Day and Month are both null for a time without a date.
/// </summary>
public readonly record struct LocalRemindTime(int Hour, int Minute, int? Day, int? Month, int? Year);

public enum RemindTimeError
{
    None,

    // The clock skips this time on that day (it jumps forward).
    InvalidTime,

    // 29.02 in a year which has no such day.
    InvalidDate,

    Passed,
    TooFar
}