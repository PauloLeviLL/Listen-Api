using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Tests;

public class RecommendationServiceBehaviorTests
{
    private static ListenDbContext NewDb() => new(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task NoHistory_ReturnsColdStartPayload()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider { SearchResults = new[] { new YouTubeCatalogTrack("youtube", "abc12345678", "T", "A", "Alb", 200, "", "") } };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var res = await svc.BuildRecommendationsAsync(Guid.NewGuid(), "http://localhost", CancellationToken.None);
        Assert.NotNull(res);
        Assert.NotEmpty(res.Shelves);
    }

    [Fact]
    public async Task EmptyCandidateSource_DoesNotThrow()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider { SearchResults = Array.Empty<YouTubeCatalogTrack>() };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var res = await svc.BuildRecommendationsAsync(Guid.NewGuid(), "http://localhost", CancellationToken.None);
        Assert.NotNull(res);
    }

    [Fact]
    public async Task SearchThrows_DoesNotCrashEntireGeneration()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider { ThrowOnSearch = new HttpRequestException("boom") };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var res = await svc.BuildRecommendationsAsync(Guid.NewGuid(), "http://localhost", CancellationToken.None);
        Assert.NotNull(res);
    }

    [Fact]
    public async Task ColdStart_DeezerMetadataDoesNotShadowPlayableYouTubeDuplicate()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider
        {
            SearchResults = new[]
            {
                new YouTubeCatalogTrack(
                    "deezer",
                    "138545995",
                    "Creep",
                    "Radiohead",
                    "Pablo Honey",
                    238,
                    "https://img.test/pablo-honey.jpg",
                    string.Empty),
                new YouTubeCatalogTrack(
                    "youtube",
                    "XFkzRNyygfk",
                    "Creep",
                    "Radiohead",
                    string.Empty,
                    238,
                    string.Empty,
                    "https://api.test/api/catalog/stream/XFkzRNyygfk"),
                new YouTubeCatalogTrack(
                    "deezer",
                    "555111",
                    "Deezer Only",
                    "Radiohead",
                    "Deezer Album",
                    200,
                    "https://img.test/deezer-only.jpg",
                    string.Empty)
            }
        };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var response = await svc.BuildRecommendationsAsync(
            Guid.NewGuid(),
            "https://api.test",
            CancellationToken.None);

        var daily = Assert.Single(response.Shelves, shelf => shelf.Id == "daily-mix");
        var track = Assert.Single(daily.Tracks);
        Assert.Equal("youtube", track.Provider);
        Assert.Equal("XFkzRNyygfk", track.ExternalId);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", track.StreamUrl);
        Assert.Equal("Pablo Honey", track.Album);
        Assert.Equal("https://img.test/pablo-honey.jpg", track.ArtworkUrl);
    }

    [Fact]
    public async Task UserSignals_PreferPlayableYouTubeOverMoreRecentDeezerPlaceholder()
    {
        using var db = NewDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Username = "recommendationuser",
            Name = "Recommendation User",
            Email = "recommendationuser@example.test",
            PasswordHash = "hash"
        });
        db.UserTrackSignals.AddRange(
            new UserTrackSignal
            {
                UserId = userId,
                Provider = "deezer",
                ExternalId = "138545995",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/pablo-honey.jpg",
                PlayCount = 5,
                CompletedCount = 5,
                IsLiked = true,
                LastInteractedAtUtc = DateTime.UtcNow
            },
            new UserTrackSignal
            {
                UserId = userId,
                Provider = "youtube",
                ExternalId = "XFkzRNyygfk",
                Title = "Creep",
                Artist = "Radiohead",
                Album = string.Empty,
                DurationSeconds = 238,
                ArtworkUrl = string.Empty,
                PlayCount = 1,
                CompletedCount = 1,
                LastInteractedAtUtc = DateTime.UtcNow.AddDays(-1)
            });
        await db.SaveChangesAsync();

        var youtube = new FakeYouTubeProvider { SearchResults = Array.Empty<YouTubeCatalogTrack>() };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var response = await svc.BuildRecommendationsAsync(
            userId,
            "https://api.test",
            CancellationToken.None);

        var daily = Assert.Single(response.Shelves, shelf => shelf.Id == "daily-mix");
        var track = Assert.Single(daily.Tracks);
        Assert.Equal("youtube", track.Provider);
        Assert.Equal("XFkzRNyygfk", track.ExternalId);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", track.StreamUrl);
        Assert.Equal("Pablo Honey", track.Album);
        Assert.Equal("https://img.test/pablo-honey.jpg", track.ArtworkUrl);
    }

    [Fact]
    public async Task AffinityPool_MoreThan250DeezerSignals_DoesNotHideOlderPlayableYouTubeSignal()
    {
        using var db = NewDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Username = "signalpooluser",
            Name = "Signal Pool User",
            Email = "signalpooluser@example.test",
            PasswordHash = "hash"
        });

        var nowUtc = DateTime.UtcNow;
        for (var i = 0; i < 260; i++)
        {
            db.UserTrackSignals.Add(new UserTrackSignal
            {
                UserId = userId,
                Provider = "deezer",
                ExternalId = $"1385{i:D6}",
                Title = $"Deezer Signal {i:D3}",
                Artist = $"Deezer Artist {i:D3}",
                Album = "Deezer Album",
                DurationSeconds = 200,
                PlayCount = 5,
                CompletedCount = 5,
                IsLiked = true,
                LastInteractedAtUtc = nowUtc.AddMinutes(-i)
            });
        }

        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "XFkzRNyygfk",
            Title = "Creep",
            Artist = "Radiohead",
            Album = "Pablo Honey",
            DurationSeconds = 238,
            ArtworkUrl = "https://img.test/pablo-honey.jpg",
            PlayCount = 1,
            CompletedCount = 1,
            LastInteractedAtUtc = nowUtc.AddDays(-1)
        });
        await db.SaveChangesAsync();

        var youtube = new FakeYouTubeProvider { SearchResults = Array.Empty<YouTubeCatalogTrack>() };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var response = await svc.BuildRecommendationsAsync(
            userId,
            "https://api.test",
            CancellationToken.None);

        var daily = Assert.Single(response.Shelves, shelf => shelf.Id == "daily-mix");
        var track = Assert.Single(daily.Tracks);
        Assert.Equal("youtube", track.Provider);
        Assert.Equal("XFkzRNyygfk", track.ExternalId);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", track.StreamUrl);
        Assert.Equal("Pablo Honey", track.Album);
        Assert.Equal("https://img.test/pablo-honey.jpg", track.ArtworkUrl);
    }

    [Fact]
    public async Task AffinityPool_MoreThan120DeezerPlaylistTracks_DoesNotHideOlderPlayableYouTubeTrack()
    {
        using var db = NewDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Username = "playlistpooluser",
            Name = "Playlist Pool User",
            Email = "playlistpooluser@example.test",
            PasswordHash = "hash"
        });

        var nowUtc = DateTime.UtcNow;
        var playlist = new Playlist
        {
            UserId = userId,
            Name = "Deezer Heavy Playlist"
        };
        for (var i = 0; i < 130; i++)
        {
            playlist.Tracks.Add(new PlaylistTrack
            {
                Position = i,
                Provider = "deezer",
                ExternalId = $"2385{i:D6}",
                Title = $"Deezer Playlist {i:D3}",
                Artist = $"Deezer Artist {i:D3}",
                Album = "Deezer Album",
                DurationSeconds = 200,
                AddedAtUtc = nowUtc.AddMinutes(-i)
            });
        }
        playlist.Tracks.Add(new PlaylistTrack
        {
            Position = 130,
            Provider = "youtube",
            ExternalId = "XFkzRNyygfk",
            Title = "Creep",
            Artist = "Radiohead",
            Album = "Pablo Honey",
            DurationSeconds = 238,
            ArtworkUrl = "https://img.test/pablo-honey.jpg",
            AddedAtUtc = nowUtc.AddDays(-1)
        });
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var youtube = new FakeYouTubeProvider { SearchResults = Array.Empty<YouTubeCatalogTrack>() };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var response = await svc.BuildRecommendationsAsync(
            userId,
            "https://api.test",
            CancellationToken.None);

        var daily = Assert.Single(response.Shelves, shelf => shelf.Id == "daily-mix");
        var track = Assert.Single(daily.Tracks);
        Assert.Equal("youtube", track.Provider);
        Assert.Equal("XFkzRNyygfk", track.ExternalId);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", track.StreamUrl);
        Assert.Equal("Pablo Honey", track.Album);
        Assert.Equal("https://img.test/pablo-honey.jpg", track.ArtworkUrl);
    }

    [Fact]
    public async Task SignalAffinityPool_TiedTimestamp_OrdersByIdDescending()
    {
        using var db = NewDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Username = "signaltieuser",
            Name = "Signal Tie User",
            Email = "signaltieuser@example.test",
            PasswordHash = "hash"
        });

        var tiedTime = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var first = new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "ytTie000001",
            Title = "Tie 1",
            Artist = "Artist 1",
            Album = "Album",
            DurationSeconds = 200,
            LastInteractedAtUtc = tiedTime
        };
        var second = new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "ytTie000002",
            Title = "Tie 2",
            Artist = "Artist 2",
            Album = "Album",
            DurationSeconds = 200,
            LastInteractedAtUtc = tiedTime
        };
        var third = new UserTrackSignal
        {
            UserId = userId,
            Provider = "deezer",
            ExternalId = "999000003",
            Title = "Tie 3",
            Artist = "Artist 3",
            Album = "Album",
            DurationSeconds = 200,
            LastInteractedAtUtc = tiedTime
        };
        db.UserTrackSignals.AddRange(first, second, third);
        await db.SaveChangesAsync();

        var primary = await RecommendationService
            .BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: false)
            .ToListAsync();

        Assert.Equal(new[] { third.Id, second.Id, first.Id }, primary.Select(s => s.Id).ToArray());
    }

    [Fact]
    public async Task SignalAffinityPool_BoundaryTake250_SelectsDeterministicallyByIdDescending()
    {
        using var db = NewDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Username = "signalboundaryuser",
            Name = "Signal Boundary User",
            Email = "signalboundaryuser@example.test",
            PasswordHash = "hash"
        });

        var newerTime = new DateTime(2026, 12, 1, 14, 0, 0, DateTimeKind.Utc);
        var boundaryTime = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        var newerSignals = Enumerable.Range(0, 245)
            .Select(i => new UserTrackSignal
            {
                UserId = userId,
                Provider = "deezer",
                ExternalId = $"1000{i:D6}",
                Title = $"Newer {i:D3}",
                Artist = $"Artist {i:D3}",
                Album = "Album",
                DurationSeconds = 200,
                LastInteractedAtUtc = newerTime.AddSeconds(-i)
            })
            .ToList();

        var boundarySignals = Enumerable.Range(0, 12)
            .Select(i => new UserTrackSignal
            {
                UserId = userId,
                Provider = "deezer",
                ExternalId = $"2000{i:D6}",
                Title = $"Boundary {i:D2}",
                Artist = $"Boundary Artist {i:D2}",
                Album = "Album",
                DurationSeconds = 200,
                LastInteractedAtUtc = boundaryTime
            })
            .ToList();

        db.UserTrackSignals.AddRange(newerSignals);
        db.UserTrackSignals.AddRange(boundarySignals);
        await db.SaveChangesAsync();

        var expectedBoundaryIds = boundarySignals
            .OrderByDescending(s => s.Id)
            .Take(5)
            .Select(s => s.Id)
            .ToList();
        var excludedBoundaryIds = boundarySignals
            .OrderByDescending(s => s.Id)
            .Skip(5)
            .Select(s => s.Id)
            .ToList();

        var firstRun = await RecommendationService
            .BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: false)
            .ToListAsync();
        var secondRun = await RecommendationService
            .BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: false)
            .ToListAsync();

        Assert.Equal(250, firstRun.Count);
        Assert.Equal(firstRun.Select(s => s.Id), secondRun.Select(s => s.Id));
        Assert.Equal(expectedBoundaryIds, firstRun.Skip(245).Select(s => s.Id));
        Assert.All(excludedBoundaryIds, id => Assert.DoesNotContain(firstRun, s => s.Id == id));
    }

    [Fact]
    public async Task SignalAffinityPool_SecondaryRefillQuery_UsesIdDescendingPreservesFilterAndLimit()
    {
        using var db = NewDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Username = "signalrefillorderuser",
            Name = "Signal Refill Order User",
            Email = "signalrefillorderuser@example.test",
            PasswordHash = "hash"
        });

        var tiedTime = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var deezerSignals = Enumerable.Range(0, 5)
            .Select(i => new UserTrackSignal
            {
                UserId = userId,
                Provider = "deezer",
                ExternalId = $"3000{i:D6}",
                Title = $"Deezer {i:D2}",
                Artist = $"Deezer Artist {i:D2}",
                Album = "Album",
                DurationSeconds = 200,
                LastInteractedAtUtc = tiedTime.AddHours(1)
            })
            .ToList();

        var invalidYoutube = new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "bad!id!1234",
            Title = "Invalid",
            Artist = "Invalid Artist",
            Album = "Album",
            DurationSeconds = 200,
            LastInteractedAtUtc = tiedTime.AddHours(2)
        };

        var validYoutube = Enumerable.Range(0, 255)
            .Select(i => new UserTrackSignal
            {
                UserId = userId,
                Provider = " YouTube ",
                ExternalId = $" ytRef{i:D6} ",
                Title = $"YouTube {i:D3}",
                Artist = $"YT Artist {i:D3}",
                Album = "Album",
                DurationSeconds = 200,
                LastInteractedAtUtc = tiedTime
            })
            .ToList();

        db.UserTrackSignals.AddRange(deezerSignals);
        db.UserTrackSignals.Add(invalidYoutube);
        db.UserTrackSignals.AddRange(validYoutube);
        await db.SaveChangesAsync();

        var expected = validYoutube
            .OrderByDescending(s => s.Id)
            .Take(250)
            .Select(s => s.Id)
            .ToList();
        var excluded = validYoutube
            .OrderByDescending(s => s.Id)
            .Skip(250)
            .Select(s => s.Id)
            .ToList();

        var secondary = await RecommendationService
            .BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: true)
            .ToListAsync();

        Assert.Equal(250, secondary.Count);
        Assert.Equal(expected, secondary.Select(s => s.Id));
        Assert.DoesNotContain(secondary, s => s.Id == invalidYoutube.Id);
        Assert.All(deezerSignals, dz => Assert.DoesNotContain(secondary, s => s.Id == dz.Id));
        Assert.All(excluded, id => Assert.DoesNotContain(secondary, s => s.Id == id));
    }

    [Fact]
    public void SignalAffinityPoolQueries_Npgsql_OrderByLastInteractedAtUtcDescThenIdDescWithLimit250()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=test;Username=test;Password=test")
            .Options;
        using var db = new ListenDbContext(options);
        var userId = Guid.NewGuid();

        var primarySql = RecommendationService
            .BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: false)
            .ToQueryString();
        var secondarySql = RecommendationService
            .BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: true)
            .ToQueryString();

        foreach (var sql in new[] { primarySql, secondarySql })
        {
            Assert.Matches(
                "ORDER BY [A-Za-z0-9_]+\\.\"LastInteractedAtUtc\" DESC, [A-Za-z0-9_]+\\.\"Id\" DESC",
                sql);
            Assert.Contains("-- @p='250'", sql, StringComparison.Ordinal);
            Assert.Contains("LIMIT @p", sql, StringComparison.Ordinal);
        }

        Assert.Contains("'youtube'", secondarySql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("lower(btrim(", secondarySql, StringComparison.Ordinal);
        Assert.Contains("~", secondarySql, StringComparison.Ordinal);
        Assert.Contains("[A-Za-z0-9_-]{11}", secondarySql, StringComparison.Ordinal);
    }
}
