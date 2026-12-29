using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;

namespace Listen.Api.Infrastructure.ListenBrainz;

/// <summary>Checks only the provider reference syntax; it makes no availability or embed-permission claim.</summary>
public static class TrackRadioProviderReference
{
    public static bool HasValidShape(YouTubeCatalogTrack track)
    {
        if (track is null)
            return false;

        if (string.Equals(CatalogPlaybackReference.NormalizeProvider(track.Provider), CatalogPlaybackReference.YouTubeProviderName, StringComparison.Ordinal))
            return CatalogPlaybackReference.HasPlayableYouTubeReference(track.Provider, track.ExternalId);

        if (!Uri.TryCreate(track.StreamUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;

        return !uri.AbsolutePath.Contains("/api/catalog/stream/", StringComparison.OrdinalIgnoreCase);
    }
}
