using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class LibraryHistoryClearTests
{
    private static ListenDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"history-clear-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static PlaybackHistoryItem CreateItem(Guid userId, string externalId) => new()
    {
        UserId = userId,
        Provider = "youtube",
        ExternalId = externalId,
        Title = $"Title {externalId}",
        Artist = "Artist",
        Album = "Album",
        DurationSeconds = 180,
        ArtworkUrl = string.Empty,
        PlayedAtUtc = DateTime.UtcNow
    };

    [Fact]
    public async Task ClearUserHistoryAsync_EmptyHistory_CompletesWithoutError()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();

        await LibraryEndpoints.ClearUserHistoryAsync(db, userId);

        Assert.Empty(await db.PlaybackHistory.ToListAsync());
    }

    [Fact]
    public async Task ClearUserHistoryAsync_MultipleRecords_RemovesOnlyTargetUserRecords()
    {
        await using var db = CreateDbContext();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        db.PlaybackHistory.AddRange(
            CreateItem(userA, "aaa0000001A"),
            CreateItem(userA, "aaa0000002A"),
            CreateItem(userA, "aaa0000003A"),
            CreateItem(userB, "bbb0000001A"),
            CreateItem(userB, "bbb0000002A"));
        await db.SaveChangesAsync();

        await LibraryEndpoints.ClearUserHistoryAsync(db, userA);

        Assert.Empty(await db.PlaybackHistory.Where(h => h.UserId == userA).ToListAsync());
        var remainingB = await db.PlaybackHistory.Where(h => h.UserId == userB).ToListAsync();
        Assert.Equal(2, remainingB.Count);
        Assert.All(remainingB, item => Assert.Equal(userB, item.UserId));
    }

    [Fact]
    public async Task ClearUserHistoryAsync_CalledTwice_IsIdempotent()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();

        db.PlaybackHistory.Add(CreateItem(userId, "aaa0000001A"));
        await db.SaveChangesAsync();

        await LibraryEndpoints.ClearUserHistoryAsync(db, userId);
        await LibraryEndpoints.ClearUserHistoryAsync(db, userId);

        Assert.Empty(await db.PlaybackHistory.Where(h => h.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task ClearUserHistoryAsync_CancelledToken_ThrowsWithoutDeletingRecords()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();

        db.PlaybackHistory.Add(CreateItem(userId, "aaa0000001A"));
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => LibraryEndpoints.ClearUserHistoryAsync(db, userId, cts.Token));

        Assert.Single(await db.PlaybackHistory.Where(h => h.UserId == userId).ToListAsync());
    }
}
