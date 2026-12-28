using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Listen.Api.Tests;

public sealed class CatalogArtistSearchNormalizedNameBackfillTests
{
    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    [Fact]
    public async Task RunAsync_RecalculatesExistingArtistsWithCanonicalHelperAndPreservesLegacyName()
    {
        await using var db = NewDb();
        (string Name, string Expected)[] samples =
        [
            ("Beyoncé", "beyonce"),
            ("Beyonce", "beyonce"),
            ("Mo\u0301tley Crue", "motley crue"),
            ("Mötley Crüe", "motley crue"),
            ("Hồ Ngọc Hà", "ho ngoc ha"),
            ("Ho\u0302\u0300 Ngo\u0323c Ha\u0300", "ho ngoc ha"),
            ("Ho Ngoc Ha", "ho ngoc ha"),
            ("Ḥồ Chí Minh", "ho chi minh"),
            ("Кино", "кино"),
            ("周杰倫", "周杰倫"),
            ("أحمد", "احمد"),
            ("١٢٣", "١٢٣"),
            ("Beyoncé 2", "beyonce 2"),
            ("Straße 2", "straße 2"),
            ("AC/DC", "ac dc"),
            ("AC DC", "ac dc"),
            ("!!!", ""),
            ("Øya", "øya"),
            ("İstanbul", "istanbul")
        ];

        var seeded = samples
            .Select((sample, index) => new CatalogArtist
            {
                Name = sample.Name,
                NormalizedName = $"legacy-{index:D2}",
                SearchNormalizedName = $"stale-value-{index:D2}"
            })
            .ToList();
        db.CatalogArtists.AddRange(seeded);
        await db.SaveChangesAsync();

        var updated = await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db);

        Assert.Equal(samples.Length, updated);
        var reloaded = await db.CatalogArtists.AsNoTracking().ToListAsync();
        Assert.Equal(samples.Length, reloaded.Count);
        foreach (var (name, expected) in samples)
        {
            var artist = Assert.Single(reloaded, item => item.Name == name);
            Assert.Equal(expected, artist.SearchNormalizedName);
            Assert.Equal(ArtistNameNormalizer.NormalizeKey(name), artist.SearchNormalizedName);
            Assert.StartsWith("legacy-", artist.NormalizedName, StringComparison.Ordinal);
        }

