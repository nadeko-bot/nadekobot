using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NadekoBot.Common.Fluxer;

/// <summary>The addresses of one Fluxer server, from its discovery document.</summary>
public sealed record FluxerInstance(Uri Origin, string Api, string Gateway, string Media, string StaticCdn, string Invite, string WebApp)
{
    public const string DEFAULT_URL = "https://fluxer.com";

    public static async Task<FluxerInstance> LoadAsync(string? url, CancellationToken cancel = default)
    {
        var origin = ParseOrigin(string.IsNullOrWhiteSpace(url) ? DEFAULT_URL : url);

        // The token goes to the addresses in the answer, so a redirect to another host is not accepted.
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        var doc = await http.GetFromJsonAsync<Discovery>(new Uri(origin, "/.well-known/fluxer"), cancel);
        if (doc?.Endpoints is not { } e)
            throw new JsonException("The Fluxer server sent no endpoints");

        return new(origin,
            Check(e.ApiPublic, "api_public", origin, "https", "http") + "/v1/",
            Check(e.Gateway, "gateway", origin, "wss", "ws"),
            Check(e.Media, "media", origin, "https", "http"),
            Check(e.StaticCdn, "static_cdn", origin, "https", "http"),
            Check(e.Invite, "invite", origin, "https", "http"),
            Check(e.WebApp, "webapp", origin, "https", "http"));
    }

    private static Uri ParseOrigin(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new ArgumentException("The url of the Fluxer server must start with https://");

        return new(uri.GetLeftPart(UriPartial.Authority));
    }

    // Plain http and ws send the token in clear text, so only a server on this machine may use them.
    private static string Check(string? value, string name, Uri origin, string secure, string plain)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == secure || (uri.Scheme == plain && uri.IsLoopback && origin.IsLoopback)))
            return value.TrimEnd('/');

        throw new JsonException($"The Fluxer server sent no safe address for {name}");
    }

    public sealed class Discovery
    {
        [JsonPropertyName("endpoints")]
        public DiscoveryEndpoints? Endpoints { get; set; }
    }

    public sealed class DiscoveryEndpoints
    {
        [JsonPropertyName("api_public")]
        public string? ApiPublic { get; set; }

        [JsonPropertyName("gateway")]
        public string? Gateway { get; set; }

        [JsonPropertyName("media")]
        public string? Media { get; set; }

        [JsonPropertyName("static_cdn")]
        public string? StaticCdn { get; set; }

        [JsonPropertyName("invite")]
        public string? Invite { get; set; }

        [JsonPropertyName("webapp")]
        public string? WebApp { get; set; }
    }
}
