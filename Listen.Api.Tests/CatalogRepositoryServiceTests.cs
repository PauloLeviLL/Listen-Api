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
