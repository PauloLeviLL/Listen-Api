using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class RecommendationExposureAndCooldownTests
{
    private static ListenDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"rec-exposures-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static YouTubeCatalogTrack Track(string id, string artist, string title, string album = "") =>
        new("youtube", id, title, artist, album, 200, "", "");

    [Fact]
    public void CooldownPenalizesRecentUnclickedExposuresAndRecoversAfterSevenDays()
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var recent = new UserRecommendationExposure
        {
            ShownCount = 1,
            LastShownAtUtc = now.AddHours(-6)
        };
        var recovering = new UserRecommendationExposure
        {
            ShownCount = 1,
            LastShownAtUtc = now.AddDays(-4)
        };
        var old = new UserRecommendationExposure
        {
            ShownCount = 3,
            LastShownAtUtc = now.AddDays(-8)
        };
        var clickedOnly = new UserRecommendationExposure
        {
            ShownCount = 0,
            LastShownAtUtc = now.AddHours(-1),
            LastClickedAtUtc = now.AddHours(-1)
        };
        var playedOnly = new UserRecommendationExposure
        {
            ShownCount = 0,
            LastShownAtUtc = now.AddHours(-1),
            LastPlayedAtUtc = now.AddHours(-1)
        };

        var recentPenalty = RecommendationService.CalculateExposurePenalty(recent, now, isDiscovery: true, isLiked: false);
        var recoveringPenalty = RecommendationService.CalculateExposurePenalty(recovering, now, isDiscovery: true, isLiked: false);
        var oldPenalty = RecommendationService.CalculateExposurePenalty(old, now, isDiscovery: true, isLiked: false);
        var likedPenalty = RecommendationService.CalculateExposurePenalty(recent, now, isDiscovery: true, isLiked: true);
        var clickedOnlyPenalty = RecommendationService.CalculateExposurePenalty(clickedOnly, now, isDiscovery: true, isLiked: false);
        var playedOnlyPenalty = RecommendationService.CalculateExposurePenalty(playedOnly, now, isDiscovery: true, isLiked: false);

        Assert.True(recentPenalty > recoveringPenalty);
        Assert.True(recoveringPenalty > 0.0);
        Assert.Equal(0.0, oldPenalty);
        Assert.Equal(0.0, likedPenalty);
        Assert.Equal(0.0, clickedOnlyPenalty);
        Assert.Equal(0.0, playedOnlyPenalty);
    }

    [Fact]
    public void ResolveExistingBatchStatus_NeverTreatsMissingHashAsDuplicate()
    {
        Assert.Equal(3, RecommendationService.MaxBatchClaimAttempts);
        Assert.Equal(
            RecommendationService.ExposureBatchStatus.Duplicate,
            RecommendationService.ResolveExistingBatchStatus("abc123", "abc123"));
        Assert.Equal(
            RecommendationService.ExposureBatchStatus.Conflict,
            RecommendationService.ResolveExistingBatchStatus("abc123", "xyz789"));
        Assert.Null(RecommendationService.ResolveExistingBatchStatus(null, "abc123"));
    }

    [Fact]
    public async Task RecordExposuresAsync_IdempotentRetryAndConflictDetectionByUserAndBatchId()
    {
        await using var db = CreateDbContext();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var items = new[] { new RecommendationExposureItemRequest("youtube", "vid1", "shown") };

        var first = await RecommendationService.RecordExposuresAsync(
            db, userA, RecommendationService.DailyMixShelfId, items, batchId: "batch-1", nowOverrideUtc: now);
        Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, first.Status);
        Assert.Equal(1, first.Created);

        // Exact retry -> Duplicate, does NOT increment ShownCount.
        var retry = await RecommendationService.RecordExposuresAsync(
            db, userA, RecommendationService.DailyMixShelfId, items, batchId: "batch-1", nowOverrideUtc: now.AddMinutes(5));
        Assert.Equal(RecommendationService.ExposureBatchStatus.Duplicate, retry.Status);
        Assert.Equal(1, (await db.UserRecommendationExposures.SingleAsync(r => r.UserId == userA)).ShownCount);

        // Same batchId with different payload -> Conflict, no partial update.
        var conflict = await RecommendationService.RecordExposuresAsync(
            db,
            userA,
            RecommendationService.DailyMixShelfId,
            [new RecommendationExposureItemRequest("youtube", "vid2", "shown")],
            batchId: "batch-1",
            nowOverrideUtc: now.AddMinutes(6));
        Assert.Equal(RecommendationService.ExposureBatchStatus.Conflict, conflict.Status);
        Assert.Equal(1, await db.UserRecommendationExposures.CountAsync(r => r.UserId == userA));

        // Same batchId for another user -> accepted independently.
        var otherUser = await RecommendationService.RecordExposuresAsync(
            db, userB, RecommendationService.DailyMixShelfId, items, batchId: "batch-1", nowOverrideUtc: now);
        Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, otherUser.Status);
        Assert.Equal(1, (await db.UserRecommendationExposures.SingleAsync(r => r.UserId == userB)).ShownCount);
    }

    [Fact]
    public async Task RecordExposuresAsync_DeduplicatesUpdatesAndPreservesLaterShownAfterClicked()
    {
        await using var db = CreateDbContext();
        var userA = Guid.NewGuid();
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

        // Clicked without shown -> ShownCount remains 0, zero penalty.
        var clickFirst = await RecommendationService.RecordExposuresAsync(
            db,
            userA,
            RecommendationService.DiscoveryRadarShelfId,
            [new RecommendationExposureItemRequest("YouTube", "vid1", "clicked")],
            batchId: "b-click",
            nowOverrideUtc: now);
        Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, clickFirst.Status);

        var rowAfterClick = await db.UserRecommendationExposures.SingleAsync();
        Assert.Equal(0, rowAfterClick.ShownCount);
        Assert.NotNull(rowAfterClick.LastClickedAtUtc);
        Assert.Equal(0.0, RecommendationService.CalculateExposurePenalty(rowAfterClick, now, isDiscovery: true, isLiked: false));

        // Subsequent shown -> increments ShownCount and activates reduced cooldown penalty (because clicked).
        await RecommendationService.RecordExposuresAsync(
            db,
            userA,
            RecommendationService.DiscoveryRadarShelfId,
            [new RecommendationExposureItemRequest("youtube", "vid1", "shown")],
            batchId: "b-shown",
            nowOverrideUtc: now.AddMinutes(10));

        var rowAfterShown = await db.UserRecommendationExposures.SingleAsync();
        Assert.Equal(1, rowAfterShown.ShownCount);
        Assert.NotNull(rowAfterShown.LastClickedAtUtc);
        Assert.True(RecommendationService.CalculateExposurePenalty(rowAfterShown, now.AddMinutes(15), isDiscovery: true, isLiked: false) > 0.0);
    }

    [Fact]
    public async Task RecordExposuresAsync_DeduplicatesMixedEventsInSameBatchAndDiscardsInvalid()
    {
        await using var db = CreateDbContext();
        var userA = Guid.NewGuid();
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

        var res = await RecommendationService.RecordExposuresAsync(
            db,
            userA,
            RecommendationService.DailyMixShelfId,
            [
                new RecommendationExposureItemRequest("YouTube", "vid1", "shown"),
                new RecommendationExposureItemRequest("youtube", "vid1", "clicked"),
                new RecommendationExposureItemRequest("youtube", "vid1", "played"),
                new RecommendationExposureItemRequest("", "bad", "shown")
            ],
            batchId: "b-mixed",
            nowOverrideUtc: now);

        Assert.Equal(1, res.Created);
        Assert.Equal(1, res.Discarded);

        var row = await db.UserRecommendationExposures.SingleAsync();
        Assert.Equal(1, row.ShownCount);
        Assert.NotNull(row.LastClickedAtUtc);
        Assert.NotNull(row.LastPlayedAtUtc);
    }

    [Fact]
    public void DiscoveryRadarDemotesRecentlyExposedTrackWhenUnexposedAlternativeExists()
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var exposedTrack = Track("vidExposed", "New Artist A", "Exposed Song", "Album A");
        var freshTrack = Track("vidFresh", "New Artist B", "Fresh Song", "Album B");

        var exposures = new Dictionary<string, UserRecommendationExposure>(StringComparer.OrdinalIgnoreCase)
        {
            ["youtube:vidExposed"] = new UserRecommendationExposure
            {
                Provider = "youtube",
                ExternalId = "vidExposed",
                ShelfId = RecommendationService.DiscoveryRadarShelfId,
                ShownCount = 2,
                LastShownAtUtc = now.AddHours(-2)
            }
        };

        var result = RecommendationService.SelectDiscoveryRadar(
            [exposedTrack, freshTrack],
            new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            exposures: exposures,
            nowUtc: now);

        Assert.Equal("vidFresh", result[0].ExternalId);
        Assert.Equal("vidExposed", result[1].ExternalId);
    }

    [Fact]
    public void OrderExposureEntries_ReturnsDeterministicCanonicalOrderRegardlessOfInsertionOrder()
    {
        var mapA = new Dictionary<string, (string Provider, string ExternalId, bool Shown, bool Clicked, bool Played)>(StringComparer.OrdinalIgnoreCase)
        {
            ["youtube:zzz"] = ("youtube", "zzz", true, false, false),
            ["deezer:aaa"] = ("deezer", "aaa", false, true, false),
            ["youtube:bbb"] = ("youtube", "bbb", true, true, false)
        };
        var mapB = new Dictionary<string, (string Provider, string ExternalId, bool Shown, bool Clicked, bool Played)>(StringComparer.OrdinalIgnoreCase)
        {
            ["youtube:bbb"] = ("youtube", "bbb", true, true, false),
            ["youtube:zzz"] = ("youtube", "zzz", true, false, false),
            ["deezer:aaa"] = ("deezer", "aaa", false, true, false)
        };

        var orderedA = RecommendationService.OrderExposureEntries(mapA);
        var orderedB = RecommendationService.OrderExposureEntries(mapB);

        Assert.Equal(orderedA, orderedB);
        Assert.Equal(["deezer:aaa", "youtube:bbb", "youtube:zzz"], orderedA.Select(e => $"{e.Provider}:{e.ExternalId}"));
    }

    [Fact]
    public async Task RecordExposuresAsync_SameBatchIdWithReversedItemOrderIsIdempotentDuplicate()
    {
        await using var db = CreateDbContext();
        var user = Guid.NewGuid();
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

        var first = await RecommendationService.RecordExposuresAsync(
            db,
            user,
            RecommendationService.DailyMixShelfId,
            [
                new RecommendationExposureItemRequest("youtube", "a1", "shown"),
                new RecommendationExposureItemRequest("youtube", "b2", "clicked")
            ],
            batchId: "order-batch",
            nowOverrideUtc: now);

        var retryReversed = await RecommendationService.RecordExposuresAsync(
            db,
            user,
            RecommendationService.DailyMixShelfId,
            [
                new RecommendationExposureItemRequest("youtube", "b2", "clicked"),
                new RecommendationExposureItemRequest("youtube", "a1", "shown")
            ],
            batchId: "order-batch",
            nowOverrideUtc: now.AddSeconds(10));

        Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, first.Status);
        Assert.Equal(RecommendationService.ExposureBatchStatus.Duplicate, retryReversed.Status);
        Assert.Equal(2, await db.UserRecommendationExposures.CountAsync());
    }
}
