namespace NadekoBot.Common;

public interface ITimezoneService
{
    TimeZoneInfo GetTimeZoneOrUtc(ulong? guildId);

    // Null when the server has no zone of its own; the bot default does not count.
    TimeZoneInfo? GetGuildTimeZone(ulong? guildId);

    // Null when the member has no zone, or one this system does not know.
    Task<TimeZoneInfo?> GetUserTimeZoneAsync(ulong userId);

    Task SetUserTimeZoneAsync(ulong userId, TimeZoneInfo tz);

    Task<bool> RemoveUserTimeZoneAsync(ulong userId);
}
