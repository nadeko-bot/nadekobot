using System.Globalization;
using System.Text.RegularExpressions;

namespace NadekoBot.Common.Fluxer;

/// <summary>
/// Fluxer ids have the format and the epoch of Discord ids, so the bot sees each one with a prefix bit.
/// Discord ids reach that bit in 2049.
/// </summary>
public sealed partial class FluxerIdMap(string webHost, AccountLinks links)
{
    public const ulong PREFIX = 1UL << 62;

    private const long EPOCH_MS = 1420070400000;

    // A typed number is an id only when its date is possible for Fluxer.
    private static readonly ulong _firstTypedId = FromTime(new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public static bool IsFluxer(ulong id)
        => id >= PREFIX;

    public static ulong WithoutPrefix(ulong id)
        => IsFluxer(id) ? id - PREFIX : id;

    public static ulong WithPrefix(ulong id)
        => id == 0 || IsFluxer(id) ? id : id + PREFIX;

    public ulong ToBot(ulong id)
        => links.ToBot(WithPrefix(id));

    public ulong ToFluxer(ulong id)
        => WithoutPrefix(links.ToFluxer(id));

    public string TextToBot(string text)
    {
        if (!MayHoldId(text))
            return text;

        var lastTypedId = FromTime(DateTimeOffset.UtcNow.AddDays(1));
        return LinkOrIdRegex().Replace(text,
            m =>
            {
                if (!m.Groups["link"].Success)
                    return Typed(m.Value, lastTypedId);

                // The numbers in a link to another site are not Fluxer ids.
                return IsWebApp(m.Value)
                    ? IdRegex().Replace(m.Value, x => Typed(x.Value, lastTypedId))
                    : HideLinked(m.Value);
            });
    }

    /// <summary>
    /// For a text in which the numbers are not Fluxer ids. A linked Discord id in it would leave the bot as the Fluxer id,
    /// and show the account behind it.
    /// </summary>
    public string HideLinked(string text)
        => !MayHoldId(text) || string.Equals(TextToFluxer(text), text, StringComparison.Ordinal)
            ? text
            : IdRegex().Replace(text,
                m => ulong.TryParse(m.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && links.IsLinkedDiscordId(id)
                    ? ToBot(id).ToString(CultureInfo.InvariantCulture)
                    : m.Value);

    public string TextToFluxer(string text)
    {
        if (!MayHoldId(text))
            return text;

        // What still is a file on Discord after this has the ids of Discord.
        return DiscordFileOrIdRegex().Replace(FluxerLinks.ToFluxer(text),
            m => !m.Groups["file"].Success && ulong.TryParse(m.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? ToFluxer(id).ToString(CultureInfo.InvariantCulture)
                : m.Value);
    }

    // The public server has two domains, and members still post links with the old one.
    private bool IsWebApp(string url)
        => url.Contains(webHost, StringComparison.OrdinalIgnoreCase)
           || (webHost == "fluxer.com" && url.Contains("fluxer.app/", StringComparison.OrdinalIgnoreCase));

    private string Typed(string digits, ulong lastTypedId)
        => ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
           // The Discord id of a linked member means nobody here. The answer must not show the Fluxer account behind it.
           && (links.IsLinkedDiscordId(id) || (id >= _firstTypedId && id <= lastTypedId))
            ? ToBot(id).ToString(CultureInfo.InvariantCulture)
            : digits;

    private static ulong FromTime(DateTimeOffset time)
        => (ulong)(time.ToUnixTimeMilliseconds() - EPOCH_MS) << 22;

    private static bool MayHoldId(string text)
        => text.Length >= 17 && text.AsSpan().ContainsAnyInRange('0', '9');

    [GeneratedRegex(@"(?<![0-9])[0-9]{17,19}(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"(?<file>https://(?:cdn|media)\.discordapp\.(?:com|net)/[A-Za-z0-9_.\-/?=&%]+)|(?<![0-9])[0-9]{17,19}(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex DiscordFileOrIdRegex();

    [GeneratedRegex(@"(?<link>https?://[^\s<>]+)|(?<![0-9])[0-9]{17,19}(?![0-9])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LinkOrIdRegex();
}
