using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Contracts;

public record CreatePlaylistRequest(string Name, string? Description);

public record UpdatePlaylistRequest(string Name, string? Description);

public record PlaylistSummaryResponse(
    Guid Id,
    string Name,
    string? Description,
    int TrackCount,
    string? CoverUrl,
    DateTime UpdatedAtUtc
);

public record PlaylistDetailResponse(
    Guid Id,
    string Name,
    string? Description,
    DateTime UpdatedAtUtc,
    IReadOnlyList<YouTubeCatalogTrack> Tracks
);