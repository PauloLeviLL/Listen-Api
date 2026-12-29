using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Listen.Api.Tests;

public sealed class CatalogRepositoryServiceTests
{
    [Fact]
    public async Task PersistsSeveralTracksForTheSameNewArtistAndAlbumWithSharedRelationships()
    {
        await using var db = NewDb();
        var service = new CatalogRepositoryService(db);

        await service.PersistRankedCandidatesAsync(
        [
            Candidate("Song One", "New Artist", "New Album", "video000001"),
            Candidate("Song Two", "New Artist", "New Album", "video000002"),
            Candidate("Song Three", "New Artist", "New Album", "video000003")
        ]);

        Assert.Equal(1, await db.CatalogArtists.CountAsync());
        Assert.Equal(1, await db.CatalogAlbums.CountAsync());
        Assert.Equal(3, await db.CatalogTrackItems.CountAsync());
        Assert.Equal(3, await db.CatalogTrackSources.CountAsync());

        var tracks = await db.CatalogTrackItems.Include(track => track.Artist).Include(track => track.Album).ToListAsync();
        Assert.All(tracks, track => Assert.Equal(tracks[0].ArtistId, track.ArtistId));
        Assert.All(tracks, track => Assert.Equal(tracks[0].AlbumId, track.AlbumId));
        Assert.All(tracks, track => Assert.Equal(tracks[0].Artist.Id, track.Album!.ArtistId));

        var sources = await db.CatalogTrackSources.Include(source => source.Track).ToListAsync();
        Assert.All(sources, source => Assert.Equal(source.TrackId, source.Track.Id));
        Assert.Equal(3, sources.Select(source => source.ProviderTrackId).Distinct().Count());
    }

    [Fact]
    public async Task PersistsCanonicalSearchNormalizedNameWithoutChangingLegacyNormalizedName()
    {
        await using var db = NewDb();
        var service = new CatalogRepositoryService(db);

        await service.PersistRankedCandidatesAsync(
        [
            Candidate("Halo", "  Beyoncé  ", "Album One", "video000021"),
            Candidate("Highway to Hell", "AC/DC", "Album Two", "video000022")
        ]);

        var artists = await db.CatalogArtists.ToListAsync();
        var beyonce = Assert.Single(artists, artist => artist.Name == "Beyoncé");
        Assert.Equal("beyoncé", beyonce.NormalizedName);
        Assert.Equal("beyonce", beyonce.SearchNormalizedName);

        var acdc = Assert.Single(artists, artist => artist.Name == "AC/DC");
        Assert.Equal("ac/dc", acdc.NormalizedName);
        Assert.Equal("ac dc", acdc.SearchNormalizedName);

        var found = await service.SearchCatalogArtistsAsync("BEYONCE");
        Assert.Equal($"catalog-artist-{beyonce.Id:N}", Assert.Single(found).Id);
    }

    [Fact]
    public async Task PersistCorrectsStaleSearchNormalizedNameWithoutChangingLegacyNormalizedName()
    {
        await using var db = NewDb();
        var beyonce = new CatalogArtist
        {
            Name = "Beyoncé",
            NormalizedName = "beyoncé",
            SearchNormalizedName = "beyonce wrong"
        };
        var acdc = new CatalogArtist
        {
            Name = "AC/DC",
            NormalizedName = "ac/dc",
            SearchNormalizedName = string.Empty
        };
        db.CatalogArtists.AddRange(beyonce, acdc);
        await db.SaveChangesAsync();
        var service = new CatalogRepositoryService(db);

        await service.PersistRankedCandidatesAsync(
        [
            Candidate("Halo", "Beyoncé", "Album One", "video000031"),
            Candidate("Highway to Hell", "AC/DC", "Album Two", "video000032")
        ]);

        Assert.Equal(2, await db.CatalogArtists.CountAsync());
        var reloadedBeyonce = await db.CatalogArtists.AsNoTracking().SingleAsync(artist => artist.Id == beyonce.Id);
        Assert.Equal("beyonce", reloadedBeyonce.SearchNormalizedName);
        Assert.Equal("beyoncé", reloadedBeyonce.NormalizedName);
        var reloadedAcdc = await db.CatalogArtists.AsNoTracking().SingleAsync(artist => artist.Id == acdc.Id);
        Assert.Equal("ac dc", reloadedAcdc.SearchNormalizedName);
        Assert.Equal("ac/dc", reloadedAcdc.NormalizedName);
    }

