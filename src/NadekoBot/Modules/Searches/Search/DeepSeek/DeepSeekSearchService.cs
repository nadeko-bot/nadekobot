using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using NadekoBot.Modules.Searches.GoogleScrape;

namespace NadekoBot.Modules.Searches.DeepSeek;

public sealed partial class DeepSeekSearchService(IHttpClientFactory httpFactory, IBotCredsProvider creds)
    : SearchApiServiceBase<DeepSeekSearchResponse>(httpFactory, creds), INService
{
    // DeepSeek sends the same status and code for a refused query and for a bad request.
    private const string CONTENT_REFUSAL = "Content Exists Risk";

    // DeepSeek adds the number of the matching page part to most links ("https://a.com/#1"). Its docs do not name this.
    [GeneratedRegex("#[0-9]+$")]
    private static partial Regex PartNumberRegex();

    protected override string Site => "DeepSeek";
    protected override string Url => "https://api.deepseek.com/v1/tools/search";
    protected override string KeyName => "deepSeekApiKey";

    protected override string? GetKey(IBotCreds botCreds)
        => botCreds.DeepSeekApiKey;

    protected override object CreateRequest(string query)
        => new
        {
            type = "text",
            query,
            count = RESULT_COUNT
        };

    protected override IEnumerable<PlainSearchResultEntry?> GetEntries(DeepSeekSearchResponse response)
        => (response.Results ?? [])
            .Select(static x => CreateEntry(x?.Title,
                x?.Url is { } url ? PartNumberRegex().Replace(url, string.Empty) : null,
                x?.Snippet,
                string.IsNullOrWhiteSpace(x?.Summary) ? x?.Snippet : x.Summary));

    protected override SearchApiError ReadError(HttpStatusCode status, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("error", out var error))
            return default;

        var isRefusal = status == HttpStatusCode.BadRequest
                        && GetString(error, "message")?.Contains(CONTENT_REFUSAL, StringComparison.OrdinalIgnoreCase) == true;

        return new(GetString(error, "code"), isRefusal);
    }
}
