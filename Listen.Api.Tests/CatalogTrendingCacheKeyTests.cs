using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Tests;

public sealed class CatalogTrendingCacheKeyTests
{
    [Fact]
    public void TrendingCacheKey_IsV2AndIndependentOfBaseUrl()
    {
        Assert.Equal("catalog:trending:v2", CatalogEndpoints.TrendingCacheKey);
        Assert.DoesNotContain("http", CatalogEndpoints.TrendingCacheKey, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RebindTrackStreamUrls_AppliesRequestOriginWithoutMutatingCachedTracks()
    {
        IReadOnlyList<YouTubeCatalogTrack> cached =
        [
            new YouTubeCatalogTrack("youtube", "abc12345678", "Hit 1", "Artist 1", "Album 1", 200, "https://img/1.jpg", string.Empty)
        ];

        var stored = CatalogEndpoints.RebindTrackStreamUrls(cached, string.Empty);
        var hostA = CatalogEndpoints.RebindTrackStreamUrls(stored, "http://host-a");
        var hostB = CatalogEndpoints.RebindTrackStreamUrls(stored, "https://host-b");

        Assert.Equal(string.Empty, stored[0].StreamUrl);
        Assert.Equal("http://host-a/api/catalog/stream/abc12345678", hostA[0].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/abc12345678", hostB[0].StreamUrl);
    }

    [Fact]
    public void RebindTrackStreamUrls_PreservesEmptyList()
    {
        var result = CatalogEndpoints.RebindTrackStreamUrls([], "https://host-b");
        Assert.Empty(result);
    }
}
