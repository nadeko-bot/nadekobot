namespace NadekoBot.Common;

public enum BotPlatform
{
    Discord,
    Fluxer
}

/// <summary>The clients of both sides, for a member who is on the other platform. Without a Fluxer side it has only the one of Discord.</summary>
public class PlatformClients(DiscordSocketClient? discord, Bot? bot = null) : INService
{
    private volatile DiscordSocketClient? _fluxer;

    // Before the login and after a failed one, a client has no user and cannot send a request.
    private DiscordSocketClient? Discord
        => discord?.CurrentUser is null ? null : discord;

    private DiscordSocketClient? Fluxer
        => _fluxer?.CurrentUser is null ? null : _fluxer;

    public static PlatformClients OnlyFluxer(DiscordSocketClient client)
    {
        var clients = new PlatformClients(null);
        clients.AddFluxer(client);
        return clients;
    }

    public void AddFluxer(DiscordSocketClient client)
        => _fluxer = client;

    /// <summary>True when the owner set up both platforms, also while one of them is off.</summary>
    public virtual bool ExpectsBoth
        => bot?.HasOtherSide == true;

    public virtual bool HasBoth
        => Fluxer is not null && Discord is not null;

    public IUser? GetBot(BotPlatform platform)
        => (platform == BotPlatform.Fluxer ? Fluxer : Discord)?.CurrentUser;

    /// <summary>The account of the bot on the other platform, or 0. Both accounts keep fees, so decay and leaderboards skip them.</summary>
    public ulong GetOtherBotId(ulong botId)
        => GetBot(FluxerIdMap.IsFluxer(botId) ? BotPlatform.Discord : BotPlatform.Fluxer)?.Id ?? 0;

    /// <summary>Ends when the bot is online on Fluxer. Without an end when it stays off there.</summary>
    public virtual async Task WaitForFluxerAsync()
    {
        while (_fluxer is null)
            await Task.Delay(FluxerClient.OnlineCheckInterval);

        await _fluxer.WaitUntilOnlineAsync();
    }

    /// <summary>The user from the cache or a request, or null when nobody has this id or that platform is off.</summary>
    public virtual async Task<IUser?> GetUserAsync(ulong id)
    {
        if (!FluxerIdMap.IsFluxer(id))
            return Discord is { } discord ? discord.GetUser(id) ?? (IUser?)await discord.Rest.GetUserAsync(id) : null;

        // A command on Discord can ask for this user, and must not fail or wait because Fluxer is offline.
        if (Fluxer is not { } fluxer)
            return null;

        return fluxer.GetUser(id)
               ?? (fluxer.ConnectionState == ConnectionState.Connected ? await fluxer.GetMissingFluxerUserAsync(id) : null);
    }

    public IUser? GetCachedUser(ulong id)
        => (FluxerIdMap.IsFluxer(id) ? Fluxer : Discord)?.GetUser(id);
}
