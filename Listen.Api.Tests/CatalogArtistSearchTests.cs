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

    [Fact]
    public async Task CatalogSearch_FindsCanonicalVariantsOfAccentsCasePunctuationAndWhitespace()
    {
        await using var db = NewDb();
        var beyonce = Artist("Beyoncé");
        var acdc = Artist("AC/DC");
        var radiohead = Artist("Radiohead");
        db.CatalogArtists.AddRange(beyonce, acdc, radiohead);
        await db.SaveChangesAsync();
        var service = new CatalogRepositoryService(db);

        Assert.Equal($"catalog-artist-{beyonce.Id:N}",
            Assert.Single(await service.SearchCatalogArtistsAsync("beyonce")).Id);
        Assert.Equal($"catalog-artist-{beyonce.Id:N}",
            Assert.Single(await service.SearchCatalogArtistsAsync("  BEYONCÉ  ")).Id);
        Assert.Equal($"catalog-artist-{acdc.Id:N}",
            Assert.Single(await service.SearchCatalogArtistsAsync("ac-dc")).Id);
        Assert.Equal($"catalog-artist-{acdc.Id:N}",
            Assert.Single(await service.SearchCatalogArtistsAsync("  AC   DC  ")).Id);
        Assert.Equal($"catalog-artist-{radiohead.Id:N}",
            Assert.Single(await service.SearchCatalogArtistsAsync("RADIOHEAD")).Id);
    }

    [Fact]
    public async Task CatalogSearch_AcceptsLongNameTyposAndRejectsShortFuzzyMatches()
    {
        await using var db = NewDb();
        db.CatalogArtists.AddRange(Artist("Radiohead"), Artist("Sade"));
        await db.SaveChangesAsync();
        var service = new CatalogRepositoryService(db);

        var typo = await service.SearchCatalogArtistsAsync("Radiohaed");
        Assert.Equal("Radiohead", Assert.Single(typo).Name);

        var shortTypo = await service.SearchCatalogArtistsAsync("Sada");
        Assert.Empty(shortTypo);
    }

    [Fact]
    public void Merge_OrdersExactThenPrefixThenContainsThenPhraseThenTokensThenFuzzy()
    {
        const string query = "Radiohead Creep";
        (string Name, int ExpectedRelevance)[] cases =
        [
            ("Radiohead Creep", 1000),
            ("Radiohead Creep Live", 900),
            ("The Radiohead Creep Band", 800),
            ("Radiohead", 750),
            ("Creep Radiohead", 650),
            ("Radiohead Creap", 500)
        ];

        foreach (var (name, expectedRelevance) in cases)
            Assert.Equal(expectedRelevance, CatalogRepositoryService.GetArtistSearchRelevance(name, query));

        var external = cases
            .Reverse()
            .Select((item, index) => new ArtistCardDto(
                $"deezer-artist-{index}", item.Name, "Artista", string.Empty))
            .ToList();

        var merged = CatalogRepositoryService.MergeArtistSearchResults(query, [], external, limit: 12);

        Assert.Equal(cases.Select(item => item.Name), merged.Select(card => card.Name));
    }

    [Fact]
    public void Merge_PreservesExternalHomonymsWithDifferentDeezerIds()
    {
        var first = new ArtistCardDto("deezer-artist-1", "Nirvana", "Artista", "https://img.test/1.jpg");
        var second = new ArtistCardDto("deezer-artist-2", "Nirvana", "Artista", "https://img.test/2.jpg");

        var direct = CatalogRepositoryService.MergeArtistSearchResults("Nirvana", [], [first, second], limit: 12);
        var reversed = CatalogRepositoryService.MergeArtistSearchResults("Nirvana", [], [second, first], limit: 12);

        Assert.Equal(new[] { "deezer-artist-1", "deezer-artist-2" }, direct.Select(card => card.Id));
        Assert.Equal(direct.Select(card => card.Id), reversed.Select(card => card.Id));
        Assert.Equal(new[] { "https://img.test/1.jpg", "https://img.test/2.jpg" },
            direct.Select(card => card.AvatarUrl));
    }

    [Fact]
    public void Merge_NeverMergesTwoLocalHomonymsWithDifferentIds()
    {
        var one = new ArtistCardDto("catalog-artist-1", "Beyoncé", "Artista", string.Empty);
        var two = new ArtistCardDto("catalog-artist-2", "Beyonce", "Artista", string.Empty);

        var merged = CatalogRepositoryService.MergeArtistSearchResults("Beyonce", [one, two], [], limit: 12);

        Assert.Equal(2, merged.Count);
        Assert.Equal(
            new[] { "catalog-artist-1", "catalog-artist-2" },
            merged.Select(card => card.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void Merge_LocalAndConflictingDeezerHomonyms_PreservesAllIdentities()
    {
        var local = new ArtistCardDto("catalog-artist-local", "Nirvana", "Artista", string.Empty);
        var first = new ArtistCardDto("deezer-artist-1", "Nirvana", "Artista", "https://img.test/1.jpg");
        var second = new ArtistCardDto("deezer-artist-2", "Nirvana", "Artista", "https://img.test/2.jpg");

        var merged = CatalogRepositoryService.MergeArtistSearchResults(
            "Nirvana", [local], [second, first], limit: 12);

        Assert.Equal(3, merged.Count);
        Assert.Equal(
            new[] { "catalog-artist-local", "deezer-artist-1", "deezer-artist-2" },
            merged.Select(card => card.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void Merge_LocalAndDeezer_PrioritizesLocalIdWithDeterministicFields()
    {
        var local = new ArtistCardDto(
            "catalog-artist-local", "Daft Punk", "Artista local", "https://img.test/local.jpg");
        var deezer = new ArtistCardDto(
            "deezer-artist-123", "Daft Punk", "Artista", "https://img.test/deezer.jpg");

        var direct = CatalogRepositoryService.MergeArtistSearchResults(
            "Daft Punk", [local], [deezer], limit: 12);
        var again = CatalogRepositoryService.MergeArtistSearchResults(
            "Daft Punk", [local], [deezer], limit: 12);

        var merged = Assert.Single(direct);
        Assert.Equal("catalog-artist-local", merged.Id);
        Assert.Equal("Daft Punk", merged.Name);
        Assert.Equal("https://img.test/deezer.jpg", merged.AvatarUrl);
        Assert.Equal("Artista local", merged.Subtitle);
        Assert.Equal(merged, Assert.Single(again));
    }

    [Fact]
    public void Merge_SyntheticAndDeezer_PrioritizesDeezerId()
    {
        var synthetic = new ArtistCardDto(
            "artist-daft-punk", "Daft Punk", "Artista", "https://img.test/synthetic.jpg");
        var deezer = new ArtistCardDto(
            "deezer-artist-123", "Daft Punk", "Artista", "https://img.test/deezer.jpg");

        var direct = CatalogRepositoryService.MergeArtistSearchResults(
            "Daft Punk", [], [synthetic, deezer], limit: 12);
        var reversed = CatalogRepositoryService.MergeArtistSearchResults(
            "Daft Punk", [], [deezer, synthetic], limit: 12);

        var merged = Assert.Single(direct);
        Assert.Equal("deezer-artist-123", merged.Id);
        Assert.Equal("https://img.test/deezer.jpg", merged.AvatarUrl);
        Assert.Equal(merged, Assert.Single(reversed));
    }

    [Fact]
    public void Merge_PreservesRadioheadAndRadioheadsWithoutFuzzyDeduplication()
    {
        var radiohead = new ArtistCardDto("catalog-artist-radiohead", "Radiohead", "Artista", string.Empty);
        var radioheads = new ArtistCardDto(
            "deezer-artist-77", "Radioheads", "Artista", "https://img.test/radioheads.jpg");
        var fuzzyName = new ArtistCardDto(
            "deezer-artist-78", "Radiohaed", "Artista", string.Empty);

        var similar = CatalogRepositoryService.MergeArtistSearchResults(
            "Radiohead", [radiohead], [radioheads], limit: 12);
        Assert.Equal(new[] { "Radiohead", "Radioheads" }, similar.Select(card => card.Name));
        Assert.Equal(new[] { "catalog-artist-radiohead", "deezer-artist-77" }, similar.Select(card => card.Id));

        var fuzzy = CatalogRepositoryService.MergeArtistSearchResults(
            "Radiohead", [radiohead], [fuzzyName], limit: 12);
        Assert.Equal(2, fuzzy.Count);
        Assert.Contains(fuzzy, card => card.Id == "deezer-artist-78");
        Assert.Contains(fuzzy, card => card.Id == "catalog-artist-radiohead");
    }

    [Fact]
    public async Task SseProgressiveFlow_EmitsLocalThenIndependentArtistsBeforeTracksComplete()
    {
        var local = new ArtistCardDto(
            "catalog-artist-local", "Radiohead", "Artista", "https://img.test/local.jpg");
        var deezerSource = new TaskCompletionSource<IReadOnlyList<ArtistCardDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tracksSource = new TaskCompletionSource<IReadOnlyList<ArtistCardDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEmission = new TaskCompletionSource<IReadOnlyList<ArtistCardDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var independentEmission = new TaskCompletionSource<IReadOnlyList<ArtistCardDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var emitted = new ConcurrentQueue<IReadOnlyList<ArtistCardDto>>();

        var flow = CatalogArtistSearchFlow.StreamProgressiveAsync(
            "Radiohead",
            Task.FromResult<IReadOnlyList<ArtistCardDto>>([local]),
            () => deezerSource.Task,
            () => tracksSource.Task,
            cards =>
            {
                emitted.Enqueue(cards);
                if (emitted.Count == 1) firstEmission.TrySetResult(cards);
                if (emitted.Count == 2) independentEmission.TrySetResult(cards);
                return Task.CompletedTask;
            },
            NullLogger.Instance,
            CancellationToken.None);

        var initialCards = await firstEmission.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("catalog-artist-local", Assert.Single(initialCards).Id);
        Assert.False(flow.IsCompleted);

        var deezer = new ArtistCardDto(
            "deezer-artist-1", "Radiohead", "Artista", "https://img.test/deezer.jpg");
        deezerSource.SetResult([deezer]);

        var mergedCards = await independentEmission.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var merged = Assert.Single(mergedCards);
        Assert.Equal("catalog-artist-local", merged.Id);
        Assert.Equal("https://img.test/deezer.jpg", merged.AvatarUrl);
        Assert.False(flow.IsCompleted);

        tracksSource.SetResult([]);
        var finalCards = await flow.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(finalCards);
        Assert.Equal(2, emitted.Count);
    }

    private static CatalogArtist Artist(string name) => new()
    {
        Name = name,
        NormalizedName = name.Trim().ToLowerInvariant(),
        SearchNormalizedName = ArtistNameNormalizer.NormalizeKey(name),
        UpdatedAtUtc = DateTime.UtcNow
    };

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
}
