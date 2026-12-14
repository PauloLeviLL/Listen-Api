using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Services;

public interface IYouTubeProvider
{
    Task<YouTubeCatalogTrack?> GetTrackByIdAsync(
        string videoId,
        string baseUrl,
        CancellationToken ct = default);

    Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
        string query,
        string baseUrl,
        int limit = 25,
        bool officialOnly = true,
        CancellationToken ct = default);

    Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(
        string artistName,
        string baseUrl,
        CancellationToken ct = default);
}
