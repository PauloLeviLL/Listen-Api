using System.Collections.Concurrent;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class CatalogArtistSearchTests
{
    [Fact]
    public async Task CatalogSearch_PrioritizesExactThenPrefixThenPartialNames()
    {
        await using var db = NewDb();
        db.CatalogArtists.AddRange(
            Artist("The Radiohead Archive"),
            Artist("Radiohead Tribute"),
            Artist("Radiohead"));
        await db.SaveChangesAsync();

        var result = await new CatalogRepositoryService(db).SearchCatalogArtistsAsync("radiohead");

        Assert.Equal(new[] { "Radiohead", "Radiohead Tribute", "The Radiohead Archive" },
            result.Select(card => card.Name));
    }

    [Fact]
    public async Task CatalogSearch_FindsPrefixAndPartialMatches()
    {
        await using var db = NewDb();
        db.CatalogArtists.AddRange(Artist("Radiohead"), Artist("The Radiohead Archive"));
        await db.SaveChangesAsync();
        var service = new CatalogRepositoryService(db);

        var prefix = await service.SearchCatalogArtistsAsync("radio");
        var partial = await service.SearchCatalogArtistsAsync("head");

        Assert.Contains(prefix, card => card.Name == "Radiohead");
        Assert.Contains(partial, card => card.Name == "Radiohead");
    }

    [Fact]
    public async Task CatalogSearch_MatchesNormalizedNamesWithAccents()
    {
        await using var db = NewDb();
        db.CatalogArtists.Add(Artist("Beyoncé"));
        await db.SaveChangesAsync();

        var result = await new CatalogRepositoryService(db).SearchCatalogArtistsAsync("beyoncé");

        Assert.Equal("Beyoncé", Assert.Single(result).Name);
    }

    [Fact]
    public async Task SimilarArtistNames_AreBothPreservedAndExactNameRanksFirst()
    {
        await using var db = NewDb();
        db.CatalogArtists.AddRange(Artist("Radiohead Jr"), Artist("Radiohead"));
        await db.SaveChangesAsync();

        var result = await new CatalogRepositoryService(db).SearchCatalogArtistsAsync("radiohead");

        Assert.Equal(new[] { "Radiohead", "Radiohead Jr" }, result.Select(card => card.Name));
    }

    [Fact]
    public async Task CatalogArtist_IsFoundWithoutAnyCatalogTracks()
    {
        await using var db = NewDb();
        db.CatalogArtists.Add(Artist("Independent Artist"));
        await db.SaveChangesAsync();

        var result = await new CatalogRepositoryService(db).SearchCatalogArtistsAsync("Independent Artist");

        Assert.Single(result);
        Assert.Empty(await db.CatalogTrackItems.ToListAsync());
    }

    [Fact]
    public void Merge_UsesExternalArtworkForTheSameNormalizedArtist()
    {
        var local = new ArtistCardDto("catalog-artist-1", "Beyoncé", "Artista", string.Empty);
        var external = new ArtistCardDto("artist-beyonce", "Beyonce", "Artista", "https://img.test/beyonce.jpg");

        var result = CatalogRepositoryService.MergeArtistSearchResults("Beyoncé", [local], [external]);

        var merged = Assert.Single(result);
        Assert.Equal(local.Id, merged.Id);
        Assert.Equal("Beyoncé", merged.Name);
        Assert.Equal(external.AvatarUrl, merged.AvatarUrl);
    }

    [Fact]
    public void Merge_PreservesSimilarButDistinctExternalArtist()
    {
        var local = new ArtistCardDto("catalog-artist-1", "Radiohead", "Artista", string.Empty);
        var similarExternal = new ArtistCardDto("artist-radioheads", "Radioheads", "Artista", "https://img.test/radioheads.jpg");

        var result = CatalogRepositoryService.MergeArtistSearchResults("Radiohead", [local], [similarExternal]);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, card => card.Name == "Radiohead");
        Assert.Contains(result, card => card.Name == "Radioheads");
    }

    [Fact]
    public void Merge_DoesNotReturnExternalFallbackNamesWithoutEnoughQueryEvidence()
    {
        var unrelated = new ArtistCardDto("unrelated", "Unrelated Artist", "Artista", string.Empty);

        var result = CatalogRepositoryService.MergeArtistSearchResults("Radiohead Creep", [], [unrelated]);

        Assert.Empty(result);
    }

    [Fact]
    public async Task CatalogSearch_ReturnsEmptyWhenThereAreNoMatches()
    {
        await using var db = NewDb();
        db.CatalogArtists.Add(Artist("Radiohead"));
        await db.SaveChangesAsync();

        var result = await new CatalogRepositoryService(db).SearchCatalogArtistsAsync("King Crimson");

        Assert.Empty(result);
    }

    [Fact]
    public async Task SseFlow_EmitsLocalArtistsBeforeTrackDependentExternalDiscoveryCompletes()
    {
        var local = new ArtistCardDto("catalog-radiohead", "Radiohead", "Artista", string.Empty);
        var externalDiscovery = new TaskCompletionSource<IReadOnlyList<ArtistCardDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEmission = new TaskCompletionSource<IReadOnlyList<ArtistCardDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var emitted = new ConcurrentQueue<IReadOnlyList<ArtistCardDto>>();

        var flow = CatalogArtistSearchFlow.StreamAsync(
            "Radiohead",
            Task.FromResult<IReadOnlyList<ArtistCardDto>>([local]),
            () => externalDiscovery.Task,
            cards =>
            {
                emitted.Enqueue(cards);
                firstEmission.TrySetResult(cards);
                return Task.CompletedTask;
            },
            NullLogger.Instance,
            CancellationToken.None);

        var initialCards = await firstEmission.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Radiohead", Assert.Single(initialCards).Name);
        Assert.False(flow.IsCompleted);

        externalDiscovery.SetResult([]);
        await flow;
        Assert.Equal(2, emitted.Count);
    }

    private static CatalogArtist Artist(string name) => new()
    {
        Name = name,
        NormalizedName = name.ToLowerInvariant(),
        UpdatedAtUtc = DateTime.UtcNow
    };

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
}
