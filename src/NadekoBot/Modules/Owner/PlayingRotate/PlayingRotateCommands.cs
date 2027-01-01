#nullable disable
using NadekoBot.Modules.Owner.Services;

namespace NadekoBot.Modules.Owner;

public partial class Owner
{
    [Group]
    public partial class PlayingRotateCommands : NadekoModule<IBotActivityService>
    {
        [Cmd]
        [OwnerOnly]
        public async Task RotatePlaying()
        {
            if (await _service.ToggleRotatePlayingAsync())
                await Response().Confirm(strs.ropl_enabled).SendAsync();
            else
                await Response().Confirm(strs.ropl_disabled).SendAsync();
        }


        [Cmd]
        [OwnerOnly]
        public Task AddPlaying([Leftover] string status)
            => AddPlaying(ActivityType.CustomStatus, status);
        
        [Cmd]
        [OwnerOnly]
        public async Task AddPlaying(ActivityType statusType, [Leftover] string status)
        {
            if (statusType == ActivityType.Streaming)
            {
                await Response().Error(strs.activity_use_setstream(Format.Code(prefix + "setstream"))).SendAsync();
                return;
            }

            var error = await _service.AddPlaying(statusType, status);
            if (error != PresenceError.None)
            {
                await Response()
                      .Error(error switch
                      {
                          PresenceError.Text => strs.activity_text_too_long(BotPresence.MAX_TEXT_LENGTH),
                          PresenceError.TooMany => strs.ropl_limit(BotPresence.MAX_ROTATING),
                          _ => strs.invalid_format
                      })
                      .SendAsync();
                return;
            }

            await Response().Confirm(strs.ropl_added).SendAsync();
        }

        [Cmd]
        [OwnerOnly]
        public async Task ListPlaying()
        {
            var statuses = _service.GetRotatingStatuses();

            if (!statuses.Any())
                await Response().Error(strs.ropl_not_set).SendAsync();
            else
            {
                var lines = statuses
                            .Select(static (rs, i)
                                => $"`{i + 1}.` *{rs.Type}* {rs.Status?.TrimTo(BotPresence.MAX_TEXT_LENGTH)}")
                            .ToList();

                await Response()
                      .Paginated()
                      .Items(lines)
                      .PageSize(10)
                      .Page((items, _) => CreateEmbed()
                                          .WithOkColor()
                                          .WithDescription(GetText(strs.ropl_list(string.Join("\n\t", items)))))
                      .SendAsync();
            }
        }

        [Cmd]
        [OwnerOnly]
        public async Task RemovePlaying(int index)
        {
            index -= 1;

            var msg = await _service.RemovePlayingAsync(index);

            if (msg is null)
                return;

            await Response().Confirm(strs.reprm(msg)).SendAsync();
        }
    }
}