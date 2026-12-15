using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Listen.Api.Services;

public sealed class UserFollowService(ListenDbContext db)
{
    public const int DefaultLimit = 20;
    public const int MaximumLimit = 50;

    public async Task<FollowedTrackLikersResponse> GetFollowedTrackLikersAsync(
        Guid followerUserId,
        string provider,
        string externalId,
        CancellationToken ct)
    {
        var likers = db.TrackReferences
            .Where(track => track.Provider == provider && track.ExternalId == externalId)
            .Where(track => db.UserFollows.Any(follow =>
                follow.FollowerUserId == followerUserId && follow.FollowedUserId == track.UserId));

        var totalCount = await likers.CountAsync(ct);
        var users = await likers
            .OrderBy(track => track.User.Username)
            .ThenBy(track => track.UserId)
            .Take(3)
            .Select(track => new FollowedTrackLikerResponse(
                track.User.Username,
                track.User.Name,
                track.User.AvatarUrl))
            .ToListAsync(ct);

        return new FollowedTrackLikersResponse(users, totalCount);
    }

    public async Task<UserFollowResult> FollowAsync(
        Guid followerUserId,
        string username,
        CancellationToken ct)
    {
        var followedUserId = await FindUserIdAsync(username, ct);
        if (followedUserId is null)
            return UserFollowResult.TargetNotFound;
        if (followedUserId == followerUserId)
            return UserFollowResult.CannotFollowSelf;

        var exists = await db.UserFollows.AnyAsync(
            follow => follow.FollowerUserId == followerUserId && follow.FollowedUserId == followedUserId,
            ct);
        if (exists)
            return UserFollowResult.AlreadyInRequestedState;

        var follow = new UserFollow
        {
            FollowerUserId = followerUserId,
            FollowedUserId = followedUserId.Value,
            CreatedAtUtc = DateTime.UtcNow
        };
        db.UserFollows.Add(follow);

        try
        {
            await db.SaveChangesAsync(ct);
            return UserFollowResult.Updated;
        }
        catch (DbUpdateException exception) when (IsDuplicateFollow(exception))
        {
            db.Entry(follow).State = EntityState.Detached;
            return UserFollowResult.AlreadyInRequestedState;
        }
    }

    public async Task<UserFollowResult> UnfollowAsync(
        Guid followerUserId,
        string username,
        CancellationToken ct)
    {
        var followedUserId = await FindUserIdAsync(username, ct);
        if (followedUserId is null)
            return UserFollowResult.TargetNotFound;
        if (followedUserId == followerUserId)
            return UserFollowResult.CannotFollowSelf;

        var follow = await db.UserFollows.FirstOrDefaultAsync(
            item => item.FollowerUserId == followerUserId && item.FollowedUserId == followedUserId,
            ct);
        if (follow is null)
            return UserFollowResult.AlreadyInRequestedState;

        db.UserFollows.Remove(follow);
        await db.SaveChangesAsync(ct);
        return UserFollowResult.Updated;
    }

    public async Task<bool?> IsFollowingAsync(
        Guid followerUserId,
        string username,
        CancellationToken ct)
    {
        var followedUserId = await FindUserIdAsync(username, ct);
        if (followedUserId is null)
            return null;

        return await db.UserFollows.AnyAsync(
            follow => follow.FollowerUserId == followerUserId && follow.FollowedUserId == followedUserId,
            ct);
    }

    public Task<UserListResponse?> GetFollowersAsync(
        string username,
        int offset,
        int limit,
        CancellationToken ct) => GetRelatedUsersAsync(username, offset, limit, following: false, ct);

    public Task<UserListResponse?> GetFollowingAsync(
        string username,
        int offset,
        int limit,
        CancellationToken ct) => GetRelatedUsersAsync(username, offset, limit, following: true, ct);

    private async Task<UserListResponse?> GetRelatedUsersAsync(
        string username,
        int offset,
        int limit,
        bool following,
        CancellationToken ct)
    {
        if (offset < 0 || limit < 1)
            return null;

        limit = Math.Min(limit, MaximumLimit);
        var userId = await FindUserIdAsync(username, ct);
        if (userId is null)
            return null;

        var relationships = following
            ? db.UserFollows.Where(follow => follow.FollowerUserId == userId)
            : db.UserFollows.Where(follow => follow.FollowedUserId == userId);

        var totalCount = await relationships.CountAsync(ct);
        var users = following
            ? await relationships
                .OrderBy(follow => follow.Followed.Username)
                .ThenBy(follow => follow.FollowedUserId)
                .Skip(offset)
                .Take(limit)
                .Select(follow => new PublicUserResponse(
                    follow.Followed.Username,
                    follow.Followed.Name,
                    follow.Followed.AvatarUrl,
                    db.UserFollows.Count(item => item.FollowedUserId == follow.FollowedUserId),
                    db.UserFollows.Count(item => item.FollowerUserId == follow.FollowedUserId)))
                .ToListAsync(ct)
            : await relationships
                .OrderBy(follow => follow.Follower.Username)
                .ThenBy(follow => follow.FollowerUserId)
                .Skip(offset)
                .Take(limit)
                .Select(follow => new PublicUserResponse(
                    follow.Follower.Username,
                    follow.Follower.Name,
                    follow.Follower.AvatarUrl,
                    db.UserFollows.Count(item => item.FollowedUserId == follow.FollowerUserId),
                    db.UserFollows.Count(item => item.FollowerUserId == follow.FollowerUserId)))
                .ToListAsync(ct);

        return new UserListResponse(users, offset, limit, totalCount);
    }

    private async Task<Guid?> FindUserIdAsync(string username, CancellationToken ct)
    {
        var normalizedUsername = UsernameRules.Normalize(username);
        return await db.Users
            .Where(user => user.Username == normalizedUsername)
            .Select(user => (Guid?)user.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static bool IsDuplicateFollow(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "PK_UserFollows"
        };
}

public enum UserFollowResult
{
    Updated,
    AlreadyInRequestedState,
    TargetNotFound,
    CannotFollowSelf
}
