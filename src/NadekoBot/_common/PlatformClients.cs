namespace NadekoBot.Common;

/// <summary>The logged in clients of both sides, for a member who is on the other platform.</summary>
public sealed class PlatformClients
{
    private volatile DiscordSocketClient? _discord;
    private volatile DiscordSocketClient? _fluxer;

    public void Set(BotPlatform platform, DiscordSocketClient client)
    {
        if (platform == BotPlatform.Fluxer)
            _fluxer = client;
        else
            _discord = client;
    }

    public bool HasBoth
        => _discord?.CurrentUser is not null && _fluxer?.CurrentUser is not null;

    public IUser? GetBot(BotPlatform platform)
        => (platform == BotPlatform.Fluxer ? _fluxer : _discord)?.CurrentUser;

    /// <summary>The accounts of the bot itself. They keep the fees, so decay and leaderboards skip them.</summary>
    public IReadOnlyList<ulong> BotIds
        => new[] { _discord, _fluxer }
           .Select(static x => x?.CurrentUser?.Id ?? 0)
           .Where(static x => x != 0)
           .ToArray();

    /// <summary>The user from the cache or a request, or null when nobody has this id or that platform is off.</summary>
    public async Task<IUser?> GetUserAsync(ulong id)
    {
        if ((FluxerIdMap.IsFluxer(id) ? _fluxer : _discord) is not { } client)
            return null;

        return client.GetUser(id) ?? (IUser?)await client.Rest.GetUserAsync(id);
    }

    public IUser? GetCachedUser(ulong id)
        => (FluxerIdMap.IsFluxer(id) ? _fluxer : _discord)?.GetUser(id);
}
