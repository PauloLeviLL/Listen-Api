using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Contracts;

public sealed record ArtistCardDto(
    string Id,
    string Name,
    string Subtitle,
    string AvatarUrl
);

public sealed record CatalogSearchOverviewResponse(
    string Query,
    IReadOnlyList<ArtistCardDto> Artists,
    IReadOnlyList<RecommendedAlbumResponse> Albums,
    IReadOnlyList<YouTubeCatalogTrack> Tracks
);

public sealed record ArtistProfileResponse(
    string Name,
    string Subtitle,
    string BannerUrl,
    string AvatarUrl,
    IReadOnlyList<YouTubeCatalogTrack> TopTracks,
    IReadOnlyList<RecommendedAlbumResponse> Albums,
    IReadOnlyList<YouTubeCatalogTrack> Singles,
    IReadOnlyList<YouTubeCatalogTrack> LibraryTracks,
    IReadOnlyList<ArtistCardDto> RelatedArtists
);