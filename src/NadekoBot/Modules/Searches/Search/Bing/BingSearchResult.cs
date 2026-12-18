namespace NadekoBot.Modules.Searches.Bing;

public sealed class BingSearchResult : ISearchResult
{
    public required string? Answer { get; init; }
    public required IReadOnlyCollection<ISearchResultEntry> Entries { get; init; }
    public required ISearchResultInformation Info { get; init; }
}

public sealed class BingImageSearchResult : IImageSearchResult
{
    public required ISearchResultInformation Info { get; init; }
    public required IReadOnlyCollection<IImageSearchResultEntry> Entries { get; init; }
}

public sealed class BingImageEntry : IImageSearchResultEntry
{
    public required string Link { get; init; }
}