    [Fact]
    public async Task PersistReusesLegacyCanonicalTrackForSameNonLatinIdentity()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var legacyKey = YouTubeProvider.BuildLegacyCanonicalTrackKey("Кино", "Песня");
        Assert.Equal("::", legacyKey);
        var legacyTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Песня",
            CanonicalKey = legacyKey,
            DurationSeconds = 200
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(legacyTrack);
        await db.SaveChangesAsync();
        var legacyTrackId = legacyTrack.Id;

        var service = new CatalogRepositoryService(db);
        var candidate = Candidate("Песня", "Кино", "Альбом", "videoLegacy01");
        Assert.Equal("кино::песня", candidate.CanonicalKey);
        await service.PersistRankedCandidatesAsync([candidate]);

        var track = Assert.Single(await db.CatalogTrackItems.Include(item => item.Artist).AsNoTracking().ToListAsync());
        Assert.Equal(legacyTrackId, track.Id);
        Assert.Equal(legacyKey, track.CanonicalKey);
        Assert.Equal("Кино", track.Artist.Name);
        var source = await db.CatalogTrackSources.AsNoTracking().SingleAsync();
        Assert.Equal(legacyTrackId, source.TrackId);
        Assert.Equal("videoLegacy01", source.ProviderTrackId);
    }

    [Fact]
    public async Task PersistReusesLegacyTrackWhenCandidateCarriesLegacyKey()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var legacyTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(legacyTrack);
        await db.SaveChangesAsync();
        var legacyTrackId = legacyTrack.Id;

        var service = new CatalogRepositoryService(db);
        var candidate = Candidate("Песня", "Кино", "Альбом", "videoLegacy02") with
        {
            CanonicalKey = "::"
        };
        await service.PersistRankedCandidatesAsync([candidate]);

        var track = Assert.Single(await db.CatalogTrackItems.AsNoTracking().ToListAsync());
        Assert.Equal(legacyTrackId, track.Id);
        Assert.Equal("::", track.CanonicalKey);
        var source = await db.CatalogTrackSources.AsNoTracking().SingleAsync();
        Assert.Equal(legacyTrackId, source.TrackId);
    }

    [Fact]
    public async Task PersistDoesNotAttachLegacyRequestedCandidateToCollidingTrackOfDifferentArtist()
    {
        await using var db = NewDb();
        var kino = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var legacyTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        db.CatalogArtists.Add(kino);
        db.CatalogTrackItems.Add(legacyTrack);
        await db.SaveChangesAsync();
        var legacyTrackId = legacyTrack.Id;

        var service = new CatalogRepositoryService(db);
        var collidingCandidate = Candidate("Владивосток", "Мумий Тролль", "Альбом", "videoMumiy02") with
        {
            CanonicalKey = "::"
        };
        await service.PersistRankedCandidatesAsync([collidingCandidate]);

        var tracks = await db.CatalogTrackItems
            .Include(track => track.Artist)
            .AsNoTracking()
            .ToListAsync();
        Assert.Equal(2, tracks.Count);
        var preserved = Assert.Single(tracks, track => track.Id == legacyTrackId);
        Assert.Equal("::", preserved.CanonicalKey);
        Assert.Equal("Песня", preserved.Title);
        var created = Assert.Single(tracks, track => track.Id != legacyTrackId);
        Assert.Equal("мумии тролль::владивосток", created.CanonicalKey);
        Assert.Equal("Владивосток", created.Title);
        Assert.Equal("Мумий Тролль", created.Artist.Name);
        var source = await db.CatalogTrackSources.AsNoTracking().SingleAsync();
        Assert.Equal(created.Id, source.TrackId);
    }

    [Fact]
    public async Task PersistDoesNotDuplicateTrackWhenBatchContainsCurrentAndLegacyRepresentations()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var legacyTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(legacyTrack);
        await db.SaveChangesAsync();
        var legacyTrackId = legacyTrack.Id;

        var service = new CatalogRepositoryService(db);
        var currentCandidate = Candidate("Песня", "Кино", "Альбом", "videoDual01");
        var legacyCandidate = Candidate("Песня", "Кино", "Альбом", "videoDual02") with
        {
            CanonicalKey = "::"
        };
        await service.PersistRankedCandidatesAsync([currentCandidate, legacyCandidate]);

        var track = Assert.Single(await db.CatalogTrackItems.AsNoTracking().ToListAsync());
        Assert.Equal(legacyTrackId, track.Id);
        Assert.Equal("::", track.CanonicalKey);
        var sources = await db.CatalogTrackSources.AsNoTracking().ToListAsync();
        Assert.Equal(2, sources.Count);
        Assert.All(sources, source => Assert.Equal(legacyTrackId, source.TrackId));
    }

    [Fact]
    public async Task PersistDoesNotAttachDifferentNonLatinTrackToCollidingLegacyKey()
    {
        await using var db = NewDb();
        var kino = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var legacyTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        db.CatalogArtists.Add(kino);
        db.CatalogTrackItems.Add(legacyTrack);
        await db.SaveChangesAsync();
        var legacyTrackId = legacyTrack.Id;

        var service = new CatalogRepositoryService(db);
        var candidate = Candidate("Владивосток", "Мумий Тролль", "Альбом", "videoMumiy01");
        Assert.Equal("::", YouTubeProvider.BuildLegacyCanonicalTrackKey("Мумий Тролль", "Владивосток"));
        Assert.Equal("мумии тролль::владивосток", candidate.CanonicalKey);
        await service.PersistRankedCandidatesAsync([candidate]);

        var tracks = await db.CatalogTrackItems
            .Include(track => track.Artist)
            .AsNoTracking()
            .ToListAsync();
        Assert.Equal(2, tracks.Count);
        var preserved = Assert.Single(tracks, track => track.Id == legacyTrackId);
        Assert.Equal("::", preserved.CanonicalKey);
        Assert.Equal("Песня", preserved.Title);
        var created = Assert.Single(tracks, track => track.Id != legacyTrackId);
        Assert.Equal("мумии тролль::владивосток", created.CanonicalKey);
        Assert.Equal("Владивосток", created.Title);
        Assert.Equal("Мумий Тролль", created.Artist.Name);
        var source = await db.CatalogTrackSources.AsNoTracking().SingleAsync();
        Assert.Equal(created.Id, source.TrackId);
    }

    [Fact]
    public async Task PersistPrefersExistingCurrentKeyRepresentationOverLegacyRow()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var legacyTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 190
        };
        var currentTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Песня",
            CanonicalKey = "кино::песня",
            DurationSeconds = 205
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.AddRange(legacyTrack, currentTrack);
        await db.SaveChangesAsync();
        var legacyId = legacyTrack.Id;
        var currentId = currentTrack.Id;

        var service = new CatalogRepositoryService(db);
        await service.PersistRankedCandidatesAsync([Candidate("Песня", "Кино", "Альбом", "videoDual01")]);

        var tracks = await db.CatalogTrackItems.AsNoTracking().ToListAsync();
        Assert.Equal(2, tracks.Count);
        Assert.Equal("::", Assert.Single(tracks, track => track.Id == legacyId).CanonicalKey);
        var current = Assert.Single(tracks, track => track.Id == currentId);
        Assert.Equal("кино::песня", current.CanonicalKey);
        var source = await db.CatalogTrackSources.AsNoTracking().SingleAsync();
        Assert.Equal(currentId, source.TrackId);
    }

    [Fact]
    public async Task PersistsDifferentArtistsAndAlbumsInTheSameBatch()
    {
        await using var db = NewDb();
        var service = new CatalogRepositoryService(db);

        await service.PersistRankedCandidatesAsync(
        [
            Candidate("Song One", "Artist One", "Album One", "video000011"),
            Candidate("Song Two", "Artist One", "Album Two", "video000012"),
            Candidate("Song Three", "Artist Two", "Album Three", "video000013")
        ]);

        Assert.Equal(2, await db.CatalogArtists.CountAsync());
        Assert.Equal(3, await db.CatalogAlbums.CountAsync());
        Assert.Equal(3, await db.CatalogTrackItems.CountAsync());
        Assert.Equal(3, await db.CatalogTrackSources.CountAsync());
        Assert.All(await db.CatalogTrackItems.Include(track => track.Album).ToListAsync(),
            track => Assert.Equal(track.ArtistId, track.Album!.ArtistId));
    }

    [Fact]
    public async Task DuplicateSourceInOneBatchIsPersistedOnceAndLaterCallUpdatesIt()
    {
        await using var db = NewDb();
        var service = new CatalogRepositoryService(db);
        var first = Candidate("Original Title", "Source Artist", "Source Album", "shared00001");
        var duplicateSource = Candidate("Different Title", "Other Artist", "Other Album", "shared00001");

        await service.PersistRankedCandidatesAsync([first, duplicateSource]);

        Assert.Equal(1, await db.CatalogTrackSources.CountAsync());
        Assert.Equal(1, await db.CatalogTrackItems.CountAsync());
        var source = await db.CatalogTrackSources.Include(item => item.Track).SingleAsync();
        Assert.Equal("Original Title", source.Track.Title);

        await service.PersistRankedCandidatesAsync(
        [first with { AuthenticityScore = first.AuthenticityScore + 10 }]);

        Assert.Equal(1, await db.CatalogTrackSources.CountAsync());
        Assert.Equal(first.AuthenticityScore + 10, source.AuthenticityScore);
    }

    [Fact]
    public async Task RetriesOnlyKnownCatalogUniqueViolationAfterClearingFailedTrackingState()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new FailOnceDbContext(options,
            PostgresErrorCodes.UniqueViolation, "IX_CatalogArtists_NormalizedName");
        var service = new CatalogRepositoryService(db);

        await service.PersistRankedCandidatesAsync(
        [
            Candidate("Song One", "Concurrent Artist", "Concurrent Album", "retry000001"),
            Candidate("Song Two", "Concurrent Artist", "Concurrent Album", "retry000002")
        ]);

        Assert.Equal(2, db.SaveChangesCalls);
        Assert.Equal(1, await db.CatalogArtists.CountAsync());
        Assert.Equal(1, await db.CatalogAlbums.CountAsync());
        Assert.Equal(2, await db.CatalogTrackItems.CountAsync());
    }

    [Fact]
    public async Task DoesNotRetryOrLeaveTrackedChangesForOtherDatabaseErrors()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new FailOnceDbContext(options, "40001", "IX_CatalogArtists_NormalizedName");
        var service = new CatalogRepositoryService(db);

        await Assert.ThrowsAsync<DbUpdateException>(() => service.PersistRankedCandidatesAsync(
            [Candidate("Song", "Artist", "Album", "error000001")]));

        Assert.Equal(1, db.SaveChangesCalls);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void PersistenceFailureLogIncludesSafePostgresDiagnosticsWithoutDatabaseDetails()
    {
        var logger = new CapturingLogger();
        var postgresException = PostgresFailure("23505", "IX_CatalogArtists_NormalizedName", "sensitive row contents");
        var exception = new DbUpdateException("database error", postgresException);

        CatalogPersistenceDiagnostics.LogFailure(logger, exception);

        var message = Assert.Single(logger.Messages);
        Assert.Contains("errorType=DbUpdateException", message, StringComparison.Ordinal);
        Assert.Contains("sqlState=23505", message, StringComparison.Ordinal);
        Assert.Contains("constraint=IX_CatalogArtists_NormalizedName", message, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive row contents", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeezerExclusiveTrack_IsPersistedWithMetadataAndNormalizedSource_AndNotReturnedAsPlayableCache()
    {
        await using var db = NewDb();
        var service = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        var deezerTrack = new YouTubeCatalogTrack(
            " Deezer ",
            " 138545995 ",
            "Motion Picture Soundtrack",
            "Radiohead",
            "Kid A",
            200,
            "https://img.test/kida-xl.jpg",
            string.Empty);
        var deezerCandidate = new RankedCandidate(
            deezerTrack,
            OfficialTrustLevel.HighConfidence,
            0,
            20,
            YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Motion Picture Soundtrack"),
            string.Empty,
            "Radiohead",
            190);

        await service.PersistRankedCandidatesAsync([deezerCandidate]);

        var storedTrack = await db.CatalogTrackItems.Include(t => t.Artist).Include(t => t.Album).SingleAsync();
        Assert.Equal("Motion Picture Soundtrack", storedTrack.Title);
        Assert.Equal("Radiohead", storedTrack.Artist.Name);
        Assert.Equal("Kid A", storedTrack.Album?.Title);
        Assert.Equal("https://img.test/kida-xl.jpg", storedTrack.CoverUrl);

        var storedSource = await db.CatalogTrackSources.SingleAsync();
        Assert.Equal("deezer", storedSource.Provider);
        Assert.Equal("138545995", storedSource.ProviderTrackId);

        var playableCache = await service.GetCachedRankedTracksAsync("Radiohead", "https://api.test", ranker, limit: 10);
        Assert.Empty(playableCache);
    }

    [Fact]
    public async Task LaterYouTubeDiscovery_LinksToExistingDeezerTrack_PreservesAlbumAndCover_AndCoexistsWithDeezerSource()
    {
        await using var db = NewDb();
        var service = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        var deezerCandidate = new RankedCandidate(
            new YouTubeCatalogTrack(
                "deezer",
                "138545995",
                "Creep",
                "Radiohead",
                "Pablo Honey",
                238,
                "https://img.test/pablo-honey-xl.jpg",
                string.Empty),
            OfficialTrustLevel.HighConfidence,
            0,
            20,
            YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
            string.Empty,
            "Radiohead",
            190);

        await service.PersistRankedCandidatesAsync([deezerCandidate]);
        var originalTrackId = (await db.CatalogTrackItems.SingleAsync()).Id;

        var youtubeCandidate = new RankedCandidate(
            new YouTubeCatalogTrack(
                " YouTube ",
                " XFkzRNyygfk ",
                "Creep",
                "Radiohead",
                string.Empty,
                239,
                string.Empty,
                "https://api.test/api/catalog/stream/XFkzRNyygfk"),
            OfficialTrustLevel.ConfirmedOfficial,
            110,
            50,
            YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
            "UC_radiohead",
            "Radiohead - Topic",
            190);

        await service.PersistRankedCandidatesAsync([youtubeCandidate]);

        var trackItem = await db.CatalogTrackItems
            .Include(t => t.Album)
            .Include(t => t.Sources)
            .SingleAsync();
        Assert.Equal(originalTrackId, trackItem.Id);
        Assert.Equal("Pablo Honey", trackItem.Album?.Title);
        Assert.Equal("https://img.test/pablo-honey-xl.jpg", trackItem.CoverUrl);
        Assert.Equal(2, trackItem.Sources.Count);
        Assert.Contains(trackItem.Sources, s => s.Provider == "deezer" && s.ProviderTrackId == "138545995");
        Assert.Contains(trackItem.Sources, s => s.Provider == "youtube" && s.ProviderTrackId == "XFkzRNyygfk");

        var cached = await service.GetCachedRankedTracksAsync("Radiohead Creep", "https://api.test/", ranker, limit: 10);
        var match = Assert.Single(cached);
        Assert.Equal("youtube", match.Track.Provider);
        Assert.Equal("XFkzRNyygfk", match.Track.ExternalId);
        Assert.Equal("Pablo Honey", match.Track.Album);
        Assert.Equal("https://img.test/pablo-honey-xl.jpg", match.Track.ArtworkUrl);
        Assert.Equal("https://api.test/api/catalog/stream/XFkzRNyygfk", match.Track.StreamUrl);
    }

    [Fact]
    public async Task PersistMergesLegacyEquivalentSourcesIntoCanonicalRowPreservingMetadataAndDeezer()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        var track = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Creep",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
            DurationSeconds = 238
        };
        var legacy = new CatalogTrackSource
        {
            Track = track,
            Provider = " YouTube ",
            ProviderTrackId = " XFkzRNyygfk ",
            ChannelId = "UClegacy",
            ChannelTitle = "Legacy Radiohead - Topic",
            TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
            AuthenticityScore = 95,
            PopularityScore = 80,
            LastVerifiedAtUtc = DateTime.UtcNow.AddDays(-2)
        };
        var exact = new CatalogTrackSource
        {
            Track = track,
            Provider = "youtube",
            ProviderTrackId = "XFkzRNyygfk",
            ChannelId = string.Empty,
            ChannelTitle = string.Empty,
            TrustLevel = OfficialTrustLevel.HighConfidence,
            AuthenticityScore = 60,
            PopularityScore = 50,
            LastVerifiedAtUtc = DateTime.UtcNow.AddDays(-1)
        };
        var deezer = new CatalogTrackSource
        {
            Track = track,
            Provider = "deezer",
            ProviderTrackId = "138545995",
            ChannelId = "dz-legacy",
            ChannelTitle = "Deezer Radiohead",
            TrustLevel = OfficialTrustLevel.HighConfidence,
            AuthenticityScore = 70,
            PopularityScore = 65
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(track);
        db.CatalogTrackSources.AddRange(legacy, exact, deezer);
        await db.SaveChangesAsync();

        var service = new CatalogRepositoryService(db);
        await service.PersistRankedCandidatesAsync(
        [
            new RankedCandidate(
                new YouTubeCatalogTrack(
                    "youtube",
                    "XFkzRNyygfk",
                    "Creep",
                    "Radiohead",
                    "Pablo Honey",
                    239,
                    string.Empty,
                    string.Empty),
                OfficialTrustLevel.HighConfidence,
                40,
                30,
                YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
                "UCincoming",
                "Incoming Radiohead - Topic")
        ]);

        db.ChangeTracker.Clear();
        var sources = await db.CatalogTrackSources.AsNoTracking().ToListAsync();
        Assert.Equal(2, sources.Count);
        var youtube = Assert.Single(sources, source => source.Provider == "youtube" && source.ProviderTrackId == "XFkzRNyygfk");
        Assert.Equal(track.Id, youtube.TrackId);
        Assert.Equal(OfficialTrustLevel.ConfirmedOfficial, youtube.TrustLevel);
        Assert.Equal(95, youtube.AuthenticityScore);
        Assert.Equal(80, youtube.PopularityScore);
        Assert.Equal("UClegacy", youtube.ChannelId);
        Assert.Equal("Legacy Radiohead - Topic", youtube.ChannelTitle);

        var preservedDeezer = Assert.Single(sources, source => source.Provider == "deezer" && source.ProviderTrackId == "138545995");
        Assert.Equal(track.Id, preservedDeezer.TrackId);
        Assert.Equal("dz-legacy", preservedDeezer.ChannelId);
        Assert.Equal("Deezer Radiohead", preservedDeezer.ChannelTitle);
        Assert.Equal(70, preservedDeezer.AuthenticityScore);
    }

    [Fact]
    public async Task PersistMergesLegacyOnlyEquivalentSourcesIntoNormalizedCanonicalRow()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        var track = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Creep",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
            DurationSeconds = 238
        };
        var firstLegacy = new CatalogTrackSource
        {
            Track = track,
            Provider = " YouTube ",
            ProviderTrackId = " XFkzRNyygfk ",
            ChannelId = "UCfirst",
            ChannelTitle = "First Legacy",
            TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
            AuthenticityScore = 99,
            PopularityScore = 90
        };
        var secondLegacy = new CatalogTrackSource
        {
            Track = track,
            Provider = "YouTube",
            ProviderTrackId = "XFkzRNyygfk",
            ChannelId = "UCsecond",
            ChannelTitle = "Second Legacy",
            TrustLevel = OfficialTrustLevel.HighConfidence,
            AuthenticityScore = 55,
            PopularityScore = 45
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(track);
        db.CatalogTrackSources.AddRange(firstLegacy, secondLegacy);
        await db.SaveChangesAsync();

        var service = new CatalogRepositoryService(db);
        await service.PersistRankedCandidatesAsync(
        [
            new RankedCandidate(
                new YouTubeCatalogTrack(
                    "youtube",
                    "XFkzRNyygfk",
                    "Creep",
                    "Radiohead",
                    "Pablo Honey",
                    238,
                    string.Empty,
                    string.Empty),
                OfficialTrustLevel.HighConfidence,
                20,
                10,
                YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Creep"),
                "UCincoming",
                "Incoming")
        ]);

        db.ChangeTracker.Clear();
        var source = Assert.Single(await db.CatalogTrackSources.AsNoTracking().ToListAsync());
        Assert.Equal(track.Id, source.TrackId);
        Assert.Equal("youtube", source.Provider);
        Assert.Equal("XFkzRNyygfk", source.ProviderTrackId);
        Assert.Equal(OfficialTrustLevel.ConfirmedOfficial, source.TrustLevel);
        Assert.Equal(99, source.AuthenticityScore);
        Assert.Equal(90, source.PopularityScore);
        Assert.Equal("UCfirst", source.ChannelId);
        Assert.Equal("First Legacy", source.ChannelTitle);
    }

    [Fact]
    public async Task GetCachedRankedTracksAsync_SkipsInvalidElevenCharIdsBeyondCandidatePoolLimit()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        var invalidTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Invalid Source",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Invalid Source"),
            DurationSeconds = 200
        };
        var validTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Pyramid Song",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Radiohead", "Pyramid Song"),
            DurationSeconds = 289
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.AddRange(invalidTrack, validTrack);

        for (var i = 0; i < 60; i++)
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

        db.CatalogTrackSources.Add(new CatalogTrackSource
        {
            Track = validTrack,
            Provider = " YouTube ",
            ProviderTrackId = " 3M_Gg1xAHE4 ",
            ChannelTitle = "Radiohead - Topic",
            TrustLevel = OfficialTrustLevel.HighConfidence,
            AuthenticityScore = 10,
            PopularityScore = 10
        });
        await db.SaveChangesAsync();

        var service = new CatalogRepositoryService(db);
        var cached = await service.GetCachedRankedTracksAsync(
            "Radiohead",
            "https://api.test",
            new TrackRankingService(),
            limit: 1);

        var single = Assert.Single(cached);
        Assert.Equal("youtube", single.Track.Provider);
        Assert.Equal("3M_Gg1xAHE4", single.Track.ExternalId);
        Assert.Equal("Pyramid Song", single.Track.Title);
    }

    [Fact]
    public async Task GetCachedRankedTracksAsync_ExcludesInvalidIdsUnknownProvidersAndPreventsDeezerPoolStarvation()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Radiohead",
            NormalizedName = "radiohead",
            SearchNormalizedName = "radiohead"
        };
        db.CatalogArtists.Add(artist);

        // 60 fontes Deezer com score alto para provar que não consomem candidatePoolLimit (48 quando limit=1)
        for (var i = 0; i < 60; i++)
        {
            var dzItem = new CatalogTrackItem
            {
                Artist = artist,
                Title = $"Deezer Only {i:D2}",
                CanonicalKey = $"radiohead::deezer only {i:D2}",
                DurationSeconds = 200
            };
            db.CatalogTrackItems.Add(dzItem);
            db.CatalogTrackSources.Add(new CatalogTrackSource
            {
                Track = dzItem,
                Provider = "deezer",
                ProviderTrackId = $"900000000{i:D2}",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 500,
                PopularityScore = 500
            });
        }

        // Provedor desconhecido e IDs YouTube inválidos (curto e 11 chars com caractere inválido)
        var badTrack1 = new CatalogTrackItem { Artist = artist, Title = "Unknown Source", CanonicalKey = "radiohead::unknown source", DurationSeconds = 200 };
        var badTrack2 = new CatalogTrackItem { Artist = artist, Title = "Short Id", CanonicalKey = "radiohead::short id", DurationSeconds = 200 };
        var badTrack3 = new CatalogTrackItem { Artist = artist, Title = "Bad Chars", CanonicalKey = "radiohead::bad chars", DurationSeconds = 200 };
        var validTrack = new CatalogTrackItem { Artist = artist, Title = "Pyramid Song", CanonicalKey = "radiohead::pyramid song", DurationSeconds = 289 };
        db.CatalogTrackItems.AddRange(badTrack1, badTrack2, badTrack3, validTrack);

        db.CatalogTrackSources.AddRange(
            new CatalogTrackSource
            {
                Track = badTrack1,
                Provider = "spotify",
                ProviderTrackId = "validYt0001",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 400,
                PopularityScore = 400
            },
            new CatalogTrackSource
            {
                Track = badTrack2,
                Provider = "youtube",
                ProviderTrackId = "short",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 400,
                PopularityScore = 400
            },
            new CatalogTrackSource
            {
                Track = badTrack3,
                Provider = "youtube",
                ProviderTrackId = "bad!id!1234",
                ChannelTitle = "Radiohead",
                TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
                AuthenticityScore = 400,
                PopularityScore = 400
            },
            new CatalogTrackSource
            {
                Track = validTrack,
                Provider = " YouTube ",
                ProviderTrackId = " 3M_Gg1xAHE4 ",
                ChannelTitle = "Radiohead - Topic",
                TrustLevel = OfficialTrustLevel.HighConfidence,
                AuthenticityScore = 10,
                PopularityScore = 10
            });
        await db.SaveChangesAsync();

        var service = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        var cached = await service.GetCachedRankedTracksAsync("Radiohead", "https://api.test", ranker, limit: 1);
        var single = Assert.Single(cached);
        Assert.Equal("youtube", single.Track.Provider);
        Assert.Equal("3M_Gg1xAHE4", single.Track.ExternalId);
        Assert.Equal("Pyramid Song", single.Track.Title);
        Assert.Equal("https://api.test/api/catalog/stream/3M_Gg1xAHE4", single.Track.StreamUrl);
    }

    [Fact]
    public void BuildPlayableCachedSourcesQuery_NpgsqlPath_UsesILikeAndFiltersYouTubeBeforeLimit()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=test;Username=test;Password=test")
            .Options;

        using var db = new ListenDbContext(options);
        var service = new CatalogRepositoryService(db);

        var sql = service
            .BuildPlayableCachedSourcesQuery(["radiohead"], "radiohead", candidatePoolLimit: 48, useNpgsqlILike: true)
            .ToQueryString();

        Assert.Contains("ILIKE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'youtube'", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("~", sql, StringComparison.Ordinal);
        Assert.Contains("[A-Za-z0-9_-]{11}", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static RankedCandidate Candidate(string title, string artist, string album, string externalId)
    {
        var track = new YouTubeCatalogTrack(
            "youtube", externalId, title, artist, album, 210, string.Empty, string.Empty);
        return new RankedCandidate(
            track,
            OfficialTrustLevel.ConfirmedOfficial,
            90,
            100,
            YouTubeProvider.BuildCanonicalTrackKey(artist, title),
            "channel-123",
            artist);
    }

    private static PostgresException PostgresFailure(string sqlState, string constraint, string detail) => new(
        "synthetic PostgreSQL error", "ERROR", "ERROR", sqlState, detail: detail, constraintName: constraint);

    private sealed class FailOnceDbContext(
        DbContextOptions<ListenDbContext> options,
        string sqlState,
        string constraintName) : ListenDbContext(options)
    {
        public int SaveChangesCalls { get; private set; }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            SaveChangesCalls++;
            if (SaveChangesCalls == 1)
                throw new DbUpdateException("synthetic database failure",
                    PostgresFailure(sqlState, constraintName, "synthetic details"));

            return base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