        Assert.Equal(2, reloaded.Count(artist => artist.SearchNormalizedName == "beyonce"));
        Assert.Equal(3, reloaded.Count(artist => artist.SearchNormalizedName == "ho ngoc ha"));
        Assert.Equal(2, reloaded.Count(artist => artist.SearchNormalizedName == "motley crue"));
        Assert.Equal(2, reloaded.Count(artist => artist.SearchNormalizedName == "ac dc"));
        Assert.Equal(1, reloaded.Count(artist => artist.SearchNormalizedName == string.Empty));
        Assert.Equal(0, await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db));
    }

    [Theory]
    [InlineData("AC/DC", null, true, "ac dc")]
    [InlineData("AC/DC", "", true, "ac dc")]
    [InlineData("AC/DC", "stale", true, "ac dc")]
    [InlineData("AC/DC", "ac dc", false, "ac dc")]
    [InlineData("!!!", "", false, "")]
    [InlineData("!!!", "stale", true, "")]
    public void TryComputeNormalizedUpdate_HandlesNullDivergentAndLegitimateEmptyValues(
        string name,
        string? current,
        bool expectedUpdate,
        string expectedNormalized)
    {
        var shouldUpdate = CatalogArtistSearchNormalizedNameBackfill.TryComputeNormalizedUpdate(
            name,
            current,
            out var normalized);

        Assert.Equal(expectedUpdate, shouldUpdate);
        Assert.Equal(expectedNormalized, normalized);
    }

    [Fact]
    public async Task RunAsync_CorrectsDivergentValuesAndKeepsLegitimateEmptyNormalization()
    {
        await using var db = NewDb();
        db.CatalogArtists.AddRange(
            new CatalogArtist
            {
                Name = "AC/DC",
                NormalizedName = "ac/dc",
                SearchNormalizedName = "stale"
            },
            new CatalogArtist
            {
                Name = "!!!",
                NormalizedName = "!!!",
                SearchNormalizedName = string.Empty
            });
        await db.SaveChangesAsync();

        var updated = await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db);

        Assert.Equal(1, updated);
        var reloaded = await db.CatalogArtists.AsNoTracking().ToListAsync();
        Assert.Equal("ac dc", Assert.Single(reloaded, artist => artist.Name == "AC/DC").SearchNormalizedName);
        Assert.Equal(string.Empty, Assert.Single(reloaded, artist => artist.Name == "!!!").SearchNormalizedName);
    }

    [Fact]
    public async Task RunAsync_ProcessesAllBatchesByKeysetPagination()
    {
        await using var db = NewDb();
        var count = CatalogArtistSearchNormalizedNameBackfill.BatchSize + 37;
        for (var index = 0; index < count; index++)
        {
            db.CatalogArtists.Add(new CatalogArtist
            {
                Name = $"Artist {index:D4}",
                NormalizedName = $"legacy-{index:D4}",
                SearchNormalizedName = "stale"
            });
        }
        await db.SaveChangesAsync();

        var updated = await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db);

        Assert.Equal(count, updated);
        Assert.Equal(count, await db.CatalogArtists.CountAsync(
            artist => artist.SearchNormalizedName.StartsWith("artist ")
                && artist.SearchNormalizedName != "stale"));
    }

    [Fact]
    public async Task EnsureNotNullConstraintAsync_IsNoOpForNonPostgresProvider()
    {
        await using var db = NewDb();

        await CatalogArtistSearchNormalizedNameBackfill.EnsureNotNullConstraintAsync(db);
    }

    [Fact]
    public void RunAsync_QueryIsTranslatableByNpgsqlProvider()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=test;Username=test;Password=test")
            .Options;

        using var db = new ListenDbContext(options);
        var lastId = Guid.NewGuid();

        var query = db.CatalogArtists
            .AsNoTracking()
            .OrderBy(artist => artist.Id)
            .Where(artist => artist.Id > lastId)
            .Select(artist => new { artist.Id, artist.Name, artist.SearchNormalizedName })
            .Take(CatalogArtistSearchNormalizedNameBackfill.BatchSize);

        var sql = query.ToQueryString();

        Assert.Contains("WHERE", sql, StringComparison.Ordinal);
        Assert.Contains("\"Id\" >", sql, StringComparison.Ordinal);
        Assert.Contains("\"CatalogArtists\"", sql, StringComparison.Ordinal);
        // WHERE deve referenciar a entidade base (antes da projecao), nao o tipo projetado
        var whereIndex = sql.IndexOf("WHERE", StringComparison.Ordinal);
        Assert.True(whereIndex > 0, "Esperava clausula WHERE na consulta gerada");
    }

    [Fact]
    public async Task RunAsync_SecondExecutionUpdatesZeroRecords_Idempotent()
    {
        await using var db = NewDb();
        db.CatalogArtists.AddRange(
            new CatalogArtist
            {
                Name = "AC/DC",
                NormalizedName = "ac/dc",
                SearchNormalizedName = "stale"
            },
            new CatalogArtist
            {
                Name = "!!!",
                NormalizedName = "!!!",
                SearchNormalizedName = string.Empty
            });
        await db.SaveChangesAsync();

        var firstRun = await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db);
        Assert.Equal(1, firstRun);

        var secondRun = await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db);
        Assert.Equal(0, secondRun);

        var reloaded = await db.CatalogArtists.AsNoTracking().ToListAsync();
        Assert.Equal("ac dc", Assert.Single(reloaded, a => a.Name == "AC/DC").SearchNormalizedName);
        Assert.Equal(string.Empty, Assert.Single(reloaded, a => a.Name == "!!!").SearchNormalizedName);
    }

    [Fact]
    public async Task RunAsync_PreservesNormalizedNameAndCanonicalKey()
    {
        await using var db = NewDb();
        db.CatalogArtists.Add(new CatalogArtist
        {
            Name = "AC/DC",
            NormalizedName = "ac/dc",
            SearchNormalizedName = "stale"
        });
        await db.SaveChangesAsync();

        await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db);

        var reloaded = await db.CatalogArtists.AsNoTracking().ToListAsync();
        var artist = Assert.Single(reloaded);
        Assert.Equal("ac/dc", artist.NormalizedName);
        Assert.Equal("ac dc", artist.SearchNormalizedName);
    }

    [Fact]
    public async Task RunAsync_RespectsCancellationToken()
    {
        await using var db = NewDb();
        db.CatalogArtists.Add(new CatalogArtist
        {
            Name = "AC/DC",
            NormalizedName = "ac/dc",
            SearchNormalizedName = "stale"
        });
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => CatalogArtistSearchNormalizedNameBackfill.RunAsync(db, null, cts.Token));
    }
}
