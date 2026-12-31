using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class TrackRadioAffinityPoolTests
{
    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static RecommendationService CreateService(ListenDbContext db)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new(
            db,
            new FakeYouTubeProvider(),
            cache,
            NullLogger<RecommendationService>.Instance,
            TestDiscoveryRadarFactory.CreateEmpty(db, cache));
    }

    private static User NewUser(string username) => new()
    {
        Id = Guid.NewGuid(),
        Username = username,
        Name = username,
        Email = $"{username}@example.test",
        PasswordHash = "hash"
    };

    private static YouTubeCatalogTrack Track(string id, string title, string artist) =>
        new(
            CatalogPlaybackReference.YouTubeProviderName,
            id,
            title,
            artist,
            "Album",
            200,
            string.Empty,
            $"https://api.test/api/catalog/stream/{id}");

    private static TrackRadioDiscoveryCandidate Candidate(YouTubeCatalogTrack track) =>
        new(track, TrackRadioCandidateSource.ListenBrainz);

    private static UserTrackSignal Signal(
        Guid userId,
        string provider,
        string externalId,
        string title,
        string artist,
        DateTime lastInteractedAtUtc,
        bool liked = true) => new()
    {
        UserId = userId,
        Provider = provider,
        ExternalId = externalId,
        Title = title,
        Artist = artist,
        Album = "Album",
        DurationSeconds = 200,
        PlayCount = 5,
        CompletedCount = 5,
        EarlySkipCount = 0,
        IsLiked = liked,
        LastInteractedAtUtc = lastInteractedAtUtc
    };

    private static PlaylistTrack PlaylistItem(
        string provider,
        string externalId,
        string title,
        string artist,
        DateTime addedAtUtc) => new()
    {
        Provider = provider,
        ExternalId = externalId,
        Title = title,
        Artist = artist,
        Album = "Album",
        DurationSeconds = 200,
        AddedAtUtc = addedAtUtc
    };

    [Fact]
    public async Task UserSignals_MoreThan250DeezerSignals_RefillsOlderPlayableYouTubeSignalForPositiveAffinity()
    {
        await using var db = NewDb();
        var user = NewUser("signalpositive");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;

        for (var i = 0; i < 260; i++)
        {
            db.UserTrackSignals.Add(Signal(
                user.Id,
                "deezer",
                $"1385{i:D6}",
                $"Deezer Signal {i:D3}",
                $"Deezer Artist {i:D3}",
                nowUtc.AddMinutes(-i)));
        }

        db.UserTrackSignals.Add(Signal(
            user.Id,
            " YouTube ",
            " ytPos000001 ",
            "Affinity Track",
            "Affinity Artist",
            nowUtc.AddDays(-2)));
        await db.SaveChangesAsync();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(251, pools.UserSignals.Count);
        Assert.Contains(pools.UserSignals, s => s.Provider == "deezer");
        Assert.Contains(pools.UserSignals, s => s.ExternalId.Trim() == "ytPos000001");

        var service = CreateService(db);
        var seed = Track("seedVid0001", "Seed Song", "Seed Artist");
        var competitor = Track("ytComp00001", "Competitor", "Other Artist");
        var affinityTrack = Track("ytAff000001", "Affinity Track", "Affinity Artist");

        var ranked = service.RankTrackRadioCandidates(
            seed,
            [Candidate(competitor), Candidate(affinityTrack)],
            pools.UserSignals,
            pools.PlaylistTrackKeys);

        Assert.Equal("ytAff000001", ranked[0].Track.ExternalId);
    }

    [Fact]
    public async Task UserSignals_MoreThan250DeezerSignals_RefillsOlderPlayableYouTubeSkippedSignalForExclusion()
    {
        await using var db = NewDb();
        var user = NewUser("signalskip");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;

        for (var i = 0; i < 260; i++)
        {
            db.UserTrackSignals.Add(Signal(
                user.Id,
                "deezer",
                $"2385{i:D6}",
                $"Deezer Signal {i:D3}",
                $"Deezer Artist {i:D3}",
                nowUtc.AddMinutes(-i)));
        }

        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = user.Id,
            Provider = "youtube",
            ExternalId = "ytSkip00001",
            Title = "Skipped Track",
            Artist = "Skip Artist",
            Album = "Album",
            DurationSeconds = 200,
            PlayCount = 4,
            CompletedCount = 0,
            EarlySkipCount = 4,
            IsLiked = false,
            LastInteractedAtUtc = nowUtc.AddDays(-2)
        });
        await db.SaveChangesAsync();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Contains(pools.UserSignals, s => s.ExternalId == "ytSkip00001");

        var service = CreateService(db);
        var seed = Track("seedVid0001", "Seed Song", "Seed Artist");
        var skippedCandidate = Track("ytSkip00001", "Skipped Track", "Skip Artist");
        var normalCandidate = Track("ytNorm00001", "Normal Track", "Normal Artist");

        var ranked = service.RankTrackRadioCandidates(
            seed,
            [Candidate(skippedCandidate), Candidate(normalCandidate)],
            pools.UserSignals,
            pools.PlaylistTrackKeys);

        Assert.DoesNotContain(ranked, c => c.Track.ExternalId == "ytSkip00001");
        Assert.Contains(ranked, c => c.Track.ExternalId == "ytNorm00001");
    }

    [Fact]
    public async Task PlaylistTracks_MoreThan200MetadataOnlyItems_RefillsOlderPlayableYouTubeKeyForRanking()
    {
        await using var db = NewDb();
        var user = NewUser("playlistrefill");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;
        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Metadata Heavy"
        };

        for (var i = 0; i < 205; i++)
        {
            playlist.Tracks.Add(PlaylistItem(
                "deezer",
                $"3385{i:D6}",
                $"Playlist Metadata {i:D3}",
                $"Metadata Artist {i:D3}",
                nowUtc.AddMinutes(-i)));
        }

        playlist.Tracks.Add(PlaylistItem(
            " YouTube ",
            " ytPls000001 ",
            "Playlist Affinity Track",
            "Playlist Affinity Artist",
            nowUtc.AddDays(-2)));
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);
        var expectedKey = YouTubeProvider.BuildCanonicalTrackKey("Playlist Affinity Artist", "Playlist Affinity Track");

        Assert.Equal(201, pools.PlaylistTrackKeys.Count);
        Assert.Contains(expectedKey, pools.PlaylistTrackKeys);

        var service = CreateService(db);
        var seed = Track("seedVid0001", "Seed Song", "Seed Artist");
        var competitor = Track("ytComp00001", "Competitor", "Other Artist");
        var playlistTrack = Track("ytPls000001", "Playlist Affinity Track", "Playlist Affinity Artist");

        var ranked = service.RankTrackRadioCandidates(
            seed,
            [Candidate(competitor), Candidate(playlistTrack)],
            pools.UserSignals,
            pools.PlaylistTrackKeys);

        Assert.Equal("ytPls000001", ranked[0].Track.ExternalId);
    }

    [Fact]
    public async Task UserSignals_MixedProviders_SecondaryQueryAddsOnlyValidYouTubeAndPreservesPrimary()
    {
        await using var db = NewDb();
        var user = NewUser("signalsmixed");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;

        for (var i = 0; i < 100; i++)
        {
            db.UserTrackSignals.Add(Signal(
                user.Id,
                "deezer",
                $"4385{i:D6}",
                $"Mixed Deezer {i:D3}",
                $"Mixed Artist {i:D3}",
                nowUtc.AddMinutes(-i)));
        }

        for (var i = 0; i < 75; i++)
        {
            db.UserTrackSignals.Add(Signal(
                user.Id,
                "unknown",
                $"unknown-{i:D4}",
                $"Mixed Unknown {i:D3}",
                $"Mixed Artist U{i:D3}",
                nowUtc.AddMinutes(-100 - i)));
        }

        for (var i = 0; i < 75; i++)
        {
            db.UserTrackSignals.Add(Signal(
                user.Id,
                "youtube",
                $"bad!id!{i:D4}",
                $"Mixed Invalid {i:D3}",
                $"Mixed Artist I{i:D3}",
                nowUtc.AddMinutes(-175 - i)));
        }

        var oldDeezer = Signal(
            user.Id, "deezer", "999999999", "Old Deezer", "Old Deezer Artist", nowUtc.AddDays(-1));
        var oldUnknown = Signal(
            user.Id, "unknown", "old-unknown", "Old Unknown", "Old Unknown Artist", nowUtc.AddDays(-1));
        var oldInvalid = Signal(
            user.Id, "youtube", "bad!id!9999", "Old Invalid", "Old Invalid Artist", nowUtc.AddDays(-1));
        var oldValid = Signal(
            user.Id, " YouTube ", " ytMix000001 ", "Old Valid", "Old Valid Artist", nowUtc.AddDays(-2));
        db.UserTrackSignals.AddRange(oldDeezer, oldUnknown, oldInvalid, oldValid);
        await db.SaveChangesAsync();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(251, pools.UserSignals.Count);
        Assert.Contains(pools.UserSignals, s => s.Id == oldValid.Id);
        Assert.DoesNotContain(pools.UserSignals, s => s.Id == oldDeezer.Id);
        Assert.DoesNotContain(pools.UserSignals, s => s.Id == oldUnknown.Id);
        Assert.DoesNotContain(pools.UserSignals, s => s.Id == oldInvalid.Id);
        Assert.Contains(pools.UserSignals, s => s.Provider == "deezer" && s.Title == "Mixed Deezer 000");
    }

    [Fact]
    public async Task PlaylistTracks_MixedProviders_SecondaryQueryAddsOnlyValidYouTubeAndPreservesPrimary()
    {
        await using var db = NewDb();
        var user = NewUser("playlistmixed");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;
        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Mixed Playlist"
        };

        for (var i = 0; i < 70; i++)
        {
            playlist.Tracks.Add(PlaylistItem(
                "deezer",
                $"5385{i:D6}",
                $"Mixed Playlist Deezer {i:D3}",
                $"Mixed Playlist Artist D{i:D3}",
                nowUtc.AddMinutes(-i)));
        }

        for (var i = 0; i < 65; i++)
        {
            playlist.Tracks.Add(PlaylistItem(
                "unknown",
                $"unknown-{i:D4}",
                $"Mixed Playlist Unknown {i:D3}",
                $"Mixed Playlist Artist U{i:D3}",
                nowUtc.AddMinutes(-70 - i)));
        }

        for (var i = 0; i < 65; i++)
        {
            playlist.Tracks.Add(PlaylistItem(
                "youtube",
                $"bad!id!{i:D4}",
                $"Mixed Playlist Invalid {i:D3}",
                $"Mixed Playlist Artist I{i:D3}",
                nowUtc.AddMinutes(-135 - i)));
        }

        playlist.Tracks.Add(PlaylistItem("deezer", "999999999", "Old Playlist Deezer", "Old Playlist Deezer Artist", nowUtc.AddDays(-1)));
        playlist.Tracks.Add(PlaylistItem("unknown", "old-unknown", "Old Playlist Unknown", "Old Playlist Unknown Artist", nowUtc.AddDays(-1)));
        playlist.Tracks.Add(PlaylistItem("youtube", "bad!id!9999", "Old Playlist Invalid", "Old Playlist Invalid Artist", nowUtc.AddDays(-1)));
        playlist.Tracks.Add(PlaylistItem(" YouTube ", " ytMix000001 ", "Old Playlist Valid", "Old Playlist Valid Artist", nowUtc.AddDays(-2)));
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(201, pools.PlaylistTrackKeys.Count);
        Assert.Contains(
            YouTubeProvider.BuildCanonicalTrackKey("Old Playlist Valid Artist", "Old Playlist Valid"),
            pools.PlaylistTrackKeys);
        Assert.DoesNotContain(
            YouTubeProvider.BuildCanonicalTrackKey("Old Playlist Deezer Artist", "Old Playlist Deezer"),
            pools.PlaylistTrackKeys);
        Assert.DoesNotContain(
            YouTubeProvider.BuildCanonicalTrackKey("Old Playlist Unknown Artist", "Old Playlist Unknown"),
            pools.PlaylistTrackKeys);
        Assert.DoesNotContain(
            YouTubeProvider.BuildCanonicalTrackKey("Old Playlist Invalid Artist", "Old Playlist Invalid"),
            pools.PlaylistTrackKeys);
        Assert.Contains(
            YouTubeProvider.BuildCanonicalTrackKey("Mixed Playlist Artist D000", "Mixed Playlist Deezer 000"),
            pools.PlaylistTrackKeys);
    }

    [Fact]
    public async Task UserSignals_RefillDeduplicatesRowsReturnedByPrimaryAndSecondary()
    {
        await using var db = NewDb();
        var user = NewUser("signalsdedupe");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;

        for (var i = 0; i < 249; i++)
        {
            db.UserTrackSignals.Add(Signal(
                user.Id,
                "deezer",
                $"6385{i:D6}",
                $"Dedupe Deezer {i:D3}",
                $"Dedupe Artist {i:D3}",
                nowUtc.AddMinutes(-i - 1)));
        }

        var recentValid = Signal(
            user.Id, "youtube", "ytDup000001", "Recent Valid", "Recent Artist", nowUtc);
        var oldValid = Signal(
            user.Id, "youtube", "ytOld000001", "Old Valid", "Old Artist", nowUtc.AddDays(-1));
        db.UserTrackSignals.AddRange(recentValid, oldValid);
        await db.SaveChangesAsync();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(251, pools.UserSignals.Count);
        Assert.Equal(pools.UserSignals.Count, pools.UserSignals.Select(s => s.Id).Distinct().Count());
        Assert.Single(pools.UserSignals, s => s.Id == recentValid.Id);
        Assert.Single(pools.UserSignals, s => s.Id == oldValid.Id);
    }

    [Fact]
    public async Task TrackRadioPools_BelowLimit_PreservesMetadataOnlyAndPlayableItems()
    {
        await using var db = NewDb();
        var user = NewUser("belowlmit");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;

        db.UserTrackSignals.AddRange(
            Signal(user.Id, "deezer", "138545995", "Below Deezer", "Below Artist", nowUtc),
            Signal(user.Id, " YouTube ", " ytDup000001 ", "Below YouTube", "Below YT Artist", nowUtc.AddHours(-1)));

        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Below Limit"
        };
        playlist.Tracks.Add(PlaylistItem("deezer", "238545995", "Playlist Deezer", "Playlist Artist D", nowUtc));
        playlist.Tracks.Add(PlaylistItem(" YouTube ", " ytPls000001 ", "Playlist YouTube", "Playlist Artist Y", nowUtc.AddHours(-1)));
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(2, pools.UserSignals.Count);
        Assert.Contains(pools.UserSignals, s => s.Provider == "deezer");
        Assert.Contains(pools.UserSignals, s => s.ExternalId.Trim() == "ytDup000001");
        Assert.Equal(2, pools.PlaylistTrackKeys.Count);
        Assert.Contains(
            YouTubeProvider.BuildCanonicalTrackKey("Playlist Artist D", "Playlist Deezer"),
            pools.PlaylistTrackKeys);
        Assert.Contains(
            YouTubeProvider.BuildCanonicalTrackKey("Playlist Artist Y", "Playlist YouTube"),
            pools.PlaylistTrackKeys);
    }

    [Fact]
    public async Task TrackRadioPools_EmptyUser_ReturnsEmptyAndPreservesColdStartRanking()
    {
        await using var db = NewDb();
        var userId = Guid.NewGuid();

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, userId);

        Assert.Empty(pools.UserSignals);
        Assert.Empty(pools.PlaylistTrackKeys);

        var service = CreateService(db);
        var seed = Track("seedVid0001", "Seed Song", "Seed Artist");
        var candidate = Track("ytCold00001", "Cold Track", "Cold Artist");

        var ranked = service.RankTrackRadioCandidates(
            seed,
            [Candidate(candidate)],
            pools.UserSignals,
            pools.PlaylistTrackKeys);

        var single = Assert.Single(ranked);
        Assert.Equal("ytCold00001", single.Track.ExternalId);
    }

    [Fact]
    public async Task PlaylistPool_Ordering_UsesAddedAtUtcAndIdDescendingAndCapsPrimaryAt200()
    {
        await using var db = NewDb();
        var user = NewUser("playlistorder");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;
        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Ordering"
        };

        for (var i = 0; i < 199; i++)
        {
            playlist.Tracks.Add(PlaylistItem(
                "deezer",
                $"7385{i:D6}",
                $"Baseline Track {i:D3}",
                "Order Artist",
                nowUtc.AddHours(-1).AddSeconds(-i)));
        }

        var tieTime = nowUtc.AddHours(-2);
        var tieA = PlaylistItem("deezer", "tie-a", "Tie Track A", "Tie Artist A", tieTime);
        var tieB = PlaylistItem("deezer", "tie-b", "Tie Track B", "Tie Artist B", tieTime);
        playlist.Tracks.Add(tieA);
        playlist.Tracks.Add(tieB);
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        Assert.True(tieB.Id > tieA.Id);

        var pools = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(200, pools.PlaylistTrackKeys.Count);
        Assert.Contains(
            YouTubeProvider.BuildCanonicalTrackKey("Tie Artist B", "Tie Track B"),
            pools.PlaylistTrackKeys);
        Assert.DoesNotContain(
            YouTubeProvider.BuildCanonicalTrackKey("Tie Artist A", "Tie Track A"),
            pools.PlaylistTrackKeys);
        for (var i = 0; i < 199; i++)
        {
            Assert.Contains(
                YouTubeProvider.BuildCanonicalTrackKey("Order Artist", $"Baseline Track {i:D3}"),
                pools.PlaylistTrackKeys);
        }
    }

    [Fact]
    public async Task UserSignals_MoreThan250ValidYouTubeSignals_RefillRespectsLimitAndSelectsByTimestampThenIdDescending()
    {
        await using var db = NewDb();
        var user = NewUser("signaloverflow");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;
        var youtubeNewerTime = nowUtc.AddHours(-1);
        var youtubeTieTime = nowUtc.AddHours(-2);

        var metadataSignals = new List<UserTrackSignal>();
        for (var i = 0; i < 5; i++)
        {
            var metadata = Signal(
                user.Id,
                "deezer",
                $"meta-{i:D5}",
                $"Metadata Signal {i:D2}",
                $"Metadata Artist {i:D2}",
                nowUtc.AddMinutes(-i));
            metadataSignals.Add(metadata);
            db.UserTrackSignals.Add(metadata);
        }

        var youtubeSignals = new List<UserTrackSignal>();
        for (var i = 0; i < 5; i++)
        {
            var youtube = Signal(
                user.Id,
                " YouTube ",
                $" ytNew{i:D6} ",
                $"Newer YouTube Signal {i:D2}",
                $"Newer YouTube Artist {i:D2}",
                youtubeNewerTime);
            youtubeSignals.Add(youtube);
            db.UserTrackSignals.Add(youtube);
        }

        for (var i = 0; i < 255; i++)
        {
            var youtube = Signal(
                user.Id,
                " YouTube ",
                $" ytSig{i:D6} ",
                $"YouTube Signal {i:D3}",
                $"YouTube Artist {i:D3}",
                youtubeTieTime);
            youtubeSignals.Add(youtube);
            db.UserTrackSignals.Add(youtube);
        }

        await db.SaveChangesAsync();

        var orderedYoutube = youtubeSignals
            .OrderByDescending(s => s.LastInteractedAtUtc)
            .ThenByDescending(s => s.Id)
            .ToList();
        var expectedYoutubeIds = orderedYoutube
            .Take(RecommendationEndpoints.TrackRadioSignalPoolLimit)
            .Select(s => s.Id)
            .ToList();
        var excludedYoutubeIds = orderedYoutube
            .Skip(RecommendationEndpoints.TrackRadioSignalPoolLimit)
            .Select(s => s.Id)
            .ToList();

        var firstLoad = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);
        var secondLoad = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(255, firstLoad.UserSignals.Count);
        Assert.Equal(
            firstLoad.UserSignals.Select(s => s.Id).ToList(),
            secondLoad.UserSignals.Select(s => s.Id).ToList());
        Assert.Equal(
            firstLoad.UserSignals.Count,
            firstLoad.UserSignals.Select(s => s.Id).Distinct().Count());

        Assert.Equal(5, firstLoad.UserSignals.Count(s => s.Provider == "deezer"));
        Assert.All(metadataSignals, expected =>
            Assert.Single(firstLoad.UserSignals, s => s.Id == expected.Id));

        var actualYoutube = firstLoad.UserSignals
            .Where(s => s.Provider.Trim().Equals("youtube", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(RecommendationEndpoints.TrackRadioSignalPoolLimit, actualYoutube.Count);
        Assert.Equal(expectedYoutubeIds.ToHashSet(), actualYoutube.Select(s => s.Id).ToHashSet());
        Assert.Equal(
            youtubeSignals
                .Where(s => s.LastInteractedAtUtc == youtubeNewerTime)
                .Select(s => s.Id)
                .ToHashSet(),
            actualYoutube.Where(s => s.LastInteractedAtUtc == youtubeNewerTime).Select(s => s.Id).ToHashSet());
        Assert.All(excludedYoutubeIds, id => Assert.DoesNotContain(firstLoad.UserSignals, s => s.Id == id));

        Assert.All(firstLoad.UserSignals.Take(5), s => Assert.Equal("deezer", s.Provider));
        Assert.Equal(
            expectedYoutubeIds.Take(245),
            firstLoad.UserSignals.Skip(5).Take(245).Select(s => s.Id));
        Assert.Equal(
            expectedYoutubeIds.Skip(245),
            firstLoad.UserSignals.Skip(250).Select(s => s.Id));
    }

    [Fact]
    public async Task PlaylistPool_MoreThan200ValidYouTubeTracks_RefillRespectsLimitAndSelectsByAddedAtThenIdDescending()
    {
        await using var db = NewDb();
        var user = NewUser("playlistoverflow");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;
        var youtubeTieTime = nowUtc.AddHours(-1);
        var youtubeOlderTime = nowUtc.AddHours(-2);
        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Playlist Overflow"
        };

        var metadataTracks = new List<PlaylistTrack>();
        for (var i = 0; i < 5; i++)
        {
            var metadata = PlaylistItem(
                "deezer",
                $"meta-{i:D5}",
                $"Metadata Playlist Track {i:D2}",
                $"Metadata Playlist Artist {i:D2}",
                nowUtc.AddMinutes(-i));
            metadataTracks.Add(metadata);
            playlist.Tracks.Add(metadata);
        }

        var tiedYoutubeTracks = new List<PlaylistTrack>();
        for (var i = 0; i < 205; i++)
        {
            var youtube = PlaylistItem(
                " YouTube ",
                $" ytPls{i:D6} ",
                $"Tied Playlist Track {i:D3}",
                $"Tied Playlist Artist {i:D3}",
                youtubeTieTime);
            tiedYoutubeTracks.Add(youtube);
            playlist.Tracks.Add(youtube);
        }

        var olderYoutubeTracks = new List<PlaylistTrack>();
        for (var i = 0; i < 5; i++)
        {
            var youtube = PlaylistItem(
                "youtube",
                $"ytOld{i:D6}",
                $"Older Playlist Track {i:D2}",
                $"Older Playlist Artist {i:D2}",
                youtubeOlderTime);
            olderYoutubeTracks.Add(youtube);
            playlist.Tracks.Add(youtube);
        }

        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var selectedYoutubeTracks = tiedYoutubeTracks
            .Concat(olderYoutubeTracks)
            .OrderByDescending(t => t.AddedAtUtc)
            .ThenByDescending(t => t.Id)
            .Take(RecommendationEndpoints.TrackRadioPlaylistPoolLimit)
            .ToList();
        Assert.Equal(RecommendationEndpoints.TrackRadioPlaylistPoolLimit, selectedYoutubeTracks.Count);
        Assert.All(selectedYoutubeTracks, t => Assert.Equal(youtubeTieTime, t.AddedAtUtc));
        Assert.Equal(
            tiedYoutubeTracks.OrderByDescending(t => t.Id).Take(200).Select(t => t.Id),
            selectedYoutubeTracks.Select(t => t.Id));

        var expectedKeys = metadataTracks
            .Concat(selectedYoutubeTracks)
            .Select(t => YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var firstLoad = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);
        var secondLoad = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(205, firstLoad.PlaylistTrackKeys.Count);
        Assert.True(expectedKeys.SetEquals(firstLoad.PlaylistTrackKeys));
        Assert.True(expectedKeys.SetEquals(secondLoad.PlaylistTrackKeys));
        Assert.All(metadataTracks, track =>
            Assert.Contains(
                YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title),
                firstLoad.PlaylistTrackKeys));
        Assert.All(olderYoutubeTracks, track =>
            Assert.DoesNotContain(
                YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title),
                firstLoad.PlaylistTrackKeys));
        Assert.All(tiedYoutubeTracks.OrderBy(t => t.Id).Take(5), track =>
            Assert.DoesNotContain(
                YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title),
                firstLoad.PlaylistTrackKeys));
    }

    [Fact]
    public async Task PlaylistPool_OverlappingPrimaryAndSecondary_RefillDeduplicatesByIdBeforeKeyProjection()
    {
        await using var db = NewDb();
        var user = NewUser("playlistdedupe");
        db.Users.Add(user);
        var nowUtc = DateTime.UtcNow;
        var playlist = new Playlist
        {
            UserId = user.Id,
            Name = "Overlapping Playlist"
        };

        var overlappingYoutube = PlaylistItem(
            " YouTube ",
            " ytDedup0001 ",
            "Overlapping Track",
            "Overlapping Artist",
            nowUtc);
        playlist.Tracks.Add(overlappingYoutube);

        var metadataTracks = new List<PlaylistTrack>();
        for (var i = 0; i < 199; i++)
        {
            var metadata = PlaylistItem(
                "deezer",
                $"dedupe{i:D5}",
                $"Dedupe Metadata Track {i:D3}",
                $"Dedupe Metadata Artist {i:D3}",
                nowUtc.AddMinutes(-i - 1));
            metadataTracks.Add(metadata);
            playlist.Tracks.Add(metadata);
        }

        var olderYoutube = PlaylistItem(
            "youtube",
            "ytDedup0002",
            "Older Track",
            "Older Artist",
            nowUtc.AddDays(-1));
        playlist.Tracks.Add(olderYoutube);
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var expectedKeys = metadataTracks
            .Append(overlappingYoutube)
            .Append(olderYoutube)
            .Select(t => YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var firstLoad = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);
        var secondLoad = await RecommendationEndpoints.LoadTrackRadioAffinityPoolsAsync(db, user.Id);

        Assert.Equal(201, firstLoad.PlaylistTrackKeys.Count);
        Assert.True(expectedKeys.SetEquals(firstLoad.PlaylistTrackKeys));
        Assert.True(expectedKeys.SetEquals(secondLoad.PlaylistTrackKeys));
        Assert.Contains(
            YouTubeProvider.BuildCanonicalTrackKey(overlappingYoutube.Artist, overlappingYoutube.Title),
            firstLoad.PlaylistTrackKeys);
        Assert.Contains(
            YouTubeProvider.BuildCanonicalTrackKey(olderYoutube.Artist, olderYoutube.Title),
            firstLoad.PlaylistTrackKeys);
        Assert.All(metadataTracks, track =>
            Assert.Contains(
                YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title),
                firstLoad.PlaylistTrackKeys));
    }

    [Fact]
    public void TrackRadioPoolQueries_Npgsql_UseRegexFilterAndLimit()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=test;Username=test;Password=test")
            .Options;
        using var db = new ListenDbContext(options);
        var userId = Guid.NewGuid();

        var signalSql = RecommendationEndpoints
            .BuildTrackRadioSignalPoolQuery(db, userId, playableYouTubeOnly: true)
            .ToQueryString();
        var playlistSql = RecommendationEndpoints
            .BuildTrackRadioPlaylistPoolQuery(db, userId, playableYouTubeOnly: true)
            .ToQueryString();

        foreach (var sql in new[] { signalSql, playlistSql })
        {
            Assert.Contains("'youtube'", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("lower(btrim(", sql, StringComparison.Ordinal);
            Assert.Contains("~", sql, StringComparison.Ordinal);
            Assert.Contains("[A-Za-z0-9_-]{11}", sql, StringComparison.Ordinal);
            Assert.Contains("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Matches(
            "ORDER BY [A-Za-z0-9_]+\\.\"LastInteractedAtUtc\" DESC, [A-Za-z0-9_]+\\.\"Id\" DESC",
            signalSql);
        Assert.Contains("-- @p='250'", signalSql, StringComparison.Ordinal);
        Assert.Contains("LIMIT @p", signalSql, StringComparison.Ordinal);

        Assert.Matches(
            "ORDER BY [A-Za-z0-9_]+\\.\"AddedAtUtc\" DESC, [A-Za-z0-9_]+\\.\"Id\" DESC",
            playlistSql);
        Assert.Contains("-- @p='200'", playlistSql, StringComparison.Ordinal);
        Assert.Contains("LIMIT @p", playlistSql, StringComparison.Ordinal);
    }
}
