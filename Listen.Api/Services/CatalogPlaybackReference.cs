using System.Text.RegularExpressions;
using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Services;

/// <summary>
/// Centralizes syntactic eligibility and proxy URL construction for catalog playback references.
/// Syntactic eligibility only indicates that an identifier conforms to the YouTube reference format;
/// actual playback availability remains determined at resolution/stream time.
/// </summary>
public static partial class CatalogPlaybackReference
{
    public const string YouTubeProviderName = "youtube";
    internal const string YouTubeVideoIdPattern = "^[A-Za-z0-9_-]{11}$";

    public static string NormalizeProvider(string? provider) =>
        string.IsNullOrWhiteSpace(provider)
            ? string.Empty
            : provider.Trim().ToLowerInvariant();

    public static string NormalizeExternalId(string? externalId) =>
        string.IsNullOrWhiteSpace(externalId)
            ? string.Empty
            : externalId.Trim();

    public static bool HasPlayableYouTubeReference(YouTubeCatalogTrack? track) =>
        track is not null && HasPlayableYouTubeReference(track.Provider, track.ExternalId);

    public static bool HasPlayableYouTubeReference(string? provider, string? externalId)
    {
        if (!string.Equals(NormalizeProvider(provider), YouTubeProviderName, StringComparison.Ordinal))
            return false;

        var cleanId = NormalizeExternalId(externalId);
        return cleanId.Length == 11 && YouTubeVideoIdRegex().IsMatch(cleanId);
    }

    public static string BuildCatalogStreamUrl(string? baseUrl, string? provider, string? externalId)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !HasPlayableYouTubeReference(provider, externalId))
            return string.Empty;

        var cleanBaseUrl = baseUrl.Trim().TrimEnd('/');
        if (cleanBaseUrl.Length == 0)
            return string.Empty;

        var cleanId = NormalizeExternalId(externalId);
        return $"{cleanBaseUrl}/api/catalog/stream/{cleanId}";
    }

    [GeneratedRegex(YouTubeVideoIdPattern, RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeVideoIdRegex();
}
