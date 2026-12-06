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
}
