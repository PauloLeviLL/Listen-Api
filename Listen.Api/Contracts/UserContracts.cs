namespace Listen.Api.Contracts;

public sealed record PublicUserResponse(
    string Username,
    string DisplayName,
    string? AvatarUrl,
    int FollowersCount,
    int FollowingCount);

public sealed record UserSearchResponse(
    IReadOnlyList<PublicUserResponse> Users,
    int Offset,
    int Limit);

public sealed record UserListResponse(
    IReadOnlyList<PublicUserResponse> Users,
    int Offset,
    int Limit,
    int TotalCount);

public sealed record FollowedTrackLikerResponse(
    string Username,
    string DisplayName,
    string? AvatarUrl);

public sealed record FollowedTrackLikersResponse(
    IReadOnlyList<FollowedTrackLikerResponse> Users,
    int TotalCount);

public sealed record UserFollowStatusResponse(bool IsFollowing);

public sealed record PublicProfilePage<T>(
    IReadOnlyList<T> Items,
    int Offset,
    int Limit,
    int TotalCount);

public sealed record PublicProfileTrackResponse(
    string Provider,
    string ExternalId,
    string Title,
    string Artist,
    string Album,
    int DurationSeconds,
    string? ArtworkUrl);

public sealed record PublicProfilePlaylistResponse(
    Guid Id,
    string Name,
    string? Description,
    int TrackCount,
    string? CoverUrl,
    DateTime UpdatedAtUtc,
    string? CustomCoverUrl = null);
