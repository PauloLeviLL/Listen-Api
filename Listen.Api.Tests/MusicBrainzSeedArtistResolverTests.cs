using System.Net;
using System.Text;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class MusicBrainzSeedArtistResolverTests
{
    private const string RadioheadMbid = "a74b1b7f-71a5-4011-9441-d0b5e4122711";

    [Fact]
    public async Task ValidCatalogMbid_IsUsedWithoutAnExternalLookupWhenMetadataIsConsistent()
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            calls++;
            return Json("{}");
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Karma Police", "Radiohead", "", 261, "", "");

        var result = await resolver.ResolveAsync(seed, RadioheadMbid);

        Assert.Equal(RadioheadMbid, result.ArtistMbid);
        Assert.Equal("catalog-artist-mbid", result.Reason);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task EmbeddedArtistTitle_IsCorrectedOnlyAfterExactMusicBrainzRecordingMatch()
    {
        string? requested = null;
        using var http = new HttpClient(new DelegateHandler((request, _) =>
        {
            requested = request.RequestUri!.ToString();
            return Json("""
                {"recordings":[{"id":"e7f3fdc0-3d79-4c6e-8db3-1c6802155ebc","title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"a74b1b7f-71a5-4011-9441-d0b5e4122711","name":"Radiohead"}}]}]}
                """);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Radiohead - Karma Police", "Karmaカルマ", "", 261, "", "");

        var result = await resolver.ResolveAsync(seed, "11111111-1111-1111-1111-111111111111");

        Assert.Equal("Radiohead", result.Seed.Artist);
        Assert.Equal("Karma Police", result.Seed.Title);
        Assert.Equal(RadioheadMbid, result.ArtistMbid);
        Assert.Equal("musicbrainz-exact-recording-match", result.Reason);
        Assert.Contains("recording:\"Karma Police\"", Uri.UnescapeDataString(requested!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TextuallySimilarButNonExactRecordingDoesNotResolveArtist()
    {
        using var http = new HttpClient(new DelegateHandler((_, _) => Json(
            """{"recordings":[{"title":"Karma Police - Live","length":261000,"artist-credit":[{"artist":{"id":"a74b1b7f-71a5-4011-9441-d0b5e4122711","name":"Radiohead"}}]}]}""")))
        { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Karma Police", "Karmaカルマ", "", 261, "", "");

        var result = await resolver.ResolveAsync(seed, null);

        Assert.Null(result.ArtistMbid);
        Assert.Equal("Karmaカルマ", result.Seed.Artist);
    }

    [Fact]
    public async Task MusicBrainzUnavailable_LeavesUnverifiedArtistUnresolvedWithReason()
    {
        using var http = new HttpClient(new DelegateHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
        { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Radiohead - Karma Police", "Karmaカルマ", "", 261, "", "");

        var result = await resolver.ResolveAsync(seed, "11111111-1111-1111-1111-111111111111");

        Assert.Null(result.ArtistMbid);
        Assert.Equal("musicbrainz-unavailable", result.Reason);
        Assert.Equal("Karmaカルマ", result.Seed.Artist);
    }

    [Fact]
    public async Task WrongYoutubeChannelName_ResolvesOnlyWhenExactTitleAndDurationHaveOneArtist()
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            calls++;
            return Json(calls == 1
                ? """{"recordings":[{"title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"a74b1b7f-71a5-4011-9441-d0b5e4122711","name":"Radiohead"}}]}]}"""
                : """{"recordings":[{"title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"a74b1b7f-71a5-4011-9441-d0b5e4122711","name":"Radiohead"}}]}]}""");
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Karma Police", "Karmaカルマ", "", 261, "", "");

        var result = await resolver.ResolveAsync(seed, null);

        Assert.Equal(RadioheadMbid, result.ArtistMbid);
        Assert.Equal("Radiohead", result.Seed.Artist);
        Assert.Equal("musicbrainz-unique-title-duration-match", result.Reason);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task WrongYoutubeChannelName_RemainsUnresolvedWhenTitleAndDurationAreAmbiguous()
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            calls++;
            var response = calls == 1
                ? """{"recordings":[]}"""
                : """{"recordings":[{"title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"a74b1b7f-71a5-4011-9441-d0b5e4122711","name":"Radiohead"}}]},{"title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"99999999-9999-9999-9999-999999999999","name":"Other Artist"}}]}]}""";
            return Json(response);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Karma Police", "Karmaカルマ", "", 261, "", "");

        var result = await resolver.ResolveAsync(seed, null);

        Assert.Null(result.ArtistMbid);
        Assert.Equal("Karmaカルマ", result.Seed.Artist);
        Assert.Equal("musicbrainz-ambiguous-artist", result.Reason);
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(callback(request, cancellationToken));
    }
}
