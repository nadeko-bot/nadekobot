using System.Runtime.InteropServices;
using System.Text;

namespace NadekoBot.Modules.Utility.AiAgent;

public sealed record KeywordFields(string[] Names, string Description, string Module = "", string Params = "", string Usage = "");

// Finds entries by words (BM25) and by groups of three letters, which also match misspelled and related words.
// The weights come from a measurement with 430 requests. Measure again before you change one.
public sealed class KeywordIndex<TEntry>
{
    private const float GRAM_WEIGHT = 0.6f;
    private const float NAME_BOOST = 0.15f;

    // A short name such as "at", "la" or "se" is a common word in some language.
    private const int MIN_NAME_WORD_LENGTH = 3;

    // A word which more entries hold tells them apart no better than "the", in any language.
    private const int MAX_WORD_SHARE = 5;

    // A request is a sentence; a longer text adds no better match.
    private const int MAX_QUERY_CHARS = 1_000;

    private readonly TEntry[] _entries;
    private readonly string[][][] _nameWords;
    private readonly HashSet<string> _tellingWords;
    private readonly Postings _words;
    private readonly Postings _grams;

    public KeywordIndex(TEntry[] entries, Func<TEntry, KeywordFields> selector)
    {
        _entries = entries;
        var fields = Array.ConvertAll(entries, x => selector(x));
        var names = Array.ConvertAll(fields, static x => string.Join(' ', x.Names));

        _words = new(entries.Length);
        _words.AddField(Array.ConvertAll(names, SearchText.Stems), 3);
        _words.AddField(Array.ConvertAll(fields, static x => SearchText.Stems(x.Description)), 1);
        _words.AddField(Array.ConvertAll(fields, static x => SearchText.Stems(x.Module)), 0.5f);
        _words.AddField(Array.ConvertAll(fields, static x => SearchText.Stems(x.Params)), 0.3f);
        _words.AddField(Array.ConvertAll(fields, static x => SearchText.Stems(x.Usage)), 0.3f);

        _grams = new(entries.Length);
        _grams.AddField(Array.ConvertAll(names, SearchText.Grams), 3);
        _grams.AddField(Array.ConvertAll(fields, static x => SearchText.Grams(x.Description)), 1);

        _nameWords = Array.ConvertAll(
            fields,
            static x => Array.ConvertAll(x.Names, static n => n.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)));

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Length; i++)
        {
            foreach (var word in SearchText.Stems(names[i] + " " + fields[i].Description).Distinct())
                CollectionsMarshal.GetValueRefOrAddDefault(counts, word, out _)++;
        }

        var max = Math.Max(1, entries.Length / MAX_WORD_SHARE);
        _tellingWords = counts.Where(x => x.Value <= max).Select(static x => x.Key).ToHashSet(StringComparer.Ordinal);
    }

    public TEntry[] Search(string query, int count)
    {
        if (_entries.Length == 0)
            return [];

        query = CutInternal(query);
        var scores = new float[_entries.Length];
        _words.Score(SearchText.Stems(query), scores, 1);
        _grams.Score(SearchText.Grams(query), scores, GRAM_WEIGHT);

        var best = Math.Max(scores.Max(), 1e-9f);
        var present = SearchText.Words(query).Where(static x => x.Length >= MIN_NAME_WORD_LENGTH).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < scores.Length; i++)
        {
            scores[i] /= best;
            if (HasNameInternal(_nameWords[i], present))
                scores[i] += NAME_BOOST;
        }

        return Enumerable.Range(0, scores.Length)
                         .Where(i => scores[i] > 0)
                         .OrderByDescending(i => scores[i])
                         .Take(count)
                         .Select(i => _entries[i])
                         .ToArray();
    }

    // "todo list" counts only when the request holds both words and one of them is rare.
    private bool HasNameInternal(string[][] names, HashSet<string> present)
    {
        foreach (var words in names)
        {
            var tells = false;
            var all = true;
            foreach (var word in words)
            {
                if (word.Length < MIN_NAME_WORD_LENGTH || !present.Contains(word))
                {
                    all = false;
                    break;
                }

                tells |= _tellingWords.Contains(SearchText.Stem(word));
            }

            if (all && tells)
                return true;
        }

        return false;
    }

    // Half of a surrogate pair is not valid text, and Normalize throws on it.
    private static string CutInternal(string query)
    {
        if (query.Length <= MAX_QUERY_CHARS)
            return query;

        return query[..(char.IsHighSurrogate(query[MAX_QUERY_CHARS - 1]) ? MAX_QUERY_CHARS - 1 : MAX_QUERY_CHARS)];
    }

    // BM25 over fields with different weights (BM25F).
    private sealed class Postings(int entryCount)
    {
        private const float K1 = 1.2f;
        private const float B = 0.6f;

        private readonly Dictionary<string, List<(int Entry, float Weight)>> _byTerm = new(StringComparer.Ordinal);

        public void AddField(List<string>[] terms, float weight)
        {
            var total = terms.Sum(static x => x.Count);
            if (total == 0)
                return;

            var average = (double)total / terms.Length;
            for (var i = 0; i < terms.Length; i++)
            {
                var share = (float)(weight / (1 - B + B * terms[i].Count / average));
                foreach (var term in terms[i])
                {
                    ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(_byTerm, term, out _);
                    list ??= [];
                    AddInternal(list, i, share);
                }
            }
        }

        // The entries of one field come in order, but a later field starts again at the first entry.
        private static void AddInternal(List<(int Entry, float Weight)> list, int entry, float weight)
        {
            var items = CollectionsMarshal.AsSpan(list);
            var low = 0;
            var high = items.Length;
            while (low < high)
            {
                var mid = (low + high) / 2;
                if (items[mid].Entry < entry)
                    low = mid + 1;
                else
                    high = mid;
            }

            if (low < items.Length && items[low].Entry == entry)
                items[low].Weight += weight;
            else
                list.Insert(low, (entry, weight));
        }

        public void Score(List<string> query, float[] scores, float weight)
        {
            foreach (var term in query.Distinct())
            {
                if (!_byTerm.TryGetValue(term, out var list))
                    continue;

                var rarity = MathF.Log(1 + (entryCount - list.Count + 0.5f) / (list.Count + 0.5f));
                foreach (var (entry, found) in list)
                    scores[entry] += weight * rarity * found / (K1 + found);
            }
        }
    }
}

