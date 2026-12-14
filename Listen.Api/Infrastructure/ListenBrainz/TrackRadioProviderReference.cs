using System.Text.RegularExpressions;
using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Infrastructure.ListenBrainz;

/// <summary>Checks only the provider reference syntax; it makes no availability or embed-permission claim.</summary>
public static partial class TrackRadioProviderReference
{
    public static bool HasValidShape(YouTubeCatalogTrack track)
    {
        if (string.Equals(track.Provider, "youtube", StringComparison.OrdinalIgnoreCase))
            return YouTubeVideoIdRegex().IsMatch(track.ExternalId ?? string.Empty);

        if (!Uri.TryCreate(track.StreamUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;

        return !uri.AbsolutePath.Contains("/api/catalog/stream/", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeVideoIdRegex();
}
