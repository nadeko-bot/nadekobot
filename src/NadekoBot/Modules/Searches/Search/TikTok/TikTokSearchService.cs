using System.Text;
using System.Text.RegularExpressions;

namespace NadekoBot.Modules.Searches;

public sealed record TikTokVideo(string Url, string Caption);

public enum TikTokSearchStatus
{
    Ok,
    NoResults,
    ServerBusy
}

public readonly record struct TikTokSearchResult(TikTokSearchStatus Status, IReadOnlyList<TikTokVideo> Videos);

// TikTok's own search needs signed requests, so the bot finds videos through its web search engine.
public sealed partial class TikTokSearchService(ISearchServiceFactory searchFactory, IBotCache cache) : INService
{
    public const int MAX_QUERY_LENGTH = 100;
    public const int MAX_VIDEOS = 20;
    public const int MAX_CAPTION_LENGTH = 200;

    private const string TITLE_SUFFIX = " | TikTok";
    private static readonly TimeSpan _resultExpiry = TimeSpan.FromHours(1);
    private static readonly TimeSpan _serverSearchInterval = TimeSpan.FromSeconds(5);

    [GeneratedRegex(@"^/@(?<user>[A-Za-z0-9_.]{2,24})/video/(?<id>[0-9]{10,25})/?$")]
    private static partial Regex VideoPathRegex();

    // beforeEngineSearch runs only when the engine is asked, so a cached or refused search costs no typing call.
    public async Task<TikTokSearchResult> SearchAsync(string query, ulong? guildId, Action? beforeEngineSearch = null)
    {
        // The prefixes differ before the member's text starts, so a query cannot name the server key.
        var resultKey = new TypedKey<TikTokVideo[]>($"search:tiktok:q:{NormalizeQuery(query)}");
        if ((await cache.GetAsync(resultKey)).TryGetValue(out var cached) && cached is { Length: > 0 })
            return new(TikTokSearchStatus.Ok, cached);

        // One engine search for each server in the interval; a cached query does not count.
        if (guildId is { } gid
            && !await cache.AddAsync(new TypedKey<bool>($"search:tiktok:busy:{gid}"),
                true,
                _serverSearchInterval,
                overwrite: false))
            return new(TikTokSearchStatus.ServerBusy, []);

        beforeEngineSearch?.Invoke();

        ISearchResult? data;
        try
        {
            data = await searchFactory.GetSearchService().SearchAsync("site:tiktok.com " + query);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            Log.Warning(ex, "TikTok search through the web search engine failed: {ErrorMessage}", ex.Message);
            return new(TikTokSearchStatus.NoResults, []);
        }

        var videos = ParseVideos(data?.Entries);
        if (videos.Length == 0)
            return new(TikTokSearchStatus.NoResults, []);

        await cache.AddAsync(resultKey, videos, _resultExpiry);
        return new(TikTokSearchStatus.Ok, videos);
    }

    public static string NormalizeQuery(string query)
        => string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    // Keeps only video links, in the order of the engine, each video once.
    public static TikTokVideo[] ParseVideos(IEnumerable<ISearchResultEntry>? entries)
    {
        if (entries is null)
            return [];

        var videos = new List<TikTokVideo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!TryGetVideoLink(entry.Url, out var link, out var id) || !seen.Add(id))
                continue;

            videos.Add(new(link, CleanCaption(entry.Title)));
            if (videos.Count == MAX_VIDEOS)
                break;
        }

        return videos.ToArray();
    }

    // The link is built again from the user and the id, so it never carries text from the engine.
    public static bool TryGetVideoLink(string? url, out string link, out string id)
    {
        link = id = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.Host is not ("tiktok.com" or "www.tiktok.com" or "m.tiktok.com"))
            return false;

        var match = VideoPathRegex().Match(uri.AbsolutePath);
        if (!match.Success)
            return false;

        id = match.Groups["id"].Value;
        link = $"https://www.tiktok.com/@{match.Groups["user"].Value}/video/{id}";
        return true;
    }

    // Drops links and invites, so the page unfurls only the video.
    public static string CleanCaption(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var text = title.Trim();
        if (text.EndsWith(TITLE_SUFFIX, StringComparison.OrdinalIgnoreCase))
            text = text[..^TITLE_SUFFIX.Length];

        var sb = new StringBuilder();
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Contains("://", StringComparison.Ordinal) || word.IsDiscordInvite())
                continue;

            if (sb.Length + word.Length + 1 > MAX_CAPTION_LENGTH)
                break;

            if (sb.Length > 0)
                sb.Append(' ');

            sb.Append(word);
        }

        return Format.Sanitize(sb.ToString().SanitizeAllMentions());
    }
}
