namespace NadekoBot.Modules.Searches;

public interface ISearchResultEntry
{
    string Title { get; }
    string Url { get; }
    string DisplayUrl { get; }
    string? Description { get; }

    // A longer text for the AI agent. Null when the engine has only the description.
    string? Excerpt => null;
}