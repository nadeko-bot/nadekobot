using Microsoft.Extensions.DependencyInjection;

namespace NadekoBot.Services;

public sealed partial class CommandHandler
{
    private static readonly TimeSpan _discordOnlyReplyInterval = TimeSpan.FromSeconds(10);

    // Members of a Discord server know these commands, so many can try one at the same time.
    private async Task ReplyDiscordOnlyInternalAsync(ICommandContext context, CommandInfo info)
    {
        // The permissions of the server can forbid an answer in this channel.
        if (await _behaviorHandler.RunPreCommandAsync(context, info))
            return;

        var key = new TypedKey<bool>($"discordonly:{context.Channel.Id}");
        if (!await _services.GetRequiredService<IBotCache>().AddAsync(key, true, _discordOnlyReplyInterval, overwrite: false))
            return;

        try
        {
            await _services.GetRequiredService<IMessageSenderService>()
                .Response(context)
                .Error(strs.discord_only)
                .SendAsync();
        }
        catch (HttpException ex)
        {
            Log.Information("Could not answer in channel {ChannelId}: {Status}", context.Channel.Id, (int)ex.HttpCode);
        }
    }
}
