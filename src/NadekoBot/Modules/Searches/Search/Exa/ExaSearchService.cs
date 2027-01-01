using System.Net;
using System.Text.Json;
using NadekoBot.Modules.Searches.GoogleScrape;

namespace NadekoBot.Modules.Searches.Exa;

public sealed class ExaSearchService(IHttpClientFactory httpFactory, IBotCredsProvider creds)
    : SearchApiServiceBase<ExaSearchResponse>(httpFactory, creds), INService
{
    protected override string Site => "Exa";
    protected override string Url => "https://api.exa.ai/search";
    protected override string KeyName => "exaApiKey";

    protected override string? GetKey(IBotCreds botCreds)
        => botCreds.ExaApiKey;

    // "lite" refuses a request with any field which it does not support.
    protected override object CreateRequest(string query)
        => new
        {
            query,
            type = "lite",
            numResults = RESULT_COUNT,
            moderation = true,
            contents = new
            {
                highlights = new
                {
                    maxCharacters = MAX_EXCERPT_LENGTH
                }
            }
        };

    protected override IEnumerable<PlainSearchResultEntry?> GetEntries(ExaSearchResponse response)
        => (response.Results ?? [])
            .Select(static x =>
            {
                var text = x?.Highlights is { } highlights ? string.Join('\n', highlights) : null;
                return CreateEntry(x?.Title, x?.Url, text, text);
            });

    protected override SearchApiError ReadError(HttpStatusCode status, JsonElement body)
    {
        var tag = GetString(body, "tag");
        return new(tag, tag is "PROHIBITED_CONTENT" or "CONTENT_FILTER_ERROR");
    }
}
