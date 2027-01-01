using Serilog.Context;

namespace NadekoBot.Common;

/// <summary>Runs the bot on Discord, on Fluxer, or on both with one database.</summary>
public static class BotHost
{
    private static readonly TimeSpan _firstRetry = TimeSpan.FromSeconds(15);

    public static async Task RunAsync(int shardId, int? totalShards)
    {
        // One connection serves all Fluxer servers, so only the first process opens it.
        var credsProvider = shardId == 0 ? Bot.CreateSharedCredsProvider(totalShards) : null;
        var hasFluxer = !string.IsNullOrWhiteSpace(credsProvider?.AllCreds.Fluxer.Token);
        if (hasFluxer && !Bot.CanUseFluxer)
            Log.Warning("The bot does not run on Fluxer when the coordinator starts it");

        if (credsProvider is null || !hasFluxer || !Bot.CanUseFluxer)
        {
            await (await Bot.CreateAsync(shardId, totalShards)).RunAndBlockAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(credsProvider.AllCreds.Token))
        {
            await RunFluxerAsync(credsProvider, null);
            return;
        }

        var discord = await Bot.CreateDiscordSideAsync(credsProvider);
        _ = Task.Run(() => RunFluxerAsync(credsProvider, discord));
        await discord.RunAndBlockAsync();
    }

    private static async Task RunFluxerAsync(BotCredsProvider credsProvider, Bot? discord)
    {
        using var label = LogContext.PushProperty("LogSource", "fluxer");
        try
        {
            if (await LoadInstanceAsync(credsProvider.AllCreds.Fluxer.Url, retries: discord is not null) is not { } instance)
            {
                if (discord is null)
                    Helpers.ReadErrorAndExit(5);

                return;
            }

            // The database must be ready, and both sides write the same config files when they load.
            if (discord is not null)
                await discord.ServicesLoaded;

            await Bot.CreateFluxer(credsProvider, instance, discord).RunAndBlockAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "The bot could not start on Fluxer");
            if (discord is null)
                Helpers.ReadErrorAndExit(103);
        }
    }

    private static async Task<FluxerInstance?> LoadInstanceAsync(string? url, bool retries)
    {
        for (var delay = _firstRetry;; delay = Bot.NextLoginDelay(delay))
        {
            try
            {
                return await FluxerInstance.LoadAsync(url);
            }
            catch (ArgumentException ex)
            {
                Log.Error("Correct fluxer.url in creds.yml and restart the bot: {ErrorMessage}", ex.Message);
                retries = false;
            }
            catch (Exception ex)
            {
                Log.Warning("Could not read the addresses of the Fluxer server: {ErrorMessage}", ex.Message);
            }

            if (!retries)
                return null;

            Log.Warning("The bot tries again in {Delay}", delay);
            await Task.Delay(delay);
        }
    }
}
