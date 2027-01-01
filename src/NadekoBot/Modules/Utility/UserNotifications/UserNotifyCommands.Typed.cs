using NadekoBot.Common.TypeReaders.Models;
using NadekoBot.Modules.Utility.UserNotifications;

namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    public enum UserNotifyTarget
    {
        All
    }

    // Fluxer has no buttons, so the members type the number of a notification.
    public partial class UserNotifyCommands
    {
        [Cmd]
        [Priority(1)]
        public async Task Notify(int number)
        {
            var allEvents = _service.GetAllEvents();
            if (number < 1 || number > allEvents.Count)
            {
                await Response().Error(strs.user_notify_bad_number(allEvents.Count)).SendAsync();
                return;
            }

            var evt = allEvents[number - 1];
            await _service.ToggleAsync(ctx.User.Id, evt.Key);
            var blocked = await _service.GetBlockedAsync(ctx.User.Id);
            await Response().Confirm(FormatEventInternal(evt, number, blocked)).SendAsync();
        }

        [Cmd]
        [Priority(2)]
        public async Task Notify(UserNotifyTarget all, PermissionAction enable)
        {
            if (enable.Value)
                await _service.EnableAllAsync(ctx.User.Id);
            else
                await _service.DisableAllAsync(ctx.User.Id);

            await Response().Confirm(enable.Value ? strs.user_notify_all_on : strs.user_notify_all_off).SendAsync();
        }

        private string FormatEventInternal(UserNotifyEventInfo evt, int number, HashSet<string> blocked)
            => $"{(blocked.Contains(evt.Key) ? "\u274C" : "\u2705")} `{number}.` **{GetText(evt.Name)}**";

        private Task SendTypedPanelInternalAsync(IReadOnlyList<UserNotifyEventInfo> allEvents, HashSet<string> blocked)
            => Response()
                .Paginated()
                .Items(allEvents.Select((x, i) => FormatEventInternal(x, i + 1, blocked)).ToArray())
                .PageSize(PAGE_SIZE)
                .Page((items, _) => CreateEmbed()
                    .WithOkColor()
                    .WithTitle(GetText(strs.user_notify_title))
                    .WithDescription(string.Join('\n', items) + "\n\n" + GetText(strs.user_notify_typed(prefix))))
                .SendAsync();
    }
}
