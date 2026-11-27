using System.Buffers;
using System.Text;

namespace NadekoBot.Modules.Permissions.Services;

public enum FilterWordResult
{
    Added,
    Removed,
    TooLong,
    InvalidWildcard,
    WildcardLimit,
}

public enum FilterWordKind
{
    Exact,
    Prefix,
    Suffix,
    Contains,
}

/// <summary>
/// An immutable snapshot of the filtered words of one server, built once for each change of the list.
/// </summary>
public sealed class FilteredWords
{
    public const int MAX_WORD_LENGTH = 64;
    public const int MIN_WILDCARD_LENGTH = 3;
    public const int MAX_WILDCARDS = 50;

    // Every Unicode White_Space character, so a word at the start of a new line is a word too.
    private const string WHITESPACE =
        " \t\n\v\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000";

    // The default ignorable characters of the Basic Multilingual Plane and the C0 and C1 controls, which ICU ignores too.
    private static readonly SearchValues<char> _ignorable = SearchValues.Create(BuildIgnorableInternal());

    private static readonly SearchValues<char> _whitespace = SearchValues.Create(WHITESPACE);

    // the high surrogates of the default ignorable characters outside the Basic Multilingual Plane
    private static readonly SearchValues<char> _ignorableLeads =
        SearchValues.Create("\uD82F\uD834\uDB40\uDB41\uDB42\uDB43");

    public static FilteredWords Empty { get; } = new([]);

    private readonly HashSet<string> _exact;
    private readonly string[] _prefixes;
    private readonly string[] _suffixes;
    private readonly string[] _contains;

    public IReadOnlyList<string> All { get; }

    public int WildcardCount
        => _prefixes.Length + _suffixes.Length + _contains.Length;

    public bool IsEmpty
        => All.Count == 0;

    public FilteredWords(IEnumerable<string> words)
    {
        _exact = new(StringComparer.InvariantCultureIgnoreCase);
        var prefixes = new List<string>();
        var suffixes = new List<string>();
        var contains = new List<string>();
        var all = new List<string>();

        foreach (var word in words)
        {
            all.Add(word);

            // A saved entry which is not a valid wildcard keeps its old meaning, the exact text.
            var kind = Classify(word, out var core);
            if (kind != FilterWordKind.Exact && !IsValidWildcard(core))
                kind = FilterWordKind.Exact;

            switch (kind)
            {
                case FilterWordKind.Prefix:
                    prefixes.Add(Fold(core));
                    break;
                case FilterWordKind.Suffix:
                    suffixes.Add(Fold(core));
                    break;
                case FilterWordKind.Contains:
                    contains.Add(Fold(core));
                    break;
                default:
                    // a word of only invisible characters can match nothing
                    var folded = Fold(word);
                    if (folded.Length > 0)
                        _exact.Add(folded);
                    break;
            }
        }

        all.Sort(StringComparer.InvariantCultureIgnoreCase);
        All = all;
        _prefixes = prefixes.ToArray();
        _suffixes = suffixes.ToArray();
        _contains = contains.ToArray();
    }

    public static FilterWordKind Classify(string word, out string core)
    {
        var start = word.StartsWith('*') ? 1 : 0;
        var end = word.Length > start && word.EndsWith('*') ? 1 : 0;
        core = word[start..(word.Length - end)];

        return (start, end) switch
        {
            (0, 0) => FilterWordKind.Exact,
            (0, _) => FilterWordKind.Prefix,
            (_, 0) => FilterWordKind.Suffix,
            _ => FilterWordKind.Contains,
        };
    }

    public static bool IsValidWildcard(string core)
        => !core.Contains('*')
           && core.AsSpan().IndexOfAny(_whitespace) < 0
           && Fold(core).Length >= MIN_WILDCARD_LENGTH;

