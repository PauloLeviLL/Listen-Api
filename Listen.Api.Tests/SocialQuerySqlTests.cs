using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class SocialQuerySqlTests
{
    private static ListenDbContext NewNpgsqlDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=test;Username=test;Password=test")
            .Options);

    [Fact]
    public void SearchUsersQuery_UsesCorrelatedScalarSubqueriesWithoutGroupBy()
    {
        using var db = NewNpgsqlDb();
        var pageQuery = db.Users
            .AsNoTracking()
            .Where(u => u.Username.StartsWith("an") || u.Name.ToLower().StartsWith("an"))
            .OrderBy(u => u.Username)
            .ThenBy(u => u.Id)
            .Skip(0)
            .Take(20);

        var sql = UserDirectoryService.BuildSearchUsersWithCountsQuery(db, pageQuery).ToQueryString();
        Console.WriteLine("=== SEARCH SQL ===\n" + sql);

        Assert.DoesNotContain("GROUP BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEFT JOIN", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("count(*)", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FollowedUserId", sql, StringComparison.Ordinal);
        Assert.Contains("FollowerUserId", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FollowersQuery_UsesCorrelatedScalarSubqueriesWithoutGroupBy()
    {
        using var db = NewNpgsqlDb();
        var userId = Guid.NewGuid();
        var pageUsers = db.UserFollows
            .AsNoTracking()
            .Where(f => f.FollowedUserId == userId)
            .OrderBy(f => f.Follower.Username)
            .ThenBy(f => f.FollowerUserId)
            .Skip(0)
            .Take(20)
            .Select(f => f.Follower);

        var sql = UserDirectoryService.BuildSearchUsersWithCountsQuery(db, pageUsers).ToQueryString();
        Console.WriteLine("=== FOLLOWERS SQL ===\n" + sql);

        Assert.DoesNotContain("GROUP BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("count(*)", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FollowedUserId", sql, StringComparison.Ordinal);
        Assert.Contains("FollowerUserId", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FollowingQuery_UsesCorrelatedScalarSubqueriesWithoutGroupBy()
    {
        using var db = NewNpgsqlDb();
        var userId = Guid.NewGuid();
        var pageUsers = db.UserFollows
            .AsNoTracking()
            .Where(f => f.FollowerUserId == userId)
            .OrderBy(f => f.Followed.Username)
            .ThenBy(f => f.FollowedUserId)
            .Skip(0)
            .Take(20)
            .Select(f => f.Followed);

        var sql = UserDirectoryService.BuildSearchUsersWithCountsQuery(db, pageUsers).ToQueryString();
        Console.WriteLine("=== FOLLOWING SQL ===\n" + sql);

        Assert.DoesNotContain("GROUP BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("count(*)", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FollowedUserId", sql, StringComparison.Ordinal);
        Assert.Contains("FollowerUserId", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
    }
}
