namespace NadekoBot.Common.Fluxer;

public static class FluxerUsers
{
    /// <summary>Fluxer sends some members with only an id. The rest of the bot expects a name.</summary>
    public const string UNKNOWN_NAME = "unknown-user";

    private const int AUDIT_LOG_ENTRIES = 50;

    /// <summary>Asks Fluxer for the name of a member who left before the bot saw the name.</summary>
    public static async Task<IUser> WithNameAsync(this IUser user, DiscordSocketClient client)
    {
        if (user.Username != UNKNOWN_NAME || !FluxerIdMap.IsFluxer(client.CurrentUser.Id))
            return user;

        try
        {
            return (IUser?)await client.Rest.GetUserAsync(user.Id) ?? user;
        }
        catch (Exception ex) when (ex is HttpException or HttpRequestException or TimeoutException)
        {
            Log.Debug("Could not get the name of the Fluxer user {UserId}: {Error}", user.Id, ex.Message);
            return user;
        }
    }

    public static bool IsFluxer(this IDiscordClient client)
        => FluxerIdMap.IsFluxer(client.CurrentUser.Id);

    /// <summary>Fluxer does not send the members at startup, so a user can be missing in the cache. Returns null on Discord.</summary>
    public static async Task<IUser?> GetMissingFluxerUserAsync(this DiscordSocketClient client, ulong id)
    {
        if (!client.IsFluxer())
            return null;

        try
        {
            return await client.Rest.GetUserAsync(id);
        }
        catch (Exception ex) when (ex is HttpException or HttpRequestException or TimeoutException)
        {
            Log.Warning("Could not get the Fluxer user {UserId}: {Error}", id, ex.Message);
            return null;
        }
    }

    public static async Task<string?> GetBannerUrlAsync(this DiscordSocketClient client, ulong id)
    {
        var options = client.IsFluxer() ? new RequestOptions { AuditLogReason = FluxerRestClient.WITH_BANNER } : null;
        return (await client.Rest.GetUserAsync(id, options))?.GetBannerUrl();
    }

    /// <summary>The event of an audit log entry names only a member of the cache. Returns null on Discord.</summary>
    public static async Task<ulong?> GetMissingFluxerModeratorAsync(this SocketGuild guild, ulong entryId, ActionType action)
    {
        if (!FluxerIdMap.IsFluxer(guild.Id))
            return null;

        try
        {
            var entries = await guild.GetAuditLogsAsync(AUDIT_LOG_ENTRIES, actionType: action).FlattenAsync();
            return entries.FirstOrDefault(x => x.Id == entryId)?.User?.Id;
        }
        catch (Exception ex) when (ex is HttpException or HttpRequestException or TimeoutException)
        {
            Log.Warning("Could not read the audit log of the Fluxer server {GuildId}: {Error}", guild.Id, ex.Message);
            return null;
        }
    }

    /// <summary>Fluxer reports a channel that the bot must not see as missing. Discord refuses it.</summary>
    public static bool IsHiddenFluxerChannel(this HttpException ex, IChannel channel)
        => FluxerIdMap.IsFluxer(channel.Id) && ex.DiscordCode == DiscordErrorCode.UnknownChannel;
}
