using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NadekoBot.Modules.Music;

namespace NadekoBot.Modules.Searches;

public sealed record YoutubeShort(string Url, string Title);

public enum ShortsSearchStatus
{
    Ok,
    NoResults,
    ServerBusy,
    Failed
}

// SessionId names the list which the buttons of the answer read.
public readonly record struct ShortsSearchResult(
    ShortsSearchStatus Status,
    IReadOnlyList<YoutubeShort> Shorts,
    string SessionId = "");

// The music service when the bot has one. Else, on a self-hosted bot only, the search API of the YouTube website
// with its Shorts filter, which needs no key and no yt-dlp.
public sealed partial class YoutubeShortsService(
    IHttpClientFactory httpFactory,
    IBotCache cache,
    BotPolicy policy,
    MusicServiceClient music,
    TimeProvider? timeProvider = null) : INService
{
    public const int MAX_QUERY_LENGTH = 100;
    public const int MAX_SHORTS = 20;
    public const int MAX_TITLE_LENGTH = 200;

    // All hosted bots share one hourly limit of the music service, so one bot may use only a part of it.
    public const int MAX_SERVICE_SEARCHES_PER_HOUR = 100;

    private const int MAX_RESPONSE_BYTES = 2 * 1024 * 1024;
    private const string SITE = "YouTube Shorts search";
    private const string SEARCH_URL = "https://www.youtube.com/youtubei/v1/search?prettyPrint=false";
    private const string CLIENT_VERSION = "2.20251201.01.00";

    // The "Type: Shorts" filter of the YouTube search page.
    private const string SHORTS_FILTER = "EgIQCQ%3D%3D";

    private const string USER_AGENT =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36";

    private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _resultExpiry = TimeSpan.FromHours(1);
    private static readonly TimeSpan _serverSearchInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _serviceSearchWindow = TimeSpan.FromHours(1);

    // The buttons of an answer work this long after the last search for the same words.
    private static readonly TimeSpan _sessionExpiry = TimeSpan.FromHours(1);
    private const int SESSION_ID_LENGTH = 16;
    private static readonly JsonDocumentOptions _jsonOptions = new() { MaxDepth = 128 };

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // A hosted bot runs as one process, so this window counts the service searches of the whole bot.
    private readonly Queue<DateTimeOffset> _serviceSearches = new();
    private readonly Lock _serviceSearchLock = new();
    private DateTimeOffset _limitLoggedAt = DateTimeOffset.MinValue;

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}\z")]
    private static partial Regex VideoIdRegex();

    // beforeSearch runs only when YouTube is asked, so a cached or refused search costs no typing call.
    public async Task<ShortsSearchResult> SearchAsync(string query, ulong? guildId, Action? beforeSearch = null)
    {
        // The prefixes differ before the member's text starts, so a query cannot name the server key.
        var normalized = NormalizeQuery(query);
        var resultKey = new TypedKey<YoutubeShort[]>($"search:shorts:q:{normalized}");
        if ((await cache.GetAsync(resultKey)).TryGetValue(out var cached) && cached is { Length: > 0 })
            return await OpenSessionInternalAsync(normalized, cached);

        // A managed bot asks YouTube only through the music service, so without one it has no search.
        var viaService = music.IsConfigured;
        if (!viaService && policy.Managed)
            return new(ShortsSearchStatus.Failed, []);

        // The first check takes nothing, so a search which the hourly limit refuses leaves the server slot free.
        var limited = viaService && policy.Managed;
        if (limited && !TryServiceSearchInternal(take: false))
            return new(ShortsSearchStatus.Failed, []);

        // One YouTube search for each server in the interval; a cached query does not count.
        if (guildId is { } gid
            && !await cache.AddAsync(new TypedKey<bool>($"search:shorts:busy:{gid}"),
                true,
                _serverSearchInterval,
                overwrite: false))
            return new(ShortsSearchStatus.ServerBusy, []);

        if (limited && !TryServiceSearchInternal(take: true))
            return new(ShortsSearchStatus.Failed, []);

        beforeSearch?.Invoke();

        // A failure keeps the server slot, so a broken YouTube is not asked again at once.
        // A failed service search never falls back to a direct request.
        YoutubeShort[]? shorts;
        try
        {
            shorts = viaService ? await SearchServiceInternalAsync(normalized) : await FetchAsync(normalized);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            Log.Warning(ex, "YouTube Shorts search failed: {ErrorMessage}", ex.Message);
            return new(ShortsSearchStatus.Failed, []);
        }

        if (shorts is null)
            return new(ShortsSearchStatus.Failed, []);

        if (shorts.Length == 0)
            return new(ShortsSearchStatus.NoResults, []);

        await cache.AddAsync(resultKey, shorts, _resultExpiry);
        return await OpenSessionInternalAsync(normalized, shorts);
    }

    private bool TryServiceSearchInternal(bool take)
    {
        var now = _time.GetUtcNow();
        bool logLimit;
        lock (_serviceSearchLock)
        {
            while (_serviceSearches.TryPeek(out var oldest) && now - oldest >= _serviceSearchWindow)
                _serviceSearches.Dequeue();

            if (_serviceSearches.Count < MAX_SERVICE_SEARCHES_PER_HOUR)
            {
                if (take)
                    _serviceSearches.Enqueue(now);

                return true;
            }

            // The limit holds for the rest of the window, so one line for each window is enough.
            logLimit = now - _limitLoggedAt >= _serviceSearchWindow;
            if (logLimit)
                _limitLoggedAt = now;
        }

        if (logLimit)
            Log.Information("The bot used its {Limit} Shorts searches of this hour", MAX_SERVICE_SEARCHES_PER_HOUR);

        return false;
    }

    private async Task<YoutubeShort[]?> SearchServiceInternalAsync(string query)
    {
        if (await music.SearchShortsAsync(query, MAX_SHORTS) is not { } found)
            return null;

        // The client checked each id, and the link is built from it, never taken from the answer.
        var shorts = new List<YoutubeShort>(Math.Min(found.Length, MAX_SHORTS));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in found)
        {
            if (item.Id is not { } id || !seen.Add(id))
                continue;

            shorts.Add(new(ShortUrl(id), CleanTitle(item.Title)));
            if (shorts.Count == MAX_SHORTS)
                break;
        }

        return shorts.ToArray();
    }

    private static string ShortUrl(string videoId)
        => $"https://youtube.com/shorts/{videoId}";

    // A session has its own key, so the buttons keep their list for an hour after each search, also when the
    // result cache expires earlier.
    private async Task<ShortsSearchResult> OpenSessionInternalAsync(string normalized, YoutubeShort[] shorts)
    {
        var sessionId = SessionIdOf(normalized);
        await cache.AddAsync(SessionKey(sessionId), shorts, _sessionExpiry);
        return new(ShortsSearchStatus.Ok, shorts, sessionId);
    }

    // Null when the session expired.
    public async Task<YoutubeShort[]?> GetSessionAsync(string sessionId)
        => (await cache.GetAsync(SessionKey(sessionId))).TryGetValue(out var list) && list is { Length: > 0 }
            ? list
            : null;

    private static TypedKey<YoutubeShort[]> SessionKey(string sessionId)
        => new($"search:shorts:s:{sessionId}");

    // The words of a search can be 100 characters long, and a button id holds 100, so the id holds a hash of them.
    public static string SessionIdOf(string normalized)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..SESSION_ID_LENGTH];

    public static bool IsSessionId(string value)
    {
        if (value.Length != SESSION_ID_LENGTH)
            return false;

        foreach (var c in value)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }

        return true;
    }

    public static string FormatPage(YoutubeShort item, int index, int count)
    {
        var counter = $"**{index + 1}/{count}**";
        return item.Title.Length == 0
            ? $"{counter}\n{item.Url}"
            : $"{counter} · {item.Title}\n{item.Url}";
    }

    public static string NormalizeQuery(string query)
        => string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    // Null when YouTube did not give a readable answer.
    private async Task<YoutubeShort[]?> FetchAsync(string query)
    {
        var body = JsonSerializer.Serialize(new
        {
            context = new
            {
                client = new { clientName = "WEB", clientVersion = CLIENT_VERSION, hl = "en", gl = "US" },
                // Restricted mode hides mature videos.
                user = new { enableSafetyMode = true }
            },
            query,
            @params = SHORTS_FILTER
        });

        using var cts = new CancellationTokenSource(_requestTimeout);
        using var http = httpFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, SEARCH_URL);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.UserAgent.ParseAdd(USER_AGENT);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            Log.Warning("{Site} answered {StatusCode}", SITE, (int)response.StatusCode);
            return null;
        }

        if (await ExternalHttp.ReadLimitedAsync(response.Content, MAX_RESPONSE_BYTES, cts.Token) is not { } data)
        {
            Log.Warning("{Site} sent an answer larger than {MaxBytes} bytes", SITE, MAX_RESPONSE_BYTES);
            return null;
        }

        try
        {
            return ParseShorts(data.Buffer.AsMemory(0, data.Length));
        }
        // GetString throws InvalidOperationException for a string which is not valid UTF-8.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            SiteAnswer.LogUnreadable(SITE, ex);
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data.Buffer);
        }
    }

    // Keeps the Shorts in the order of the answer, each Short once.
    public static YoutubeShort[] ParseShorts(ReadOnlyMemory<byte> json)
    {
        using var doc = JsonDocument.Parse(json, _jsonOptions);
        var shorts = new List<YoutubeShort>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Collect(doc.RootElement, shorts, seen);
        return shorts.ToArray();
    }

    // The place of the Shorts in the answer changes between versions of the YouTube site, so the walk visits each object.
    private static void Collect(JsonElement element, List<YoutubeShort> shorts, HashSet<string> seen)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                Collect(item, shorts, seen);
                if (shorts.Count == MAX_SHORTS)
                    return;
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.NameEquals("shortsLockupViewModel"u8))
            {
                if (TryReadShort(prop.Value, out var id, out var title) && seen.Add(id))
                    shorts.Add(new(ShortUrl(id), CleanTitle(title)));
            }
            else
            {
                Collect(prop.Value, shorts, seen);
            }

            if (shorts.Count == MAX_SHORTS)
                return;
        }
    }

    // The link is built from a checked id, so it never carries other text from the answer.
    private static bool TryReadShort(JsonElement model, out string id, out string? title)
    {
        id = string.Empty;
        title = null;
        if (!TryGetString(model, out var rawId, "onTap", "innertubeCommand", "reelWatchEndpoint", "videoId")
            || !VideoIdRegex().IsMatch(rawId))
            return false;

        id = rawId;
        title = TryGetString(model, out var rawTitle, "overlayMetadata", "primaryText", "content") ? rawTitle : null;
        return true;
    }

    private static bool TryGetString(JsonElement element, out string value, params ReadOnlySpan<string> path)
    {
        value = string.Empty;
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
                return false;
        }

        if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } text)
            return false;

        value = text;
        return true;
    }

    // Drops links and invites, so the page unfurls only the Short.
    public static string CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var sb = new StringBuilder();
        foreach (var word in title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Contains("://", StringComparison.Ordinal) || word.IsDiscordInvite())
                continue;

            if (sb.Length + word.Length + 1 > MAX_TITLE_LENGTH)
                break;

            if (sb.Length > 0)
                sb.Append(' ');

            sb.Append(word);
        }

        return Format.Sanitize(sb.ToString().SanitizeAllMentions());
    }
}
