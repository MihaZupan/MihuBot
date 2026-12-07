using System.Globalization;
using System.Text.RegularExpressions;

#nullable enable

namespace MihuBot.ContractRegistry;

public static partial class TextNormalization
{
    public static string FoldDiacritics(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        if (Ascii.IsValid(input))
        {
            return input.ToLowerInvariant();
        }

        string decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);

        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public static string[] ExtractSearchTerms(string? query, int maxTerms = 16)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        string folded = FoldDiacritics(query);
        MatchCollection matches = WordRegex().Matches(folded);

        if (matches.Count == 0)
        {
            return [];
        }

        var terms = new List<string>(Math.Min(matches.Count, maxTerms));

        foreach (Match match in matches)
        {
            if (terms.Count >= maxTerms)
            {
                break;
            }

            if (match.Length > 0)
            {
                terms.Add(match.Value);
            }
        }

        return [.. terms];
    }

    // Prefix-matching very short terms ("a:*", "po:*") expands to huge parts of the GIN index, so only longer terms get a prefix match.
    public static string ToTsQueryTerm(string term) => term.Length >= 3 ? $"{term}:*" : term;

    /// <summary>Like <see cref="ToTsQueryTerm(string)"/>, but only matches words from the field with the given <see cref="SearchWeights"/> weight.</summary>
    public static string ToTsQueryTerm(string term, char weight) => term.Length >= 3 ? $"{term}:*{weight}" : $"{term}:{weight}";

    /// <summary>
    /// Whether every term of <paramref name="query"/> matches a word of <paramref name="text"/>, mirroring the <c>tsquery</c> built from
    /// <see cref="ToTsQueryTerm(string)"/>: longer terms match word prefixes, short ones whole words. A query without terms never matches.
    /// </summary>
    public static bool MatchesAllTerms(string? text, string? query)
    {
        string[] terms = ExtractSearchTerms(query);

        if (terms.Length == 0)
        {
            return false;
        }

        string[] words = ToSearchText(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return terms.All(term => words.Any(word => term.Length >= 3
            ? word.StartsWith(term, StringComparison.Ordinal)
            : string.Equals(word, term, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Folds diacritics and reduces the text to the same words <see cref="ExtractSearchTerms"/> produces, separated by spaces.
    /// PostgreSQL's parser would otherwise keep tokens such as "a.s.", "s.r.o." or "file-name.pdf" intact, which query terms never match.
    /// </summary>
    public static string ToSearchText(string? input) => NonWordRegex().Replace(FoldDiacritics(input), " ").Trim();

    public static string NormalizeIco(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string trimmed = value.Trim();

        return trimmed.Length <= 8 && !trimmed.AsSpan().ContainsAnyExceptInRange('0', '9')
            ? trimmed
            : string.Empty;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonWordRegex();
}
