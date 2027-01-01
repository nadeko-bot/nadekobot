using NadekoBot.Modules.Utility.Starboard;
using NadekoBot.Modules.Utility.Starboard.Db;

namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    public enum StarboardSetting
    {
        Threshold,
        Limit,
        Emote,
        SelfStar,
        Bots,
        Status,
        Ignore,
        Reset
    }

    // Fluxer has no buttons and menus, so the members type the settings of the panel.
    public partial class StarboardCommands
    {
        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageGuild)]
        [BotPerm(ChannelPerm.SendMessages | ChannelPerm.EmbedLinks)]
        [Priority(1)]
        public async Task Starboard(string setting, [Leftover] string? value = null)
        {
            // TryParse also takes a number, and with it a typed threshold would be the setting with that number.
            if (!Enum.TryParse<StarboardSetting>(setting, true, out var picked)
                || !string.Equals(picked.ToString(), setting, StringComparison.OrdinalIgnoreCase))
            {
                await Response().Error(strs.starboard_typed(prefix)).SendAsync();
                return;
            }

            var guildId = ctx.Guild.Id;
            if (_service.GetSettings(guildId) is null)
            {
                await Response().Error(strs.starboard_not_set_up).SendAsync();
                return;
            }

            value = value?.Trim() ?? string.Empty;
            LocStr? error = null;
            switch (picked)
            {
                case StarboardSetting.Threshold:
                    if (IsNumberIn(value, StarboardConsts.MIN_THRESHOLD, StarboardConsts.MAX_THRESHOLD))
                        await _service.SetThresholdAsync(guildId, int.Parse(value));
                    else
                        error = strs.starboard_prompt_threshold;
                    break;
                case StarboardSetting.Limit:
                    if (IsNumberIn(value, StarboardConsts.MIN_LIMIT, StarboardConsts.MAX_LIMIT))
                        await _service.SetLimitAsync(guildId, int.Parse(value));
                    else
                        error = strs.starboard_prompt_limit;
                    break;
                case StarboardSetting.Emote:
                    if (StarboardService.ParseEmote(value) is not null)
                        await _service.SetEmoteAsync(guildId, value);
                    else
                        error = strs.starboard_prompt_emote;
                    break;
                case StarboardSetting.SelfStar:
                    await _service.ToggleSelfStarAsync(guildId);
                    break;
                case StarboardSetting.Bots:
                    await _service.ToggleAllowBotsAsync(guildId);
                    break;
                case StarboardSetting.Status:
                    await _service.ToggleAsync(guildId);
                    break;
                case StarboardSetting.Ignore:
                    if (await ReadChannelsInternalAsync(value) is { Count: <= StarboardConsts.MAX_IGNORED_CHANNELS } channels)
                        await _service.SetIgnoredChannelsAsync(guildId, channels);
                    else
                        error = strs.starboard_prompt_ignore(StarboardConsts.MAX_IGNORED_CHANNELS);
                    break;
                case StarboardSetting.Reset:
                    await _service.ResetAsync(guildId);
                    break;
            }

            if (error is { } text)
                await Response().Error(text).SendAsync();
            else
                await Response().Embed(BuildPanelEmbed(guildId)).SendAsync();
        }

        private static bool IsNumberIn(string text, int min, int max)
            => int.TryParse(text, out var number) && number >= min && number <= max;

        // Returns null when one of the words is not a channel of this server.
        private async Task<List<ulong>?> ReadChannelsInternalAsync(string text)
        {
            var result = new List<ulong>();
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if ((!MentionUtils.TryParseChannel(word, out var id) && !ulong.TryParse(word, out id))
                    || await ctx.Guild.GetTextChannelAsync(id) is null)
                    return null;

                if (!result.Contains(id))
                    result.Add(id);
            }

            return result;
        }
    }
}
