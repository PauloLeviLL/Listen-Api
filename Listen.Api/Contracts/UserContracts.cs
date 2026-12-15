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
