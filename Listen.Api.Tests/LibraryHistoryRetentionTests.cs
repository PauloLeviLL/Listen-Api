using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class LibraryHistoryRetentionTests
{
    private static ListenDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"history-retention-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static PlaybackHistoryItem CreateItem(Guid userId, int index, DateTime playedAtUtc) => new()
    {
        UserId = userId,
        Provider = "youtube",
        ExternalId = $"trk{index:D8}",
        Title = $"Track {index}",
        Artist = "Artist",
        Album = "Album",
        DurationSeconds = 180,
        ArtworkUrl = string.Empty,
        PlayedAtUtc = playedAtUtc
    };

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_EmptyHistory_CompletesWithoutError()
    {
        await using var db = CreateDbContext();
        await LibraryEndpoints.TrimUserHistoryOverflowAsync(db, Guid.NewGuid());
        Assert.Empty(await db.PlaybackHistory.ToListAsync());
    }

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_FewerThan30_KeepsAllRecords()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 1; i <= 15; i++)
            db.PlaybackHistory.Add(CreateItem(userId, i, start.AddMinutes(i)));
        await db.SaveChangesAsync();

        await LibraryEndpoints.TrimUserHistoryOverflowAsync(db, userId);

        Assert.Equal(15, await db.PlaybackHistory.CountAsync(h => h.UserId == userId));
    }

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_Exactly30_KeepsAllRecords()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 1; i <= 30; i++)
            db.PlaybackHistory.Add(CreateItem(userId, i, start.AddMinutes(i)));
        await db.SaveChangesAsync();

        await LibraryEndpoints.TrimUserHistoryOverflowAsync(db, userId);

        Assert.Equal(30, await db.PlaybackHistory.CountAsync(h => h.UserId == userId));
    }

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_MoreThan30_Keeps30MostRecent()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 1; i <= 35; i++)
            db.PlaybackHistory.Add(CreateItem(userId, i, start.AddMinutes(i)));
        await db.SaveChangesAsync();

        await LibraryEndpoints.TrimUserHistoryOverflowAsync(db, userId);

        var remaining = await db.PlaybackHistory
            .Where(h => h.UserId == userId)
            .OrderByDescending(h => h.PlayedAtUtc)
            .Select(h => h.Title)
            .ToListAsync();

        Assert.Equal(30, remaining.Count);
        Assert.Equal("Track 35", remaining.First());
        Assert.Equal("Track 6", remaining.Last());
    }

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_EqualTimestamps_UsesIdDescendingAsDeterministicTieBreaker()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var sameTimestamp = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        for (var i = 1; i <= 33; i++)
            db.PlaybackHistory.Add(CreateItem(userId, i, sameTimestamp));
        await db.SaveChangesAsync();

        var orderedIds = await db.PlaybackHistory
            .Where(h => h.UserId == userId)
            .OrderByDescending(h => h.Id)
            .Select(h => h.Id)
            .ToListAsync();

        await LibraryEndpoints.TrimUserHistoryOverflowAsync(db, userId);

        var remainingIds = await db.PlaybackHistory
            .Where(h => h.UserId == userId)
            .OrderByDescending(h => h.Id)
            .Select(h => h.Id)
            .ToListAsync();

        Assert.Equal(orderedIds.Take(30), remainingIds);
    }

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_IsolatesUsers()
    {
        await using var db = CreateDbContext();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 1; i <= 35; i++)
            db.PlaybackHistory.Add(CreateItem(userA, i, start.AddMinutes(i)));
        for (var i = 1; i <= 32; i++)
            db.PlaybackHistory.Add(CreateItem(userB, i, start.AddMinutes(i)));
        await db.SaveChangesAsync();

        await LibraryEndpoints.TrimUserHistoryOverflowAsync(userId: userA, db: db);

        Assert.Equal(30, await db.PlaybackHistory.CountAsync(h => h.UserId == userA));
        Assert.Equal(32, await db.PlaybackHistory.CountAsync(h => h.UserId == userB));
    }

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_CalledTwice_IsIdempotent()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 1; i <= 34; i++)
            db.PlaybackHistory.Add(CreateItem(userId, i, start.AddMinutes(i)));
        await db.SaveChangesAsync();

        await LibraryEndpoints.TrimUserHistoryOverflowAsync(db, userId);
        var afterFirst = await db.PlaybackHistory.Where(h => h.UserId == userId).OrderByDescending(h => h.Id).Select(h => h.Id).ToListAsync();

        await LibraryEndpoints.TrimUserHistoryOverflowAsync(db, userId);
        var afterSecond = await db.PlaybackHistory.Where(h => h.UserId == userId).OrderByDescending(h => h.Id).Select(h => h.Id).ToListAsync();

        Assert.Equal(afterFirst, afterSecond);
        Assert.Equal(30, afterSecond.Count);
    }

    [Fact]
    public async Task TrimUserHistoryOverflowAsync_CancelledToken_ThrowsWithoutDeletingRecords()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 1; i <= 32; i++)
            db.PlaybackHistory.Add(CreateItem(userId, i, start.AddMinutes(i)));
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => LibraryEndpoints.TrimUserHistoryOverflowAsync(db, userId, cts.Token));

        Assert.Equal(32, await db.PlaybackHistory.CountAsync(h => h.UserId == userId));
    }
}
