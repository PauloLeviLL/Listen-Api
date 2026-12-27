using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Contracts;

public sealed record RecordListeningEventRequest(
    YouTubeCatalogTrack Track,
    int ListenedSeconds,
    int TotalSeconds,
    bool Completed,
    bool SkippedEarly
);

public sealed record RecommendationShelfResponse(
    string Id,
    string Title,
    string Subtitle,
    IReadOnlyList<YouTubeCatalogTrack> Tracks
);

public sealed record RecommendedAlbumResponse(
    string Id,
    string Title,
    string Artist,
    string ArtworkUrl,
    int TrackCount,
    IReadOnlyList<YouTubeCatalogTrack> Tracks,
    string? SourceProvider = null,
    string? SourceAlbumId = null,
    bool TracksLoaded = true
);

public sealed record AlbumTracklistResponse(
    string Status,
    int ExpectedTracks,
    IReadOnlyList<YouTubeCatalogTrack> Tracks
);

public sealed record RecommendationsResponse(
    IReadOnlyList<RecommendationShelfResponse> Shelves,
    IReadOnlyList<RecommendedAlbumResponse> Albums
)
{
    public IReadOnlyList<ArtistCardDto> Artists { get; init; } = [];
};

public sealed record PlaybackSessionDto(
    YouTubeCatalogTrack? CurrentTrack,
    double PositionSeconds,
    bool Shuffle,
    string RepeatMode,
    IReadOnlyList<YouTubeCatalogTrack> Queue
);
