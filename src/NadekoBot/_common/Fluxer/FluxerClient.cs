using Discord.Net.Rest;

namespace NadekoBot.Common.Fluxer;

/// <summary>Points the settings of a Discord client to a Fluxer server.</summary>
public static class FluxerClient
{
    public static readonly TimeSpan OnlineCheckInterval = TimeSpan.FromSeconds(5);

    public static void Apply(DiscordSocketConfig config, FluxerInstance instance, AccountLinks links)
    {
        var ids = new FluxerIdMap(new Uri(instance.WebApp).Authority, links);
        var json = new FluxerJson(ids);
        FluxerLinks.Use(instance, links);
        var events = new FluxerEvents(json);
        FluxerMemberLists.Use(events.MemberLists);
        var rest = DefaultRestClientProvider.Create();

        // Discord.Net always passes the address of Discord, and the token must not go there.
        config.RestClientProvider = _ => new FluxerRestClient(rest(instance.Api), ids, json);
        config.WebSocketProvider = () =>
        {
            var socket = new FluxerSocket(instance.Gateway, events);
            links.Added += socket.StartFreshSession;
            return socket;
        };
        config.GatewayHost = instance.Gateway;
        config.GatewayIntents = GatewayIntents.All;
        config.DefaultRetryMode = RetryMode.Retry502 | RetryMode.RetryRatelimit;
    }

    /// <summary>For work that gets lost when it runs while Fluxer is offline.</summary>
    public static async Task WaitUntilOnlineAsync(this DiscordSocketClient client)
    {
        if (client.ConnectionState == ConnectionState.Connected)
            return;

        do
            await Task.Delay(OnlineCheckInterval);
        while (client.ConnectionState != ConnectionState.Connected);

        // The servers arrive after the connection.
        await Task.Delay(OnlineCheckInterval);
    }
}