public static class SearchText
{
    // Chinese, Japanese and Korean text has no spaces between words, so each pair of signs is a word.
    private static bool IsCjkInternal(char c)
        => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7af';

    public static List<string> Words(string text)
    {
        text = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && char.IsLetterOrDigit(text[i]))
            {
                if (start < 0)
                    start = i;
                continue;
            }

            if (start < 0)
                continue;

            var word = text[start..i];
            start = -1;
            if (!word.Any(IsCjkInternal))
            {
                words.Add(word);
                continue;
            }

            for (var j = 0; j < Math.Max(1, word.Length - 1); j++)
                words.Add(word.Substring(j, Math.Min(2, word.Length - j)));
        }

        return words;
    }

    // "roles" and "role" are one word for the search.
    public static string Stem(string word)
        => word.Length > 3 && word[^1] == 's' ? word[..^1] : word;

    public static List<string> Stems(string text)
    {
        var words = Words(text);
        for (var i = 0; i < words.Count; i++)
            words[i] = Stem(words[i]);

        return words;
    }

    // "^ban$" gives "^ba", "ban" and "an$", so the start and the end of a word count too.
    public static List<string> Grams(string text)
    {
        var grams = new List<string>();
        foreach (var word in Words(text))
        {
            var marked = "^" + word + "$";
            for (var i = 0; i < marked.Length - 2; i++)
                grams.Add(marked.Substring(i, 3));
        }

        return grams;
    }
}
