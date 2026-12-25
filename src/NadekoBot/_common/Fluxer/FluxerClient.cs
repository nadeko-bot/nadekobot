using Discord.Net.Rest;

namespace NadekoBot.Common.Fluxer;

/// <summary>Points the settings of a Discord client to a Fluxer server.</summary>
public static class FluxerClient
{
    public static void Apply(DiscordSocketConfig config, FluxerInstance instance)
    {
        var ids = new FluxerIdMap(new Uri(instance.WebApp).Authority);
        var json = new FluxerJson(ids);
        var events = new FluxerEvents(json);
        var rest = DefaultRestClientProvider.Create();

        // Discord.Net always passes the address of Discord, and the token must not go there.
        config.RestClientProvider = _ => new FluxerRestClient(rest(instance.Api), ids, json);
        config.WebSocketProvider = () => new FluxerSocket(instance.Gateway, events);
        config.GatewayHost = instance.Gateway;
        config.GatewayIntents = GatewayIntents.All;
        config.DefaultRetryMode = RetryMode.Retry502 | RetryMode.RetryRatelimit;
    }
}
