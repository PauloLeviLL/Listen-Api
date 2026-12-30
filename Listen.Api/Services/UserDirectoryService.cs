using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Services;

public sealed class UserDirectoryService(ListenDbContext db)
{
    public const int MinimumQueryLength = 2;
    public const int DefaultLimit = 20;
    public const int MaximumLimit = 50;

    public async Task<UserSearchResponse?> SearchAsync(
        string? query,
        int offset,
        int limit,
        CancellationToken ct)
    {
        var normalizedQuery = query?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalizedQuery.Length < MinimumQueryLength || offset < 0 || limit < 1)
            return null;

        limit = Math.Min(limit, MaximumLimit);
        var pageQuery = db.Users
            .AsNoTracking()
            .Where(user => user.Username.StartsWith(normalizedQuery) ||
                           user.Name.ToLower().StartsWith(normalizedQuery))
            .OrderBy(user => user.Username)
            .ThenBy(user => user.Id)
            .Skip(offset)
            .Take(limit);

        var matches = await BuildSearchUsersWithCountsQuery(db, pageQuery)
            .ToListAsync(ct);

        return new UserSearchResponse(matches, offset, limit);
    }

    internal static IQueryable<PublicUserResponse> BuildSearchUsersWithCountsQuery(
        ListenDbContext db,
        IQueryable<User> pageQuery) =>
        pageQuery
            .Select(user => new PublicUserResponse(
                user.Username,
                user.Name,
                user.AvatarUrl,
                db.UserFollows.Count(follow => follow.FollowedUserId == user.Id),
                db.UserFollows.Count(follow => follow.FollowerUserId == user.Id)));

    public async Task<PublicUserResponse?> GetByUsernameAsync(
        string username,
        CancellationToken ct)
    {
        var normalizedUsername = UsernameRules.Normalize(username);
        return await db.Users
            .AsNoTracking()
            .Where(user => user.Username == normalizedUsername)
            .Select(user => new PublicUserResponse(
                user.Username,
                user.Name,
                user.AvatarUrl,
                db.UserFollows.Count(follow => follow.FollowedUserId == user.Id),
                db.UserFollows.Count(follow => follow.FollowerUserId == user.Id)))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<PublicUserResponse?> GetByIdAsync(
        Guid userId,
        CancellationToken ct)
    {
        return await db.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new PublicUserResponse(
                user.Username,
                user.Name,
                user.AvatarUrl,
                db.UserFollows.Count(follow => follow.FollowedUserId == user.Id),
                db.UserFollows.Count(follow => follow.FollowerUserId == user.Id)))
            .FirstOrDefaultAsync(ct);
    }
}
