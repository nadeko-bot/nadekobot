namespace NadekoBot.Hosted;

public sealed record AiProvider(string Id, string ApiUrl, string Model, string ReasoningEffort);

// A hosted bot runs in the network of its host, so its owner picks from this list and never writes a URL.
public static class AiProviders
{
    // OpenAI takes tools in chat completions only with the effort "none".
    private static readonly AiProvider[] _all =
    [
        new("openrouter", "https://openrouter.ai/api", "deepseek/deepseek-v4.1-flash-1214", "low"),
        new("deepseek", "https://api.deepseek.com", "deepseek-flash", "low"),
        new("openai", "https://api.openai.com", "gpt-6-luna", "none"),
    ];

    public static AiProvider? Find(string id)
        => Array.Find(_all, x => string.Equals(x.Id, id, StringComparison.Ordinal));

    // Null for a URL which is not in the list, for example from an imported settings file.
    public static AiProvider? FindByUrl(string? apiUrl)
        => Array.Find(_all, x => string.Equals(x.ApiUrl, apiUrl?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
}
