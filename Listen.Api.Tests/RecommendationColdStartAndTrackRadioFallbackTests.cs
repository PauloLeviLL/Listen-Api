using Listen.Api.Domain;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class RecommendationColdStartAndTrackRadioFallbackTests
{
    private static ListenDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"etapa-a-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static YouTubeCatalogTrack Track(string id, string artist, string title, string album = "") =>
        new("youtube", id, title, artist, album, 240, "", "");

    private static async Task SeedCatalogTrackAsync(
        ListenDbContext db,
        string artistName,
        string title,
        string videoId,
        double popularity = 1.0,
        OfficialTrustLevel trustLevel = OfficialTrustLevel.ConfirmedOfficial)
    {
        var normalizedArtist = ArtistNameNormalizer.NormalizeKey(artistName);
        var artist = await db.CatalogArtists.FirstOrDefaultAsync(a => a.SearchNormalizedName == normalizedArtist);
        if (artist is null)
        {
            artist = new CatalogArtist
            {
                Name = artistName,
                NormalizedName = artistName.Trim().ToLowerInvariant(),
                SearchNormalizedName = normalizedArtist
            };
            db.CatalogArtists.Add(artist);
            await db.SaveChangesAsync();
        }

        var item = new CatalogTrackItem
        {
            Title = title,
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey(artistName, title),
            ArtistId = artist.Id,
            Artist = artist,
            DurationSeconds = 240
        };
        db.CatalogTrackItems.Add(item);
        await db.SaveChangesAsync();

        db.CatalogTrackSources.Add(new CatalogTrackSource
        {
            TrackId = item.Id,
            Track = item,
            Provider = "youtube",
            ProviderTrackId = videoId,
            TrustLevel = trustLevel,
            PopularityScore = popularity
        });
        await db.SaveChangesAsync();
    }

    // --- Track Radio Fallback ---

    [Fact]
    public async Task FallbackNeverReturnsUserSignalsUserPlaylistsOrPopularCatalogTracks()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();

        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "dQw4w9WgXcQ",
            Title = "Signal Song",
            Artist = "Unrelated Signal Artist",
            Album = "",
            DurationSeconds = 200,
            IsLiked = true,
            PlayCount = 10,
            CompletedCount = 10,
            LastInteractedAtUtc = DateTime.UtcNow
        });

        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = userId, Name = "My Playlist" };
        db.Playlists.Add(playlist);
        db.PlaylistTracks.Add(new PlaylistTrack
        {
            PlaylistId = playlist.Id,
            Provider = "youtube",
            ExternalId = "9bZkp7q19f0",
            Title = "Playlist Song",
            Artist = "Unrelated Playlist Artist",
            Album = "",
            DurationSeconds = 200
        });
        await db.SaveChangesAsync();

        await SeedCatalogTrackAsync(db, "Popular Unrelated Artist", "Hit Song", "3JZ_D3ELwOQ", popularity: 999);

        var lookup = new EfTrackRadioCatalogLookup(db);
        var seed = Track("kJQP7kiw5Fk", "Dream Theater", "Pull Me Under");
        var results = await lookup.FindFallbackCandidatesAsync(
            userId, seed, "Dream Theater", new HashSet<string>(), limit: 20, baseUrl: "https://api.example.com");

        Assert.Empty(results);
    }

    [Fact]
    public async Task FallbackReturnsAtMostThreeDeduplicatedSameArtistTracksAndExcludesSeed()
    {
        await using var db = CreateDb();
        await SeedCatalogTrackAsync(db, "Dream Theater", "Pull Me Under", "dQw4w9WgXcQ", popularity: 100);
        await SeedCatalogTrackAsync(db, "Dream Theater - Topic", "Pull Me Under (Official Audio)", "9bZkp7q19f0", popularity: 95);
        await SeedCatalogTrackAsync(db, "Dream Theater", "Metropolis Pt. 1", "3JZ_D3ELwOQ", popularity: 90);
        await SeedCatalogTrackAsync(db, "Dream Theater - Topic", "Metropolis Pt. 1 [Lyrics]", "kJQP7kiw5Fk", popularity: 85);
        await SeedCatalogTrackAsync(db, "Dream Theater", "Take the Time", "60ItHLz5WEA", popularity: 80);
        await SeedCatalogTrackAsync(db, "Dream Theater", "Under a Glass Moon", "fJ9rUzIMcZQ", popularity: 75);
        await SeedCatalogTrackAsync(db, "Dream Theater", "Wait for Sleep", "OPf0YbXqDm0", popularity: 70);
        await SeedCatalogTrackAsync(db, "Opeth", "Windowpane", "YQHsXMglC9A", popularity: 999);

        var lookup = new EfTrackRadioCatalogLookup(db);
        var seed = Track("dQw4w9WgXcQ", "Dream Theater", "Pull Me Under");
        var results = await lookup.FindFallbackCandidatesAsync(
            Guid.NewGuid(), seed, "Dream Theater", new HashSet<string>(), limit: 20, baseUrl: "https://api.example.com");

        Assert.Equal(EfTrackRadioCatalogLookup.MaxCatalogArtistFallbackCandidates, results.Count);
        Assert.Equal(3, results.Count);
        Assert.All(results, c => Assert.Equal("catalog-artist", c.DiscoverySource));
        Assert.All(results, c => Assert.Equal("dream theater", RecommendationService.BuildCanonicalArtistKey(c.Track.Artist)));
        Assert.DoesNotContain(results, c => c.Track.Title.Contains("Pull Me Under", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(results, c => c.Track.Artist == "Opeth");
        Assert.Equal(3, results.Select(c => RecommendationService.BuildBaseSongIdentityKey(c.Track)).Distinct().Count());
    }

    // --- Cold Start Shelf Separation ---

    [Fact]
    public void ColdStartShelvesNeverSharePublicationOrBaseSongIdentities()
    {
        var candidates = new[]
        {
            Track("v01", "Artist 1", "Song A"),
            Track("v02", "Artist 1 - Topic", "Song A (Official Audio)"),
            Track("v03", "Artist 2", "Song B"),
            Track("v04", "Artist 3", "Song C"),
            Track("v05", "Artist 4", "Song D"),
            Track("v06", "Artist 5", "Song E"),
            Track("v07", "Artist 6", "Song F"),
            Track("v08", "Artist 7", "Song G"),
            Track("v09", "Artist 8", "Song H"),
            Track("v10", "Artist 9", "Song I"),
            Track("v11", "Artist 10", "Song J"),
            Track("v12", "Artist 11", "Song K"),
            Track("v13", "Artist 12", "Song L"),
            Track("v14", "Artist 13", "Song M"),
            Track("v15", "Artist 14", "Song N"),
            Track("v16", "Artist 15", "Song O")
        };

        var (daily, radar) = RecommendationService.BuildColdStartShelves(candidates, limit: 12);

        var dailyPubKeys = daily.Select(RecommendationService.BuildTrackIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var radarPubKeys = radar.Select(RecommendationService.BuildTrackIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(dailyPubKeys.Intersect(radarPubKeys, StringComparer.OrdinalIgnoreCase));

        var dailyBaseKeys = daily.Select(RecommendationService.BuildBaseSongIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var radarBaseKeys = radar.Select(RecommendationService.BuildBaseSongIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(dailyBaseKeys.Intersect(radarBaseKeys, StringComparer.OrdinalIgnoreCase));

        // Sem duplicatas internas.
        Assert.Equal(daily.Count, dailyBaseKeys.Count);
        Assert.Equal(radar.Count, radarBaseKeys.Count);
    }

    [Fact]
    public void ColdStartHandlesSmallCandidatePoolWithoutPaddingOrOverlap()
    {
        var candidates = new[]
        {
            Track("s1", "Dream Theater", "Pull Me Under"),
            Track("s2", "Dream Theater - Topic", "Pull Me Under (Official Audio)"),
            Track("s3", "Opeth", "Windowpane")
        };

        var (daily, radar) = RecommendationService.BuildColdStartShelves(candidates, limit: 12);

        Assert.Equal(2, daily.Count);
        Assert.Empty(radar);
    }
}
