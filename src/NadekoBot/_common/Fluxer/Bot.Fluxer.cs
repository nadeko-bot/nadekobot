using System.Net;
using Microsoft.Extensions.DependencyInjection;

namespace NadekoBot;

// The Fluxer side, and the Discord side of a program which runs on both. A bot for Discord alone uses nothing of this.
public sealed partial class Bot
{
    private static readonly TimeSpan _firstLoginDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _maxLoginDelay = TimeSpan.FromMinutes(30);

    private readonly FluxerSide? _fluxer;
    private readonly TaskCompletionSource _servicesLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>With a second platform in the program, a failure on this side must not stop the other one.</summary>
    public bool HasOtherSide { get; private init; }

    /// <summary>The database is ready, and the files of the settings are written.</summary>
    public Task ServicesLoaded
        => _servicesLoaded.Task;

    private BotPlatform Platform
        => _fluxer is null ? BotPlatform.Discord : BotPlatform.Fluxer;

    /// <summary>The coordinator gives each process a part of the Discord servers, and none of them is for Fluxer.</summary>
    public static bool CanUseFluxer
        => !IsCoordinated;

    public static BotCredsProvider CreateSharedCredsProvider(int? totalShards)
    {
        LogSetup.SetupLogger(0, null);
        return new BotCredsProvider(totalShards, supportsFluxer: CanUseFluxer);
    }

    /// <summary>The Discord side of a program which runs on both platforms.</summary>
    public static async Task<Bot> CreateDiscordSideAsync(BotCredsProvider credsProvider)
    {
        var creds = credsProvider.GetCreds();
        var intents = creds.UsePrivilegedIntents ? await SelfHostIntents.ReadAsync(creds.Token) : null;
        return new(0, credsProvider, null, intents, exitsOnRefusedIntents: false)
        {
            HasOtherSide = true
        };
    }

    /// <summary>The Fluxer side. Without a Discord side it does all the work of the program.</summary>
    public static Bot CreateFluxer(BotCredsProvider credsProvider, FluxerInstance instance, Bot? main)
    {
        var links = main?.Services.GetRequiredService<AccountLinks>() ?? new AccountLinks();
        var side = new FluxerSide(instance, links, main?._db ?? new NadekoDbService(credsProvider), main);
        return new(main is null ? 0 : credsProvider.AllCreds.TotalShards,
            new FluxerCredsProvider(credsProvider, links, sharesCache: main is not null),
            null,
            null,
            exitsOnRefusedIntents: false,
            side)
        {
            HasOtherSide = main is not null
        };
    }

    public static TimeSpan NextLoginDelay(TimeSpan delay)
        => delay * 2 < _maxLoginDelay ? delay * 2 : _maxLoginDelay;

    // Ends only after a login. A side which stays off waits here until the program starts again.
    private async Task LoginSideAsync(string token)
    {
        if (_fluxer is not null)
            await _fluxer.Links.LoadAsync(_db);

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task OnReady()
        {
            if (ready.TrySetResult() && _fluxer is null)
                _ = ClosePrivateChannelsAsync();

            return Task.CompletedTask;
        }

        // Discord.Net does not check the token at login. It connects again and again when the platform refuses it.
        Task OnRefused(Exception ex)
        {
            if (GatewayClose.CodeOf(ex) == (_fluxer is null ? SelfHostIntents.DISALLOWED_INTENTS_CLOSE_CODE : FluxerSocket.STOP_CODE))
                refused.TrySetResult();
            else if (ex is HttpException { HttpCode: HttpStatusCode.Unauthorized } && !refused.Task.IsCompleted)
            {
                LogLoginError(ex);
                refused.TrySetResult();
            }

            return Task.CompletedTask;
        }

        Log.Information("Shard {ShardId} logging in ...", Client.ShardId);
        Client.Ready += OnReady;
        Client.Disconnected += OnRefused;
        for (var delay = _firstLoginDelay;; delay = NextLoginDelay(delay))
        {
            try
            {
                // Discord.Net knows only the format of a Discord token.
                await Client.LoginAsync(TokenType.Bot, token, validateToken: _fluxer is null);
                if (_fluxer is not null && !await IsKnownFluxerServerAsync(_fluxer.Instance.WebApp))
                    await StayOffAsync(5);

                await Client.StartAsync();
                break;
            }
            catch (Exception ex)
            {
                LogLoginError(ex);
                if (!HasOtherSide)
                    Helpers.ReadErrorAndExit(ex is HttpException ? 101 : 5);

                if (ex is HttpException { HttpCode: HttpStatusCode.Unauthorized })
                    await StayOffAsync(101);

                Log.Warning("The bot tries to log in to {Platform} again in {Delay}", Platform, delay);
                await Task.Delay(delay);
            }
        }

        if (await Task.WhenAny(ready.Task, refused.Task) == refused.Task)
            await StayOffAsync(101);

        Client.Ready -= OnReady;
        if (_fluxer is null)
            _ = StayOffWhenRefusedAsync(refused.Task);
        else
            Client.Disconnected -= OnRefused;

        Client.JoinedGuild += Client_JoinedGuild;
        Client.LeftGuild += Client_LeftGuild;
        Log.Information("Shard {ShardId} logged in", Client.ShardId);
    }

    private async Task ClosePrivateChannelsAsync()
    {
        try
        {
            foreach (var channel in await Client.GetDMChannelsAsync())
                await channel.CloseAsync();
        }
        catch
        {
            // ignored
        }
    }

    // Discord can refuse the token or an intent later too, and each try uses one of the bot's daily logins.
    private async Task StayOffWhenRefusedAsync(Task refused)
    {
        await refused;
        await StayOffAsync(101);
    }

    private async Task StayOffAsync(int exitCode)
    {
        try
        {
            await Client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The gateway did not close cleanly");
        }

        if (!HasOtherSide)
            Helpers.ReadErrorAndExit(exitCode);

        Log.Error("The bot stays off on {Platform} until you correct the error above and restart it. It continues on the other platform", Platform);
        await Task.Delay(Timeout.Infinite);
    }

    private void LogLoginError(Exception ex)
    {
        if (_fluxer is not null)
        {
            if (ex is HttpException { HttpCode: HttpStatusCode.Unauthorized })
                Log.Error("Fluxer refused the token of the bot. Correct fluxer.token in creds.yml and restart the bot");
            else
                Log.Error(ex, "Could not connect to Fluxer");
        }
        else if (ex is HttpException http)
            LoginErrorHandler.Handle(http);
        else
            LoginErrorHandler.Handle(ex);
    }

    private async Task<bool> IsKnownFluxerServerAsync(string webApp)
    {
        var application = await Client.GetApplicationInfoAsync();
        if (await FluxerServers.FindConflictAsync(_db, webApp, application.Id) is not { } known)
            return true;

        Log.Error("The database has the data of the Fluxer server {KnownServer}, but the server at fluxer.url in creds.yml is {NewServer}. "
                  + "The ids belong to other people there, so the bot stays off on Fluxer. "
                  + "Put the old address back, or use a new database",
            known,
            webApp);
        await Client.LogoutAsync();
        return false;
    }

    // Discord.Net throws this after it removed the private channel of a newly linked member (see FluxerEvents).
    private bool IsExpectedFluxerErrorInternal(LogMessage msg)
        => _fluxer is not null
           && msg.Exception is NotImplementedException
           && msg.Message?.Contains("(CHANNEL_DELETE)", StringComparison.Ordinal) == true;
}
