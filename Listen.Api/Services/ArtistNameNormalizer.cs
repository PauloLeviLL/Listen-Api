using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Listen.Api.Services;

internal static partial class ArtistNameNormalizer
{
    internal const int MinimumFuzzyLength = 5;
    private const double MinimumLongNameSimilarity = 0.85d;

    internal static string NormalizeKey(string? value)
    {
        var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append(character);
        }

        return NonAlphanumericRegex().Replace(builder.ToString().ToLowerInvariant(), " ").Trim();
    }

    internal static string NormalizeWhitespace(string? value) =>
        WhitespaceRegex().Replace((value ?? string.Empty).Trim(), " ");

    internal static bool IsFuzzyMatch(string normalizedArtist, string normalizedQuery)
    {
        if (normalizedArtist.Length < MinimumFuzzyLength
            || normalizedQuery.Length < MinimumFuzzyLength)
            return false;

        if (normalizedArtist[0] != normalizedQuery[0])
            return false;

        if (!PassesLengthCriteria(normalizedArtist, normalizedQuery))
            return false;

        var artistTokens = normalizedArtist.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var queryTokens = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (artistTokens.Length == 1 && queryTokens.Length == 1)
            return true;

        if (artistTokens.Length != queryTokens.Length)
            return false;

        var fuzzyTokenFound = false;
        for (var index = 0; index < artistTokens.Length; index++)
        {
            var artistToken = artistTokens[index];
            var queryToken = queryTokens[index];
            if (string.Equals(artistToken, queryToken, StringComparison.Ordinal))
                continue;

            if (artistToken.Length < MinimumFuzzyLength
                || queryToken.Length < MinimumFuzzyLength
                || artistToken[0] != queryToken[0]
                || !PassesLengthCriteria(artistToken, queryToken))
                return false;

            fuzzyTokenFound = true;
        }

        return fuzzyTokenFound;
    }

    internal static int ComputeEditDistance(string left, string right)
    {
        var distances = new int[left.Length + 1, right.Length + 1];
        for (var i = 0; i <= left.Length; i++)
            distances[i, 0] = i;
        for (var j = 0; j <= right.Length; j++)
            distances[0, j] = j;

        for (var i = 1; i <= left.Length; i++)
        {
            for (var j = 1; j <= right.Length; j++)
            {
                var substitutionCost = left[i - 1] == right[j - 1] ? 0 : 1;
                var distance = Math.Min(
                    Math.Min(distances[i - 1, j] + 1, distances[i, j - 1] + 1),
                    distances[i - 1, j - 1] + substitutionCost);

                if (i > 1 && j > 1
                    && left[i - 1] == right[j - 2]
                    && left[i - 2] == right[j - 1])
                {
                    distance = Math.Min(distance, distances[i - 2, j - 2] + 1);
                }

                distances[i, j] = distance;
            }
        }

        return distances[left.Length, right.Length];
    }

    private static bool PassesLengthCriteria(string normalizedArtist, string normalizedQuery)
    {
        var maxLength = Math.Max(normalizedArtist.Length, normalizedQuery.Length);
        var distance = ComputeEditDistance(normalizedArtist, normalizedQuery);
        if (maxLength <= 8)
            return distance <= 1;

        if (distance > 2)
            return false;

        var similarity = 1d - distance / (double)maxLength;
        return similarity >= MinimumLongNameSimilarity;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonAlphanumericRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
