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
