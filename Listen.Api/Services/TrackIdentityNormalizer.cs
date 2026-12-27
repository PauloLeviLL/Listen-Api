using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Listen.Api.Services;

/// <summary>
/// Normalização própria da identidade de faixas usada em CanonicalKey.
/// Mantida separada de ArtistNameNormalizer para que mudanças na busca de artistas
/// não alterem silenciosamente a identidade persistida de faixas.
/// </summary>
internal static partial class TrackIdentityNormalizer
{
    internal static string Normalize(string? value)
    {
        var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append(character);
        }

        return CurrentNonAlphanumericRegex().Replace(builder.ToString().ToLowerInvariant(), " ").Trim();
    }

    internal static string NormalizeLegacy(string? value)
    {
        var lowered = (value ?? string.Empty).ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(lowered.Length);
        foreach (var character in lowered)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append(character);
        }

        return LegacyNonAlphanumericRegex().Replace(builder.ToString(), " ").Trim();
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex CurrentNonAlphanumericRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex LegacyNonAlphanumericRegex();
}
