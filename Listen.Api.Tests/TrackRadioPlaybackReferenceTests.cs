using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class TrackRadioPlaybackReferenceTests
{
    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private static User NewUser(string suffix = "trackradio") => new()
    {
        Username = $"{suffix}user",
        Name = "Track Radio Tester",
        Email = $"{suffix}@example.test",
        PasswordHash = "hash"
    };

    [Theory]
    [InlineData("deezer", "138545995")]
    [InlineData(" Deezer ", "12345678901")]
    [InlineData("spotify", "XFkzRNyygfk")]
    [InlineData("youtube", "bad!id!1234")]
    [InlineData("youtube", "short")]
    [InlineData("youtube", "tooLong12345")]
    public void ValidateSeedReference_RejectsDeezerOnlyAndInvalidYouTubeSeed(string provider, string externalId)
    {
        var result = RecommendationEndpoints.ValidateSeedReference(provider, externalId, out _, out _);

        Assert.NotNull(result);
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, statusResult.StatusCode ?? 0);
    }

    [Theory]
    [InlineData("youtube", "XFkzRNyygfk", "youtube", "XFkzRNyygfk")]
    [InlineData(" YouTube ", " XFkzRNyygfk ", "youtube", "XFkzRNyygfk")]
    public void ValidateSeedReference_AcceptsPlayableYouTubeAndNormalizesIdentity(
        string provider,
        string externalId,
        string expectedProvider,
        string expectedExternalId)
    {
        var result = RecommendationEndpoints.ValidateSeedReference(
            provider,
            externalId,
            out var normalizedProvider,
            out var normalizedExternalId);

        Assert.Null(result);
        Assert.Equal(expectedProvider, normalizedProvider);
        Assert.Equal(expectedExternalId, normalizedExternalId);
    }

    [Fact]
    public async Task FindEligibleCatalogSeedSourceAsync_IgnoresDeezerAndInvalidYouTubeSources()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        var creep = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Creep",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
            DurationSeconds = 238
        };
        var invalid = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Invalid",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Invalid"),
            DurationSeconds = 200
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.AddRange(creep, invalid);
        db.CatalogTrackSources.AddRange(
            new CatalogTrackSource
            {
                Track = creep,
                Provider = "deezer",
                ProviderTrackId = "138545995",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 100,
                PopularityScore = 100
            },
            new CatalogTrackSource
            {
                Track = creep,
                Provider = " YouTube ",
                ProviderTrackId = " XFkzRNyygfk ",
                ChannelTitle = "Radiohead - Topic",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 100,
                PopularityScore = 100
            },
            new CatalogTrackSource
            {
                Track = invalid,
                Provider = "youtube",
                ProviderTrackId = "bad!id!1234",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 100,
                PopularityScore = 100
            });
        await db.SaveChangesAsync();

        Assert.Null(await RecommendationEndpoints.FindEligibleCatalogSeedSourceAsync(db, "deezer", "138545995"));
        Assert.Null(await RecommendationEndpoints.FindEligibleCatalogSeedSourceAsync(db, "deezer", "XFkzRNyygfk"));
        Assert.Null(await RecommendationEndpoints.FindEligibleCatalogSeedSourceAsync(db, "youtube", "bad!id!1234"));

        var source = await RecommendationEndpoints.FindEligibleCatalogSeedSourceAsync(db, "youtube", "XFkzRNyygfk");
        Assert.NotNull(source);
        Assert.Equal("Creep", source!.Track.Title);
        Assert.Equal("Radiohead", source.Track.Artist.Name);
    }

    [Fact]
    public async Task FindSeedMetadataAsync_ReturnsOnlyPlayableYouTubeAndNormalizesStoredReferences()
    {
        await using var db = NewDb();
        var user = NewUser();
        db.Users.Add(user);
        db.UserTrackSignals.AddRange(
            new UserTrackSignal
            {
                UserId = user.Id,
                Provider = " YouTube ",
                ExternalId = " XFkzRNyygfk ",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                ArtworkUrl = "https://img.test/signal.jpg",
                LastInteractedAtUtc = DateTime.UtcNow
            },
            new UserTrackSignal
            {
                UserId = user.Id,
                Provider = "deezer",
                ExternalId = "138545995",
                Title = "Creep",
                Artist = "Radiohead",
                Album = "Pablo Honey",
                DurationSeconds = 238,
                LastInteractedAtUtc = DateTime.UtcNow
            });
        db.Playlists.Add(new Playlist
        {
            UserId = user.Id,
            Name = "Mix",
            Tracks =
            {
                new PlaylistTrack
                {
                    Position = 0,
                    Provider = "youtube",
                    ExternalId = "dQw4w9WgXcQ",
                    Title = "Creep (Acoustic)",
                    Artist = "Radiohead",
                    Album = "Acoustic",
                    DurationSeconds = 210,
                    ArtworkUrl = "https://img.test/playlist.jpg",
                    AddedAtUtc = DateTime.UtcNow
                }
            }
        });
        await db.SaveChangesAsync();

        var lookup = new EfTrackRadioCatalogLookup(db);

        var fromSignal = await lookup.FindSeedMetadataAsync("youtube", " XFkzRNyygfk ", "https://api.test/");
        Assert.NotNull(fromSignal);
        Assert.Equal("youtube", fromSignal!.Provider);
        Assert.Equal("XFkzRNyygfk", fromSignal.ExternalId);
        Assert.Equal("Creep", fromSignal.Title);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", fromSignal.StreamUrl);

        var fromPlaylist = await lookup.FindSeedMetadataAsync("youtube", "dQw4w9WgXcQ", "https://api.test");
        Assert.NotNull(fromPlaylist);
        Assert.Equal("youtube", fromPlaylist!.Provider);
        Assert.Equal("dQw4w9WgXcQ", fromPlaylist.ExternalId);
        Assert.Equal("Creep (Acoustic)", fromPlaylist.Title);
        Assert.Equal("https://api.test/api/catalog/stream/dQw4w9WgXcQ", fromPlaylist.StreamUrl);

        Assert.Null(await lookup.FindSeedMetadataAsync("deezer", "138545995", "https://api.test"));
        Assert.Null(await lookup.FindSeedMetadataAsync("youtube", "bad!id!1234", "https://api.test"));
    }

    [Fact]
    public async Task FindPlayableMatchAsync_SkipsHigherRankedDeezerAndInvalidYouTubeSources()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        var creep = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Creep",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
            DurationSeconds = 238
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(creep);

        for (var i = 0; i < 15; i++)
        {
            db.CatalogTrackSources.Add(new CatalogTrackSource
            {
                Track = creep,
                Provider = "deezer",
                ProviderTrackId = $"dz{i:D8}",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 500,
                PopularityScore = 500
            });
        }

        db.CatalogTrackSources.AddRange(
            new CatalogTrackSource
            {
                Track = creep,
                Provider = "youtube",
                ProviderTrackId = "bad!id!1234",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 600,
                PopularityScore = 600
            },
            new CatalogTrackSource
            {
                Track = creep,
                Provider = " YouTube ",
                ProviderTrackId = " XFkzRNyygfk ",
                ChannelTitle = "Radiohead - Topic",
                TrustLevel = OfficialTrustLevel.HighConfidence,
                AuthenticityScore = 10,
                PopularityScore = 10
            });
        await db.SaveChangesAsync();

        var lookup = new EfTrackRadioCatalogLookup(db);
        var resolved = await lookup.FindPlayableMatchAsync("Radiohead", "Creep", 238000, "https://api.test/");

        Assert.NotNull(resolved);
        Assert.Equal("youtube", resolved!.Provider);
        Assert.Equal("XFkzRNyygfk", resolved.ExternalId);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", resolved.StreamUrl);
        Assert.Equal("Creep", resolved.Title);
        Assert.Equal("Radiohead", resolved.Artist);
        Assert.Equal(238, resolved.DurationSeconds);
    }

    [Fact]
    public async Task FindFallbackCandidatesAsync_SkipsDeezerHeavyCatalogAndInvalidYouTubeSources()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        db.CatalogArtists.Add(artist);

        for (var i = 0; i < 60; i++)
        {
            var deezerTrack = new CatalogTrackItem
            {
                Artist = artist,
                Title = $"Deezer Track {i:D2}",
                CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", $"Deezer Track {i:D2}"),
                DurationSeconds = 200
            };
            db.CatalogTrackItems.Add(deezerTrack);
            db.CatalogTrackSources.Add(new CatalogTrackSource
            {
                Track = deezerTrack,
                Provider = "deezer",
                ProviderTrackId = $"dz{i:D8}",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 500,
                PopularityScore = 500
            });
        }

        var invalidYoutubeTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Invalid YouTube",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Invalid YouTube"),
            DurationSeconds = 200
        };
        var pyramidSong = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Pyramid Song",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Pyramid Song"),
            DurationSeconds = 289,
            CoverUrl = "https://img.test/pyramid.jpg"
        };
        db.CatalogTrackItems.AddRange(invalidYoutubeTrack, pyramidSong);
        db.CatalogTrackSources.AddRange(
            new CatalogTrackSource
            {
                Track = invalidYoutubeTrack,
                Provider = "youtube",
                ProviderTrackId = "bad!id!1234",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 700,
                PopularityScore = 700
            },
            new CatalogTrackSource
            {
                Track = pyramidSong,
                Provider = " YouTube ",
                ProviderTrackId = " 3M_Gg1xAHE4 ",
                ChannelTitle = "Radiohead - Topic",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 50,
                PopularityScore = 50
            });
        await db.SaveChangesAsync();

        var seed = new YouTubeCatalogTrack(
            "youtube",
            "seedVid0001",
            "Creep",
            "Radiohead",
            "Pablo Honey",
            238,
            string.Empty,
            "https://api.test/api/catalog/stream/seedVid0001");
        var lookup = new EfTrackRadioCatalogLookup(db);

        var candidates = await lookup.FindFallbackCandidatesAsync(
            Guid.Empty,
            seed,
            "Radiohead",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            limit: 10,
            baseUrl: "https://api.test/");

        var candidate = Assert.Single(candidates);
        Assert.Equal("youtube", candidate.Track.Provider);
        Assert.Equal("3M_Gg1xAHE4", candidate.Track.ExternalId);
        Assert.Equal("Pyramid Song", candidate.Track.Title);
        Assert.Equal("https://img.test/pyramid.jpg", candidate.Track.ArtworkUrl);
        Assert.Equal("https://api.test/api/catalog/stream/3M_Gg1xAHE4", candidate.Track.StreamUrl);
    }

    [Fact]
    public async Task FindFallbackCandidatesAsync_SkipsDeezerHeavySignalsAndPlaylists()
    {
        await using var db = NewDb();
        var user = NewUser("fallbacksignals");
        db.Users.Add(user);

        for (var i = 0; i < 40; i++)
        {
            db.UserTrackSignals.Add(new UserTrackSignal
            {
                UserId = user.Id,
                Provider = "deezer",
                ExternalId = $"13854{i:D4}",
                Title = $"Deezer Signal {i:D2}",
                Artist = "Radiohead",
                Album = "Album",
                DurationSeconds = 200,
                PlayCount = 50,
                CompletedCount = 50,
                IsLiked = true,
                LastInteractedAtUtc = DateTime.UtcNow.AddMinutes(-i)
            });
        }

        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = user.Id,
            Provider = " YouTube ",
            ExternalId = " SigVid00001 ",
            Title = "Signal Song",
            Artist = "Radiohead",
            Album = "Signal Album",
            DurationSeconds = 200,
            PlayCount = 2,
            CompletedCount = 2,
            IsLiked = true,
            ArtworkUrl = "https://img.test/signal-song.jpg",
            LastInteractedAtUtc = DateTime.UtcNow.AddHours(-2)
        });

        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Deezer Heavy"
        };
        for (var i = 0; i < 40; i++)
        {
            playlist.Tracks.Add(new PlaylistTrack
            {
                Position = i,
                Provider = "deezer",
                ExternalId = $"23854{i:D4}",
                Title = $"Deezer Playlist {i:D2}",
                Artist = "Radiohead",
                Album = "Album",
                DurationSeconds = 200
            });
        }
        playlist.Tracks.Add(new PlaylistTrack
        {
            Position = 40,
            Provider = "youtube",
            ExternalId = "PlsVid00001",
            Title = "Playlist Song",
            Artist = "Radiohead",
            Album = "Playlist Album",
            DurationSeconds = 210,
            ArtworkUrl = "https://img.test/playlist-song.jpg"
        });
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var seed = new YouTubeCatalogTrack(
            "youtube",
            "seedVid0001",
            "Creep",
            "Radiohead",
            "Pablo Honey",
            238,
            string.Empty,
            "https://api.test/api/catalog/stream/seedVid0001");
        var lookup = new EfTrackRadioCatalogLookup(db);

        var candidates = await lookup.FindFallbackCandidatesAsync(
            user.Id,
            seed,
            seedArtistName: string.Empty,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            limit: 10,
            baseUrl: "https://api.test");

        Assert.Equal(2, candidates.Count);
        Assert.All(candidates, candidate =>
        {
            Assert.Equal("youtube", candidate.Track.Provider);
            Assert.DoesNotContain("deezer", candidate.Track.Provider, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("https://api.test/api/catalog/stream/", candidate.Track.StreamUrl, StringComparison.Ordinal);
        });

        var signalCandidate = Assert.Single(candidates, candidate => candidate.Track.ExternalId == "SigVid00001");
        Assert.Equal("Signal Song", signalCandidate.Track.Title);
        Assert.Equal("https://api.test/api/catalog/stream/SigVid00001", signalCandidate.Track.StreamUrl);

        var playlistCandidate = Assert.Single(candidates, candidate => candidate.Track.ExternalId == "PlsVid00001");
        Assert.Equal("Playlist Song", playlistCandidate.Track.Title);
        Assert.Equal("https://api.test/api/catalog/stream/PlsVid00001", playlistCandidate.Track.StreamUrl);
    }

    [Fact]
    public async Task FindPlayableMatchAsync_InvalidIdsAboveTakeDoNotStarveValidYouTube()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        var creep = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Creep",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
            DurationSeconds = 238
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(creep);

        for (var i = 0; i < 15; i++)
        {
            db.CatalogTrackSources.Add(new CatalogTrackSource
            {
                Track = creep,
                Provider = "youtube",
                ProviderTrackId = $"bad!id!{i:D4}",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 500,
                PopularityScore = 500
            });
        }

        db.CatalogTrackSources.Add(new CatalogTrackSource
        {
            Track = creep,
            Provider = " YouTube ",
            ProviderTrackId = " XFkzRNyygfk ",
            ChannelTitle = "Radiohead - Topic",
            TrustLevel = OfficialTrustLevel.HighConfidence,
            AuthenticityScore = 10,
            PopularityScore = 10
        });
        await db.SaveChangesAsync();

        var lookup = new EfTrackRadioCatalogLookup(db);
        var resolved = await lookup.FindPlayableMatchAsync("Radiohead", "Creep", 238000, "https://api.test/");

        Assert.NotNull(resolved);
        Assert.Equal("XFkzRNyygfk", resolved!.ExternalId);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", resolved.StreamUrl);
    }

    [Fact]
    public async Task FindFallbackCandidatesAsync_FindsSameArtistAndFallbackAfterInvalidIdsAboveTake()
    {
        await using var db = NewDb();
        var radiohead = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        var portishead = new CatalogArtist
        {
            Name = "Portishead",
            NormalizedName = "portishead",
            SearchNormalizedName = "portishead"
        };
        var invalidTrack = new CatalogTrackItem
        {
            Artist = radiohead,
            Title = "Invalid YouTube",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Invalid YouTube"),
            DurationSeconds = 200
        };
        var pyramidSong = new CatalogTrackItem
        {
            Artist = radiohead,
            Title = "Pyramid Song",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Pyramid Song"),
            DurationSeconds = 289
        };
        var gloryBox = new CatalogTrackItem
        {
            Artist = portishead,
            Title = "Glory Box",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Portishead", "Glory Box"),
            DurationSeconds = 305
        };
        db.CatalogArtists.AddRange(radiohead, portishead);
        db.CatalogTrackItems.AddRange(invalidTrack, pyramidSong, gloryBox);

        for (var i = 0; i < 12; i++)
        {
            db.CatalogTrackSources.Add(new CatalogTrackSource
            {
                Track = invalidTrack,
                Provider = "youtube",
                ProviderTrackId = $"bad!id!{i:D4}",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 500,
                PopularityScore = 500
            });
        }

        db.CatalogTrackSources.AddRange(
            new CatalogTrackSource
            {
                Track = pyramidSong,
                Provider = " YouTube ",
                ProviderTrackId = " 3M_Gg1xAHE4 ",
                ChannelTitle = "Radiohead - Topic",
                TrustLevel = OfficialTrustLevel.HighConfidence,
                AuthenticityScore = 10,
                PopularityScore = 10
            },
            new CatalogTrackSource
            {
                Track = gloryBox,
                Provider = "youtube",
                ProviderTrackId = "otherVid001",
                ChannelTitle = "Portishead - Topic",
                TrustLevel = OfficialTrustLevel.HighConfidence,
                AuthenticityScore = 5,
                PopularityScore = 5
            });
        await db.SaveChangesAsync();

        var seed = new YouTubeCatalogTrack(
            "youtube",
            "seedVid0001",
            "Creep",
            "Radiohead",
            "Pablo Honey",
            238,
            string.Empty,
            "https://api.test/api/catalog/stream/seedVid0001");
        var lookup = new EfTrackRadioCatalogLookup(db);

        var candidates = await lookup.FindFallbackCandidatesAsync(
            Guid.Empty,
            seed,
            "Radiohead",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            limit: 2,
            baseUrl: "https://api.test/");

        Assert.Equal(2, candidates.Count);
        var sameArtist = Assert.Single(candidates, candidate => candidate.Track.ExternalId == "3M_Gg1xAHE4");
        Assert.Equal("catalog-artist", sameArtist.DiscoverySource);
        Assert.Equal("Pyramid Song", sameArtist.Track.Title);
        var globalFallback = Assert.Single(candidates, candidate => candidate.Track.ExternalId == "otherVid001");
        Assert.Equal("catalog-fallback", globalFallback.DiscoverySource);
        Assert.Equal("Glory Box", globalFallback.Track.Title);
    }

    [Fact]
    public async Task FindFallbackCandidatesAsync_InvalidIdsAboveTakeDoNotStarveUserSignalsAndPlaylists()
    {
        await using var db = NewDb();
        var user = NewUser("fallbackinvalid");
        db.Users.Add(user);

        for (var i = 0; i < 12; i++)
        {
            db.UserTrackSignals.Add(new UserTrackSignal
            {
                UserId = user.Id,
                Provider = "youtube",
                ExternalId = $"bad!id!{i:D4}",
                Title = $"Invalid Signal {i:D2}",
                Artist = "Radiohead",
                Album = "Album",
                DurationSeconds = 200,
                PlayCount = 50,
                CompletedCount = 50,
                IsLiked = true,
                LastInteractedAtUtc = DateTime.UtcNow.AddMinutes(-i)
            });
        }

        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = user.Id,
            Provider = " YouTube ",
            ExternalId = " SigVid00001 ",
            Title = "Signal Song",
            Artist = "Radiohead",
            Album = "Signal Album",
            DurationSeconds = 200,
            PlayCount = 2,
            CompletedCount = 2,
            IsLiked = true,
            LastInteractedAtUtc = DateTime.UtcNow.AddHours(-2)
        });

        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Invalid Heavy"
        };
        for (var i = 0; i < 12; i++)
        {
            playlist.Tracks.Add(new PlaylistTrack
            {
                Position = i,
                Provider = "youtube",
                ExternalId = $"bad!id!{i:D4}",
                Title = $"Invalid Playlist {i:D2}",
                Artist = "Radiohead",
                Album = "Album",
                DurationSeconds = 200
            });
        }
        playlist.Tracks.Add(new PlaylistTrack
        {
            Position = 12,
            Provider = "youtube",
            ExternalId = "PlsVid00001",
            Title = "Playlist Song",
            Artist = "Radiohead",
            Album = "Playlist Album",
            DurationSeconds = 210
        });
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var seed = new YouTubeCatalogTrack(
            "youtube",
            "seedVid0001",
            "Creep",
            "Radiohead",
            "Pablo Honey",
            238,
            string.Empty,
            "https://api.test/api/catalog/stream/seedVid0001");
        var lookup = new EfTrackRadioCatalogLookup(db);

        var candidates = await lookup.FindFallbackCandidatesAsync(
            user.Id,
            seed,
            seedArtistName: string.Empty,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            limit: 2,
            baseUrl: "https://api.test");

        Assert.Equal(2, candidates.Count);
        var signalCandidate = Assert.Single(candidates, candidate => candidate.Track.ExternalId == "SigVid00001");
        Assert.Equal("user-signals", signalCandidate.DiscoverySource);
        var playlistCandidate = Assert.Single(candidates, candidate => candidate.Track.ExternalId == "PlsVid00001");
        Assert.Equal("user-playlist", playlistCandidate.DiscoverySource);
    }
}
