using System.Text.Json.Serialization;

namespace NadekoBot.Modules.Searches.DeepSeek;

public sealed class DeepSeekSearchResponse
{
    [JsonPropertyName("results")]
    public List<DeepSeekSearchEntry?>? Results { get; set; }
}

public sealed class DeepSeekSearchEntry
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("snippet")]
    public string? Snippet { get; set; }

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }
}
