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

public sealed record RecommendationsResponse(
    IReadOnlyList<RecommendationShelfResponse> Shelves
);

public sealed record PlaybackSessionDto(
    YouTubeCatalogTrack? CurrentTrack,
    double PositionSeconds,
    bool Shuffle,
    string RepeatMode,
    IReadOnlyList<YouTubeCatalogTrack> Queue
);