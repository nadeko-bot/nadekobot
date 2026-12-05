#nullable disable
using System.Globalization;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;

namespace NadekoBot.Modules.Administration;

public partial class Administration
{
    [Group]
    public partial class TimeZoneCommands : NadekoModule<GuildTimezoneService>
    {
        [Cmd]
        public async Task Timezones(int page = 1)
        {
            page--;

            const int timezonesPerPage = 20;
            var timezones = TimeZoneInfo.GetSystemTimeZones().OrderBy(x => x.BaseUtcOffset).ToArray();

            if (page < 0 || page * timezonesPerPage >= timezones.Length)
                return;

            var curTime = DateTimeOffset.UtcNow;

            var i = 0;
            var timezoneStrings = timezones.Select(x => (x, ++i % 2 == 0))
                                           .Select(data =>
                                           {
                                               var (tzInfo, flip) = data;
                                               var nameStr = $"{tzInfo.Id,-30}";
                                               var offset = curTime.ToOffset(tzInfo.GetUtcOffset(curTime))
                                                                   .ToString("zzz");
                                               if (flip)
                                                   return $"{offset} {Format.Code(nameStr)}";
                                               return $"{Format.Code(offset)} {nameStr}";
                                           })
                                           .ToList();


            await Response()
                  .Paginated()
                  .Items(timezoneStrings)
                  .PageSize(timezonesPerPage)
                  .CurrentPage(page)
                  .Page((items, _) => CreateEmbed()
                                      .WithOkColor()
                                      .WithTitle(GetText(strs.timezones_available))
                                      .WithDescription(string.Join("\n", items)))
                  .SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task Timezone()
        {
            if (_service.GetGuildTimeZone(ctx.Guild.Id) is { } own)
            {
                await Response().Confirm(strs.timezone_guild(own)).SendAsync();
                return;
            }

            var fallback = _service.GetBotDefaultTimeZone() ?? TimeZoneInfo.Utc;
            await Response().Confirm(strs.timezone_guild_default(fallback)).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public async Task Timezone([Leftover] string id)
        {
            var tz = GuildTimezoneService.TryFindTimeZone(id);
            if (tz is null)
            {
                await Response().Error(strs.timezone_not_found).SendAsync();
                return;
            }

            await _service.SetTimeZoneAsync(ctx.Guild.Id, tz);

            await Response().Confirm(tz.ToString()).SendAsync();
        }

        [Cmd]
        public async Task MyTimezone()
        {
            var tz = await _service.GetUserTimeZoneAsync(ctx.User.Id);
            if (tz is null)
            {
                await Response().Confirm(strs.mytz_none(prefix)).SendAsync();
                return;
            }

            var (offset, now) = DescribeNow(tz);
            await Response().Confirm(strs.mytz_current(tz.Id, offset, now)).SendAsync();
        }

        [Cmd]
        public async Task MyTimezone([Leftover] string zone)
        {
            var tz = zone.Length > UserTimezone.MAX_ID_LENGTH ? null : GuildTimezoneService.TryFindTimeZone(zone);
            if (tz is null || tz.Id.Length > UserTimezone.MAX_ID_LENGTH)
            {
                await Response().Error(strs.timezone_not_found).SendAsync();
                return;
            }

            await _service.SetUserTimeZoneAsync(ctx.User.Id, tz);

            var (offset, now) = DescribeNow(tz);
            await Response().Confirm(strs.mytz_set(tz.Id, offset, now)).SendAsync();
        }

        [Cmd]
        public async Task MyTimezoneRemove()
        {
            if (!await _service.RemoveUserTimeZoneAsync(ctx.User.Id))
            {
                await Response().Error(strs.mytz_none(prefix)).SendAsync();
                return;
            }

            await Response().Confirm(strs.mytz_removed).SendAsync();
        }

        private static (string Offset, string Now) DescribeNow(TimeZoneInfo tz)
        {
            var utcNow = DateTime.UtcNow;
            var local = TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz);
            return (GuildTimezoneService.FormatUtcOffset(tz.GetUtcOffset(utcNow)),
                local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        }
    }
}