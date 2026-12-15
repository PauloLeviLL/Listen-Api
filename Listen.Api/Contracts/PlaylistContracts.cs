using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Contracts;

public sealed record CreatePlaylistRequest(string Name, string? Description, bool IsPublic = false);

public sealed record UpdatePlaylistRequest(string Name, string? Description, bool? IsPublic = null);

public sealed record ReorderPlaylistTracksRequest(IReadOnlyList<TrackKeyDto> Tracks);

public sealed record TrackKeyDto(string Provider, string ExternalId);

public sealed record PlaylistSummaryResponse(
    Guid Id,
    string Name,
    string? Description,
    int TrackCount,
    string? CoverUrl,
    DateTime UpdatedAtUtc
);

public sealed record PlaylistDetailResponse(
    Guid Id,
    string Name,
    string? Description,
    DateTime UpdatedAtUtc,
    IReadOnlyList<YouTubeCatalogTrack> Tracks
);
