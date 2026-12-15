namespace Neoplex.Core.Model;

/// <summary>
/// Fuzzy matching for the server picker, as mini.pick does it: every
/// character of the query appears in the text, in order, ignoring case.
/// Spaces in the query split it into words that must each match.
/// </summary>
public static class Fuzzy
{
    /// <summary>
    /// How well <paramref name="text"/> matches <paramref name="query"/>:
    /// null for no match, else lower is better. A run of adjacent characters
    /// and a match near the start score better.
    /// </summary>
    public static int? Score(string query, string text)
    {
        int total = 0;
        foreach (var word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Word(word, text) is not int score) return null;
            total += score;
        }
        return total;
    }

    private static int? Word(string word, string text)
    {
        // Best of every start position for the first character: the narrowest span wins.
        int? best = null;
        for (int start = 0; start < text.Length; start++)
        {
            if (char.ToLowerInvariant(text[start]) != char.ToLowerInvariant(word[0])) continue;
            int i = start, j = 0;
            while (i < text.Length && j < word.Length)
            {
                if (char.ToLowerInvariant(text[i]) == char.ToLowerInvariant(word[j])) j++;
                i++;
            }
            if (j < word.Length) break;
            // The span the match covers, then how far in it starts.
            int score = (i - start - word.Length) * 100 + start;
            if (best is null || score < best) best = score;
        }
        return best;
    }

    /// <summary>
    /// The items that match, best first; ties keep their order. An empty
    /// query keeps every item in its order.
    /// </summary>
    public static List<T> Filter<T>(string query, IEnumerable<T> items, Func<T, string> text)
    {
        if (string.IsNullOrWhiteSpace(query)) return [.. items];
        return [.. items
            .Select((item, index) => (item, index, score: Score(query, text(item))))
            .Where(x => x.score is not null)
            .OrderBy(x => x.score).ThenBy(x => x.index)
            .Select(x => x.item)];
    }
}
