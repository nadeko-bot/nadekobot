using System.Globalization;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace NadekoBot.Hosted.Endpoints;

// The values of one server which replace the values of the whole bot: .prefix, .langset and .timezone.
public static class ServerSettingsEndpoints
{
    private const string DEFAULT_ZONE = "Etc/UTC";

    // Both a valid IANA id and a Windows id.
    private const string UTC = "UTC";

    public static RouteGroupBuilder MapServerSettingsEndpoints(this RouteGroupBuilder guild)
    {
        guild.MapGet("/settings", GetSettings);
        guild.MapPut("/settings", SetSettings);
        return guild;
    }

    private static async Task<IResult> GetSettings(
        GuildRef guild,
        DbService db,
        ICommandHandler commands,
        ILocalization localization,
        GuildTimezoneService timezones)
        => Results.Json(await ReadAsync(guild.Id, db, commands, localization, timezones),
            ApiJsonContext.Default.ServerSettingsDto);

    private static async Task<IResult> SetSettings(
        GuildRef guild,
        SetServerSettingsRequest body,
        DbService db,
        ICommandHandler commands,
        ILocalization localization,
        GuildTimezoneService timezones)
        => await TrySaveAsync(guild.Guild, body, db, commands, localization, timezones)
            ? await GetSettings(guild, db, commands, localization, timezones)
            : ApiErrors.InvalidValue;

    public static async Task<bool> TrySaveAsync(
        IGuild guild,
        SetServerSettingsRequest body,
        DbService db,
        ICommandHandler commands,
        ILocalization localization,
        GuildTimezoneService timezones)
    {
        var saved = await ReadAsync(guild.Id, db, commands, localization, timezones);
        if (!TryCheck(body, saved, out var timezone))
            return false;

        if (body.Prefix != saved.Prefix)
        {
            if (body.Prefix is null)
                await commands.RemovePrefixAsync(guild.Id);
            else
                commands.SetPrefix(guild, body.Prefix);
        }

        if (body.Locale != saved.Locale)
        {
            if (body.Locale is null)
                localization.RemoveGuildCulture(guild.Id);
            else
                localization.SetGuildCulture(guild.Id, new CultureInfo(body.Locale));
        }

        if (body.Timezone != saved.Timezone)
            await timezones.SetTimeZoneAsync(guild.Id, timezone);

        return true;
    }

    // Reads without a write: GuildConfigsForId would insert a missing row.
    public static async Task<ServerSettingsDto> ReadAsync(
        ulong guildId,
        DbService db,
        ICommandHandler commands,
        ILocalization localization,
        GuildTimezoneService timezones)
    {
        await using var ctx = db.GetDbContext();
        var prefix = await ctx.GetTable<GuildConfig>()
                              .Where(x => x.GuildId == guildId)
                              .Select(x => x.Prefix)
                              .FirstOrDefaultAsyncLinqToDB();

        return new(prefix,
            localization.GuildCultureInfos.TryGetValue(guildId, out var culture) ? culture.Name : null,
            ToIanaId(timezones.GetGuildTimeZone(guildId)?.Id),
            new(commands.GetPrefix(),
                localization.DefaultCultureInfo.Name,
                ToIanaId(timezones.GetBotDefaultTimeZone()?.Id) ?? DEFAULT_ZONE));
    }

    // .timezone also saves Windows ids.
    private static string? ToIanaId(string? id)
        => id is not null and not UTC && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) ? iana : id;

    // An older value which breaks a rule must not stop a change of the other fields, so an equal value always passes.
    public static bool TryCheck(SetServerSettingsRequest body, ServerSettingsDto saved, out TimeZoneInfo? timezone)
    {
        timezone = null;
        if (body.Prefix is { } prefix
            && prefix != saved.Prefix
            && (string.IsNullOrWhiteSpace(prefix) || prefix.Length > BotConfigService.MAX_PREFIX_LENGTH))
            return false;

        if (body.Locale is { } locale && locale != saved.Locale && !SupportedLocales.All.ContainsKey(locale))
            return false;

        return body.Timezone is not { } id || id == saved.Timezone || TryGetIanaZone(id, out timezone);
    }

    // TryFindTimeZone also finds cities, other letter case and Windows ids. Only the exact IANA id passes here.
    private static bool TryGetIanaZone(string id, out TimeZoneInfo? zone)
    {
        zone = GuildTimezoneService.TryFindTimeZone(id);
        return zone is not null
               && string.Equals(zone.Id, id, StringComparison.Ordinal)
               && (id == UTC || !TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out _));
    }
}
