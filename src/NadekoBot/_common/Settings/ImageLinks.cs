using System.Diagnostics.CodeAnalysis;

namespace NadekoBot.Services;

public static class ImageLinks
{
    public const int MAX_LENGTH = 512;

    // A managed bot takes only https: the dashboard preview loads only https, and a managed bot reads no local files.
    public static bool IsValid(Uri? link, bool managed)
        => link is { IsAbsoluteUri: true }
           && link.UserInfo.Length == 0
           && link.AbsoluteUri.Length <= MAX_LENGTH
           && link.Scheme switch
           {
               "https" => link.Host.Length > 0,
               "http" => !managed && link.Host.Length > 0,
               "file" => !managed,
               _ => false
           };

    public static bool AreValid(Uri[]? links, int min, int max, bool managed)
    {
        if (links is null || links.Length < min || links.Length > max)
            return false;

        foreach (var link in links)
        {
            if (!IsValid(link, managed))
                return false;
        }

        return true;
    }

    public static bool TryParse(string? input, [NotNullWhen(true)] out Uri? link)
    {
        link = null;
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MAX_LENGTH)
            return false;

        // Uri escapes a space, so two links on one line would become one link.
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
                return false;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out link);
    }

    // One link on each line. Spaces and \r at the ends of a line, and empty lines, do not count.
    public static bool TryParseList(string? input, int max, [NotNullWhen(true)] out Uri[]? links)
    {
        links = null;
        if (input is null)
            return false;

        var lines = input.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length > max)
            return false;

        var result = new Uri[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            if (!TryParse(lines[i], out var link))
                return false;

            result[i] = link;
        }

        links = result;
        return true;
    }

    public static string Print(Uri? link)
        => link is null ? "" : link.IsAbsoluteUri ? link.AbsoluteUri : link.OriginalString;

    public static string PrintList(Uri[]? links)
        => links is null ? "" : string.Join('\n', links.Select(Print));
}
