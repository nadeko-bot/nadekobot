using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using MorseCode.ITask;
using NadekoBot.Modules.Searches.GoogleScrape;

namespace NadekoBot.Modules.Searches.Bing;

public sealed class BingScrapeService : SearchServiceBase, INService
{
    private const int MAX_BODY_BYTES = 2 * 1024 * 1024;
    private static readonly TimeSpan REQUEST_TIMEOUT = TimeSpan.FromSeconds(15);
    private const string USER_AGENT = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly HtmlParser _parser = new(new()
    {
        IsScripting = false,
        IsEmbedded = false,
        IsSupportingProcessingInstructions = false,
        IsKeepingSourceReferences = false,
        IsNotSupportingFrames = true
    });

    private readonly IHttpClientFactory _httpFactory;

    public BingScrapeService(IHttpClientFactory httpFactory)
        => _httpFactory = httpFactory;

    public override async ITask<BingSearchResult?> SearchAsync(string? query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var startTime = Stopwatch.GetTimestamp();
        var html = await GetHtmlAsync(
            $"https://www.bing.com/search?q={Uri.EscapeDataString(query)}&adlt=strict&setlang=en",
            "web");
        if (html is null)
            return null;

        var entries = ParseWebEntries(html);
        if (entries.Count == 0)
            return null;

        return new BingSearchResult
        {
            Answer = null,
            Entries = entries,
            Info = new PlainSearchResultInfo
            {
                TotalResults = entries.Count.ToString(CultureInfo.InvariantCulture),
                SearchTime = Stopwatch.GetElapsedTime(startTime).TotalSeconds.ToString("N2", CultureInfo.InvariantCulture)
            }
        };
    }

    public override async ITask<BingImageSearchResult?> SearchImagesAsync(string query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var startTime = Stopwatch.GetTimestamp();
        var html = await GetHtmlAsync(
            $"https://www.bing.com/images/async?q={Uri.EscapeDataString(query)}&first=0&count=35&adlt=strict&mmasync=1",
            "image");
        if (html is null)
            return null;

        var entries = ParseImageEntries(html);
        if (entries.Count == 0)
            return null;

        return new BingImageSearchResult
        {
            Entries = entries,
            Info = new PlainSearchResultInfo
            {
                TotalResults = entries.Count.ToString(CultureInfo.InvariantCulture),
                SearchTime = Stopwatch.GetElapsedTime(startTime).TotalSeconds.ToString("N2", CultureInfo.InvariantCulture)
            }
        };
    }

    private async Task<string?> GetHtmlAsync(string url, string kind)
    {
        using var http = _httpFactory.CreateClient("bing");
        using var cts = new CancellationTokenSource(REQUEST_TIMEOUT);

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            msg.Headers.Add("User-Agent", USER_AGENT);
            using var response = await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("Bing {Kind} search answered {StatusCode}", kind, (int)response.StatusCode);
                return null;
            }

            await using var stream = await ExternalHttp.ReadLimitedStreamAsync(response.Content, MAX_BODY_BYTES, cts.Token);
            if (stream is null)
            {
                Log.Warning("Bing {Kind} search answer is larger than {MaxBytes} bytes", kind, MAX_BODY_BYTES);
                return null;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync(cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException
                                       or OperationCanceledException
                                       or IOException
                                       or InvalidDataException
                                       or UriFormatException)
        {
            Log.Warning(ex, "Bing {Kind} search did not answer", kind);
            return null;
        }
    }

    public static IReadOnlyList<PlainSearchResultEntry> ParseWebEntries(string html)
    {
        using var document = _parser.ParseDocument(html);
        var entries = new List<PlainSearchResultEntry>();

        foreach (var item in document.QuerySelectorAll("li.b_algo"))
        {
            if (item.QuerySelector("h2 a") is not IHtmlAnchorElement anchor)
                continue;

            var title = anchor.TextContent?.Trim();
            if (string.IsNullOrWhiteSpace(title))
                continue;

            var url = DecodeBingLink(anchor.Href);
            if (!IsHttpLink(url))
                continue;

            var snippet = item.QuerySelector(".b_caption p");
            if (snippet is not null)
            {
                foreach (var more in snippet.QuerySelectorAll("a.b_algoReadMore"))
                    more.Remove();
            }

            var description = snippet?.TextContent.Trim();
            entries.Add(new PlainSearchResultEntry
            {
                Title = title,
                Url = url,
                DisplayUrl = url,
                Description = string.IsNullOrWhiteSpace(description) ? null : description
            });
        }

        return entries;
    }

    public static IReadOnlyList<BingImageEntry> ParseImageEntries(string html)
    {
        using var document = _parser.ParseDocument(html);
        var entries = new List<BingImageEntry>();
        var candidates = 0;
        JsonException? unreadable = null;

        foreach (var item in document.QuerySelectorAll("a.iusc"))
        {
            var json = item.GetAttribute("m");
            if (string.IsNullOrWhiteSpace(json))
                continue;

            candidates++;
            BingImageMetadata? meta;
            try
            {
                meta = JsonSerializer.Deserialize<BingImageMetadata>(json);
            }
            catch (JsonException ex)
            {
                unreadable ??= ex;
                continue;
            }

            if (meta?.Murl is not { Length: > 0 } murl || !IsHttpLink(murl))
                continue;

            entries.Add(new BingImageEntry { Link = murl });
        }

        if (candidates > 0 && entries.Count == 0 && unreadable is not null)
            SiteAnswer.LogUnreadable("Bing", unreadable);

        return entries;
    }

    private static string DecodeBingLink(string href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)
            || !(uri.Host.Equals("bing.com", StringComparison.OrdinalIgnoreCase)
                 || uri.Host.EndsWith(".bing.com", StringComparison.OrdinalIgnoreCase))
            || !uri.AbsolutePath.Equals("/ck/a", StringComparison.OrdinalIgnoreCase))
            return href;

        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!part.StartsWith("u=", StringComparison.Ordinal))
                continue;

            var value = Uri.UnescapeDataString(part[2..]);
            if (!value.StartsWith("a1", StringComparison.Ordinal))
                return href;

            var base64 = value[2..].Replace('-', '+').Replace('_', '/');
            var padding = (4 - base64.Length % 4) % 4;
            try
            {
                return Encoding.UTF8.GetString(
                    Convert.FromBase64String(base64.PadRight(base64.Length + padding, '=')));
            }
            catch (FormatException)
            {
                return href;
            }
        }

        return href;
    }

    private static bool IsHttpLink(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private sealed class BingImageMetadata
    {
        [JsonPropertyName("murl")]
        public string? Murl { get; set; }
    }
}
