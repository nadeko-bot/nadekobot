using System.Text.Json.Serialization;

namespace NadekoBot.Modules.Searches.Exa;

public sealed class ExaSearchResponse
{
    [JsonPropertyName("results")]
    public List<ExaSearchEntry?>? Results { get; set; }
}

public sealed class ExaSearchEntry
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("highlights")]
    public List<string?>? Highlights { get; set; }
}
