namespace NadekoBot.Modules.Searches;

// The message goes to the log, so it never holds the query, the key or a sentence from the provider.
public sealed class WebSearchException(string message, Exception? innerException = null)
    : Exception(message, innerException);
