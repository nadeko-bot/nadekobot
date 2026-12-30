using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MorseCode.ITask;
using NadekoBot.Modules.Searches.GoogleScrape;

namespace NadekoBot.Modules.Searches;

public readonly record struct SearchApiError(string? Code, bool IsContentRefusal);

// A paid search API which takes a JSON body and a bearer key. A failure throws WebSearchException.
public abstract partial class SearchApiServiceBase<TResponse>(IHttpClientFactory httpFactory, IBotCredsProvider creds)
    : SearchServiceBase
    where TResponse : class
{
    // Both providers ask the same price for 1 and for 10 results.
    protected const int RESULT_COUNT = 10;
    protected const int MAX_EXCERPT_LENGTH = 800;

    private const int MAX_DESCRIPTION_LENGTH = 200;
    private const int MAX_BODY_BYTES = 512 * 1024;
    private const int MAX_ERROR_CODE_LENGTH = 64;
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(15);

    protected abstract string Site { get; }
    protected abstract string Url { get; }
    protected abstract string KeyName { get; }

    protected abstract string? GetKey(IBotCreds botCreds);
    protected abstract object CreateRequest(string query);
    protected abstract IEnumerable<PlainSearchResultEntry?> GetEntries(TResponse response);
    protected abstract SearchApiError ReadError(HttpStatusCode status, JsonElement body);

    public override async ITask<ISearchResult?> SearchAsync(string? query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var key = GetKey(creds.GetCreds())?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new WebSearchException($"{KeyName} is not set in creds.yml");

        var startTime = Stopwatch.GetTimestamp();
        var response = await SendAsync(key, query);
        if (response is null)
            return null;

        var entries = GetEntries(response).OfType<PlainSearchResultEntry>().Take(RESULT_COUNT).ToList();
        if (entries.Count == 0)
            return null;

        return new PlainGoogleScrapeSearchResult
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

    public override ITask<IImageSearchResult?> SearchImagesAsync(string query)
        => throw new NotSupportedException();

    protected static PlainSearchResultEntry? CreateEntry(string? title, string? url, string? description, string? excerpt)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        var link = uri.AbsoluteUri;
        return new PlainSearchResultEntry
        {
            Title = OneLine(title) ?? link,
            Url = link,
            DisplayUrl = link,
            Description = OneLine(description)?.TrimTo(MAX_DESCRIPTION_LENGTH),
            Excerpt = OneLine(excerpt)?.TrimTo(MAX_EXCERPT_LENGTH)
        };
    }

    protected static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // Returns null when the provider refuses the query because of its content.
    private async Task<TResponse?> SendAsync(string key, string query)
    {
        try
        {
            using var cts = new CancellationTokenSource(_requestTimeout);
            using var http = httpFactory.CreateClient(ExternalHttp.CLIENT_NAME);
            using var msg = new HttpRequestMessage(HttpMethod.Post, Url);
            // The handler drops this header on a redirect. It would send any other key header to the new host.
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            msg.Content = JsonContent.Create(CreateRequest(query));

            using var res = await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var read = await ExternalHttp.ReadLimitedAsync(res.Content, MAX_BODY_BYTES, cts.Token);
            if (read is not { } body)
                throw new WebSearchException($"{Site} sent an answer larger than {MAX_BODY_BYTES} bytes");

            try
            {
                if (res.IsSuccessStatusCode)
                    return JsonSerializer.Deserialize<TResponse>(body.Buffer.AsSpan(0, body.Length));

                var error = ParseError(res.StatusCode, body.Buffer.AsMemory(0, body.Length));
                return error.IsContentRefusal ? null : throw CreateException(res.StatusCode, error.Code);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(body.Buffer, clearArray: true);
            }
        }
        catch (JsonException ex)
        {
            SiteAnswer.LogUnreadable(Site, ex);
            throw new WebSearchException($"{Site} sent an answer which the bot cannot read");
        }
        catch (Exception ex) when (ex is HttpRequestException
                                       or OperationCanceledException
                                       or IOException
                                       or InvalidDataException
                                       or FormatException)
        {
            throw new WebSearchException($"{Site} did not answer", ex);
        }
    }

    private SearchApiError ParseError(HttpStatusCode status, ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ReadError(status, doc.RootElement);
        }
        catch (JsonException)
        {
            // A gateway answers with HTML. The status is enough then.
            return default;
        }
    }

    private WebSearchException CreateException(HttpStatusCode status, string? code)
    {
        var reason = code is { Length: > 0 and <= MAX_ERROR_CODE_LENGTH }
                     && code.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? $"{(int)status} {code}"
            : ((int)status).ToString(CultureInfo.InvariantCulture);

        return status == HttpStatusCode.Unauthorized
            ? new WebSearchException($"{Site} refused the key: {reason}. Check {KeyName} in creds.yml")
            : new WebSearchException($"{Site} refused the request: {reason}");
    }

    // Both providers send page text as Markdown. A heading mark means nothing after the lines are joined.
    [GeneratedRegex(@"^[ \t]*#{1,6}[ \t]+", RegexOptions.Multiline)]
    private static partial Regex HeadingMarkRegex();

    // Only a web address counts as a link, so code such as "[Test](int x)" stays.
    [GeneratedRegex(@"!?\[([^\[\]]*)\]\((?:https?:/)?/[^()\s]*\)")]
    private static partial Regex LinkRegex();

    private static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        text = LinkRegex().Replace(HeadingMarkRegex().Replace(text, string.Empty), "$1");
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text;
    }
}
