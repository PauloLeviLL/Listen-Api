using System.Text.Json;
using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class PlaybackReferenceConsumerTests
{
    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private static User NewUser() => new()
    {
        Username = "playbacktester",
        Name = "Playback Tester",
        Email = "playbacktester@example.test",
        PasswordHash = "hash"
    };

    [Fact]
    public async Task LibraryEndpoints_LikedHistoryAndSession_KeepDeezerMetadataWithoutStreamUrlAndBuildOnlyYouTubeUrls()
    {
        await using var db = NewDb();
        var user = NewUser();
        db.Users.Add(user);

        db.TrackReferences.AddRange(
            new TrackReference
            {
                UserId = user.Id,
                Provider = "deezer",
                ExternalId = "138545995",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/deezer.jpg"
            },
            new TrackReference
            {
                UserId = user.Id,
                Provider = "youtube",
                ExternalId = "XFkzRNyygfk",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/youtube.jpg"
            },
            new TrackReference
            {
                UserId = user.Id,
                Provider = "youtube",
                ExternalId = "bad!id!1234",
                Title = "Invalid Id",
                Artist = "Radiohead",
                Album = "Invalid",
                DurationSeconds = 200
            },
            new TrackReference
            {
                UserId = user.Id,
                Provider = "spotify",
                ExternalId = "XFkzRNyygfk",
                Title = "Unknown Provider",
                Artist = "Radiohead",
                Album = "Unknown",
                DurationSeconds = 200
            });

        db.PlaybackHistory.AddRange(
            new PlaybackHistoryItem
            {
                UserId = user.Id,
                Provider = "deezer",
                ExternalId = "138545995",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/deezer.jpg",
                PlayedAtUtc = DateTime.UtcNow.AddMinutes(-1)
            },
            new PlaybackHistoryItem
            {
                UserId = user.Id,
                Provider = "youtube",
                ExternalId = "XFkzRNyygfk",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/youtube.jpg",
                PlayedAtUtc = DateTime.UtcNow
            },
            new PlaybackHistoryItem
            {
                UserId = user.Id,
                Provider = "youtube",
                ExternalId = "short",
                Title = "Invalid Id",
                Artist = "Radiohead",
                Album = "Invalid",
                DurationSeconds = 200,
                PlayedAtUtc = DateTime.UtcNow.AddMinutes(-2)
            });

        await db.SaveChangesAsync();

        var liked = await LibraryEndpoints.GetLikedTracksAsync(db, user.Id, "https://api.test/");

        var likedDeezer = Assert.Single(liked, track => track.Provider == "deezer");
        Assert.Equal("138545995", likedDeezer.ExternalId);
        Assert.Equal("Pablo Honey", likedDeezer.Album);
        Assert.Equal("https://img.test/deezer.jpg", likedDeezer.ArtworkUrl);
        Assert.Equal(string.Empty, likedDeezer.StreamUrl);

        var likedYouTube = Assert.Single(liked, track => track.Provider == "youtube" && track.ExternalId == "XFkzRNyygfk");
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", likedYouTube.StreamUrl);

        Assert.Equal(string.Empty, Assert.Single(liked, track => track.ExternalId == "bad!id!1234").StreamUrl);
        Assert.Equal(string.Empty, Assert.Single(liked, track => track.Provider == "spotify").StreamUrl);

        var history = await LibraryEndpoints.GetHistoryTracksAsync(db, user.Id, "https://api.test");

        var historyDeezer = Assert.Single(history, track => track.Provider == "deezer");
        Assert.Equal("Pablo Honey", historyDeezer.Album);
        Assert.Equal(string.Empty, historyDeezer.StreamUrl);
        Assert.Equal(
            "https://api.test/api/catalog/stream/XFkzRNyygfk",
            Assert.Single(history, track => track.Provider == "youtube" && track.ExternalId == "XFkzRNyygfk").StreamUrl);
        Assert.Equal(string.Empty, Assert.Single(history, track => track.ExternalId == "short").StreamUrl);

        var session = new UserPlaybackSession
        {
            UserId = user.Id,
            PositionSeconds = 42,
            RepeatMode = "off",
            CurrentTrackJson = JsonSerializer.Serialize(new YouTubeCatalogTrack(
                "deezer",
                "138545995",
                "Creep",
                "Radiohead",
                "Pablo Honey",
                238,
                "https://img.test/deezer.jpg",
                "https://api.test/api/catalog/stream/138545995")),
            QueueJson = JsonSerializer.Serialize(new[]
            {
                new YouTubeCatalogTrack(
                    "youtube",
                    "XFkzRNyygfk",
                    "Creep",
                    "Radiohead",
                    "Pablo Honey",
                    238,
                    "https://img.test/youtube.jpg",
                    "https://evil.test/stream/XFkzRNyygfk"),
                new YouTubeCatalogTrack(
                    "deezer",
                    "138545995",
                    "Creep",
                    "Radiohead",
                    "Pablo Honey",
                    238,
                    "https://img.test/deezer.jpg",
                    "https://evil.test/stream/138545995"),
                new YouTubeCatalogTrack(
                    "youtube",
                    "bad!id!1234",
                    "Invalid",
                    "Radiohead",
                    "Invalid",
                    200,
                    string.Empty,
                    "https://evil.test/stream/bad!id!1234")
            })
        };

        var sessionDto = LibraryEndpoints.BuildPlaybackSessionDto(session, "https://api.test/");

        Assert.NotNull(sessionDto.CurrentTrack);
        Assert.Equal("deezer", sessionDto.CurrentTrack!.Provider);
        Assert.Equal(string.Empty, sessionDto.CurrentTrack.StreamUrl);
        Assert.Equal(3, sessionDto.Queue.Count);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", sessionDto.Queue[0].StreamUrl);
        Assert.Equal(string.Empty, sessionDto.Queue[1].StreamUrl);
        Assert.Equal(string.Empty, sessionDto.Queue[2].StreamUrl);
    }

    [Fact]
    public void PlaylistEndpointMapping_KeepsMetadataWithoutStreamUrlForNonPlayableReferences()
    {
        var playlist = new Playlist
        {
            Id = Guid.NewGuid(),
            Name = "Playlist",
            Description = "Descricao",
            UpdatedAtUtc = DateTime.UtcNow,
            Tracks =
            {
                new PlaylistTrack
                {
                    Position = 1,
                    Provider = "youtube",
                    ExternalId = "XFkzRNyygfk",
                    Title = "Creep",
                    Artist = "Radiohead",
                    Album = "Pablo Honey",
                    DurationSeconds = 238,
                    ArtworkUrl = "https://img.test/youtube.jpg"
                },
                new PlaylistTrack
                {
                    Position = 0,
                    Provider = "deezer",
                    ExternalId = "138545995",
                    Title = "Creep",
                    Artist = "Radiohead",
                    Album = "Pablo Honey",
                    DurationSeconds = 238,
                    ArtworkUrl = "https://img.test/deezer.jpg"
                },
                new PlaylistTrack
                {
                    Position = 2,
                    Provider = "youtube",
                    ExternalId = "bad!id!1234",
                    Title = "Invalid",
                    Artist = "Radiohead",
                    Album = "Invalid",
                    DurationSeconds = 200
                }
            }
        };

        var detail = PlaylistEndpoints.MapPlaylistDetail(playlist, "https://api.test/");

        Assert.Equal(playlist.Id, detail.Id);
        Assert.Equal("Playlist", detail.Name);
        Assert.Equal(3, detail.Tracks.Count);
        Assert.Equal("deezer", detail.Tracks[0].Provider);
        Assert.Equal("Pablo Honey", detail.Tracks[0].Album);
        Assert.Equal("https://img.test/deezer.jpg", detail.Tracks[0].ArtworkUrl);
        Assert.Equal(string.Empty, detail.Tracks[0].StreamUrl);
        Assert.Equal("youtube", detail.Tracks[1].Provider);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", detail.Tracks[1].StreamUrl);
        Assert.Equal(string.Empty, detail.Tracks[2].StreamUrl);
    }

    [Fact]
    public void CatalogEndpointMappings_FilterArtistSeedsAndMapLibraryTracksUsingOnlyPlayableYouTubeReferences()
    {
        var seedTracks = new[]
        {
            new YouTubeCatalogTrack(
                " YouTube ",
                " XFkzRNyygfk ",
                "Creep",
                "Radiohead",
                "Pablo Honey",
                238,
                "https://img.test/yt.jpg",
                "https://evil.test/stream/XFkzRNyygfk"),
            new YouTubeCatalogTrack(
                "youtube",
                "XFkzRNyygfk",
                "Creep duplicate",
                "Radiohead",
                "Pablo Honey",
                238,
                string.Empty,
                string.Empty),
            new YouTubeCatalogTrack(
                "youtube",
                "dQw4w9WgXcQ",
                "Creep Live",
                "radiohead",
                "Live",
                238,
                string.Empty,
                string.Empty),
            new YouTubeCatalogTrack(
                "deezer",
                "12345678901",
                "Creep",
                "Radiohead",
                "Pablo Honey",
                238,
                "https://img.test/deezer.jpg",
                "https://evil.test/stream/12345678901"),
            new YouTubeCatalogTrack(
                "youtube",
                "bad!id!1234",
                "Creep",
                "Radiohead",
                "Pablo Honey",
                238,
                string.Empty,
                "https://evil.test/stream/bad!id!1234"),
            new YouTubeCatalogTrack(
                "youtube",
                "abcdefghijk",
                "Creep",
                "Other Artist",
                "Other",
                238,
                string.Empty,
                string.Empty)
        };

        var filtered = CatalogEndpoints.FilterTrustedArtistSeedTracks(seedTracks, "Radiohead", "https://api.test/");

        Assert.Equal(2, filtered.Count);
        var first = Assert.Single(filtered, track => track.ExternalId == "XFkzRNyygfk");
        Assert.Equal("youtube", first.Provider);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", first.StreamUrl);
        var second = Assert.Single(filtered, track => track.ExternalId == "dQw4w9WgXcQ");
        Assert.Equal("https://api.test/api/catalog/stream/dQw4w9WgXcQ", second.StreamUrl);

        var signals = new[]
        {
            new UserTrackSignal
            {
                Provider = "deezer",
                ExternalId = "138545995",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/deezer.jpg"
            },
            new UserTrackSignal
            {
                Provider = "youtube",
                ExternalId = "XFkzRNyygfk",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/youtube.jpg"
            },
            new UserTrackSignal
            {
                Provider = "youtube",
                ExternalId = "short",
                Title = "Invalid",
                Artist = "Radiohead",
                Album = "Invalid",
                DurationSeconds = 200
            },
            new UserTrackSignal
            {
                Provider = "unknown",
                ExternalId = "abcdefghijk",
                Title = "Unknown",
                Artist = "Radiohead",
                Album = "Unknown",
                DurationSeconds = 200
            }
        };

        var mapped = CatalogEndpoints.MapArtistLibraryTracks(signals, "https://api.test");

        var mappedDeezer = Assert.Single(mapped, track => track.Provider == "deezer");
        Assert.Equal("Pablo Honey", mappedDeezer.Album);
        Assert.Equal("https://img.test/deezer.jpg", mappedDeezer.ArtworkUrl);
        Assert.Equal(string.Empty, mappedDeezer.StreamUrl);
        Assert.Equal(
            "https://api.test/api/catalog/stream/XFkzRNyygfk",
            Assert.Single(mapped, track => track.Provider == "youtube" && track.ExternalId == "XFkzRNyygfk").StreamUrl);
        Assert.Equal(string.Empty, Assert.Single(mapped, track => track.Provider == "youtube" && track.ExternalId == "short").StreamUrl);
        Assert.Equal(string.Empty, Assert.Single(mapped, track => track.Provider == "unknown").StreamUrl);
    }

    [Fact]
    public async Task MixedDeezerAndYouTubeCache_DoesNotFalselyShortCircuitSearch()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        db.CatalogArtists.Add(artist);

        for (var i = 0; i < 5; i++)
        {
            AddSource(
                db,
                artist,
                $"Radiohead Song {i}",
                YouTubeProvider.BuildCanonicalTrackKey("Radiohead", $"Radiohead Song {i}"),
                "youtube",
                $"yt{i:D9}",
                OfficialTrustLevel.HighConfidence,
                100,
                100);
        }

        for (var i = 0; i < 10; i++)
        {
            AddSource(
                db,
                artist,
                $"Radiohead Deezer {i}",
                YouTubeProvider.BuildCanonicalTrackKey("Radiohead", $"Radiohead Deezer {i}"),
                "deezer",
                $"138545{i:D3}",
                OfficialTrustLevel.ConfirmedOfficial,
                500,
                500);
        }

        await db.SaveChangesAsync();

        var service = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        var fiveCached = await service.GetCachedRankedTracksAsync("Radiohead", "https://api.test", ranker, limit: 24);
        Assert.Equal(5, fiveCached.Count);
        Assert.All(fiveCached, candidate => Assert.Equal("youtube", candidate.Track.Provider));
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(fiveCached, "Radiohead"));

        AddSource(
            db,
            artist,
            "Radiohead Song 5",
            YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Radiohead Song 5"),
            "youtube",
            "yt000000005",
            OfficialTrustLevel.HighConfidence,
            100,
            100);
        await db.SaveChangesAsync();

        var sixCached = await service.GetCachedRankedTracksAsync("Radiohead", "https://api.test", ranker, limit: 24);
        Assert.Equal(6, sixCached.Count);
        Assert.All(sixCached, candidate => Assert.Equal("youtube", candidate.Track.Provider));
        Assert.True(TrackRankingService.HasSixStrongLocalMatches(sixCached, "Radiohead"));
    }

    private static void AddSource(
        ListenDbContext db,
        CatalogArtist artist,
        string title,
        string canonicalKey,
        string provider,
        string providerTrackId,
        OfficialTrustLevel trustLevel,
        int authenticityScore,
        double popularityScore)
    {
        var track = new CatalogTrackItem
        {
            Artist = artist,
            Title = title,
            CanonicalKey = canonicalKey,
            DurationSeconds = 200
        };
        db.CatalogTrackItems.Add(track);
        db.CatalogTrackSources.Add(new CatalogTrackSource
        {
            Track = track,
            Provider = provider,
            ProviderTrackId = providerTrackId,
            ChannelId = string.Empty,
            ChannelTitle = artist.Name,
            TrustLevel = trustLevel,
            AuthenticityScore = authenticityScore,
            PopularityScore = popularityScore
        });
    }
}