    public bool Matches(string content)
    {
        if (string.IsNullOrEmpty(content))
            return false;

        // An ICU comparison is more than 100 times slower than an ordinal one on text which is not ASCII,
        // so the wildcards compare the folded text ordinally.
        var text = Fold(content).AsSpan();

        foreach (var core in _contains)
        {
            if (text.IndexOf(core, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        // A word can start or end with a pattern only if the text contains it, and one search of the
        // whole text is much cheaper than a check of each word.
        var prefixes = FindInText(text, _prefixes);
        var suffixes = FindInText(text, _suffixes);
        if (_exact.Count == 0 && prefixes.Count == 0 && suffixes.Count == 0)
            return false;

        var exact = _exact.GetAlternateLookup<ReadOnlySpan<char>>();
        var rest = text;
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOfAny(_whitespace);
            var word = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];
            if (word.IsEmpty)
                continue;

            if (_exact.Count > 0 && exact.Contains(word))
                return true;

            foreach (var prefix in prefixes)
            {
                if (word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            foreach (var suffix in suffixes)
            {
                if (word.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static List<string> FindInText(ReadOnlySpan<char> text, string[] cores)
    {
        List<string>? found = null;
        foreach (var core in cores)
        {
            if (text.IndexOf(core, StringComparison.OrdinalIgnoreCase) >= 0)
                (found ??= []).Add(core);
        }

        return found ?? _none;
    }

    private static readonly List<string> _none = [];

    // Drops the characters which the culture comparison ignores and composes accents (NFC),
    // so an ordinal comparison finds the same words.
    public static string Fold(string text)
    {
        var span = text.AsSpan();
        if (span.IndexOfAny(_ignorable) < 0
            && span.IndexOfAny(_ignorableLeads) < 0
            && text.IsNormalized())
            return text;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (_ignorable.Contains(c))
                continue;

            if (char.IsHighSurrogate(c) && i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]))
            {
                if (!IsIgnorable(char.ConvertToUtf32(c, span[i + 1])))
                    sb.Append(c).Append(span[i + 1]);

                i++;
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString().Normalize();
    }

    // the default ignorable characters outside the Basic Multilingual Plane, such as the plane 14 tag characters
    private static bool IsIgnorable(int codePoint)
        => codePoint is >= 0x1BCA0 and <= 0x1BCA3
            or >= 0x1D173 and <= 0x1D17A
            or >= 0xE0000 and <= 0xE0FFF;

    private static string BuildIgnorableInternal()
    {
        var sb = new StringBuilder();
        AddRange(0x0000, 0x0008);
        AddRange(0x000E, 0x001F);
        AddRange(0x007F, 0x0084);
        AddRange(0x0086, 0x009F);
        AddRange(0x00AD, 0x00AD);
        AddRange(0x034F, 0x034F);
        AddRange(0x061C, 0x061C);
        AddRange(0x115F, 0x1160);
        AddRange(0x17B4, 0x17B5);
        AddRange(0x180B, 0x180F);
        AddRange(0x200B, 0x200F);
        AddRange(0x202A, 0x202E);
        AddRange(0x2060, 0x206F);
        AddRange(0x3164, 0x3164);
        AddRange(0xFE00, 0xFE0F);
        AddRange(0xFEFF, 0xFEFF);
        AddRange(0xFFA0, 0xFFA0);
        return sb.ToString();

        void AddRange(int first, int last)
        {
            for (var c = first; c <= last; c++)
                sb.Append((char)c);
        }
    }
}

/// <summary>
/// The filtered words of one server. A server is on one shard, so the lock makes the limits exact.
/// </summary>
public sealed class FilteredWordSet
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _words = new(StringComparer.InvariantCultureIgnoreCase);
    private volatile FilteredWords _snapshot = FilteredWords.Empty;
    private bool _loaded;

    public FilteredWords Snapshot
        => _snapshot;

    // Keeps a change of the words and its database write in the same order as the commands.
    public SemaphoreSlim WriteLock { get; } = new(1, 1);

    public bool IsLoaded
    {
        get
        {
            lock (_lock)
                return _loaded;
        }
    }

    // Removes the word when the set has it, else checks the limits and adds it.
    public FilterWordResult Toggle(string word)
    {
        lock (_lock)
        {
            if (_words.Remove(word))
            {
                _snapshot = new(_words);
                return FilterWordResult.Removed;
            }

            if (word.Length > FilteredWords.MAX_WORD_LENGTH)
                return FilterWordResult.TooLong;

            if (FilteredWords.Classify(word, out var core) != FilterWordKind.Exact)
            {
                if (!FilteredWords.IsValidWildcard(core))
                    return FilterWordResult.InvalidWildcard;

                if (_snapshot.WildcardCount >= FilteredWords.MAX_WILDCARDS)
                    return FilterWordResult.WildcardLimit;
            }

            _words.Add(word);
            _snapshot = new(_words);
            return FilterWordResult.Added;
        }
    }

    // Undoes a toggle whose database write failed, without the limits.
    public void Revert(string word, FilterWordResult result)
    {
        lock (_lock)
        {
            var changed = result switch
            {
                FilterWordResult.Added => _words.Remove(word),
                FilterWordResult.Removed => _words.Add(word),
                _ => false,
            };

            if (changed)
                _snapshot = new(_words);
        }
    }

    // Only the first load counts, so an older read of the database cannot undo a newer toggle.
    public void Load(IEnumerable<string?> words)
    {
        lock (_lock)
        {
            if (_loaded)
                return;

            _loaded = true;
            foreach (var w in words)
            {
                if (!string.IsNullOrWhiteSpace(w))
                    _words.Add(w);
            }

            _snapshot = new(_words);
        }
    }
}
