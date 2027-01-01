using Microsoft.Extensions.DependencyInjection;

namespace NadekoBot.Services;

public sealed partial class CommandHandler
{
    // Many commands catch the error of a request and show their own text, so the translator reports this error past them.
    private async Task<(bool Success, string? Error, CommandInfo? Info, CommandRunStatus Status)> ExecuteOnPlatformAsync(
        ICommandContext context,
        string input,
        int argPos,
        IServiceProvider services,
        MultiMatchHandling multiMatchHandling)
    {
        if (!_client.IsFluxer())
            return await ExecuteCommandAsync(context, input, argPos, services, multiMatchHandling);

        var command = FluxerCommand.Start();
        try
        {
            var result = await ExecuteCommandAsync(context, input, argPos, services, multiMatchHandling);
            if (command.NeedsTwoFactor)
                await ReplyTwoFactorInternalAsync(context);

            return result;
        }
        finally
        {
            command.End();
        }
    }

    private async Task ReplyTwoFactorInternalAsync(ICommandContext context)
    {
        try
        {
            await _services.GetRequiredService<IMessageSenderService>()
                .Response(context)
                .Error(strs.fluxer_two_factor)
                .SendAsync();
        }
        catch (HttpException ex)
        {
            Log.Information("Could not answer in channel {ChannelId}: {Status}", context.Channel.Id, (int)ex.HttpCode);
        }
    }
}
