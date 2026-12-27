namespace TrueFrame.Services;

public static class CommandSearch
{
    /// <summary>Fuzzy match: the query's characters in order. Higher is better; null means no match.</summary>
    public static int? Score(string text, string query)
    {
        int score = 0, position = 0, previous = -2;
        foreach (char wanted in query)
        {
            if (char.IsWhiteSpace(wanted)) continue;
            while (position < text.Length && char.ToUpperInvariant(text[position]) != char.ToUpperInvariant(wanted))
                position++;
            if (position == text.Length) return null;
            score += 1;
            if (position == previous + 1) score += 3;
            if (position == 0 || !char.IsLetterOrDigit(text[position - 1])) score += 5;
            previous = position++;
        }
        var trimmed = query.Trim();
        if (trimmed.Length > 0 && text.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) score += 20;
        return score;
    }
}
