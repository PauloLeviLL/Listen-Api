using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Tests;

public sealed class ArtistProfileCacheKeyTests
{
    [Fact]
    public void BuildArtistProfileCacheKey_UsesV37AndExcludesBaseUrl()
    {
        var key = YouTubeProvider.BuildArtistProfileCacheKey("Radiohead");
        Assert.StartsWith("yt:artist-profile:v37:", key, StringComparison.Ordinal);
        Assert.DoesNotContain("http", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(YouTubeProvider.BuildArtistProfileCacheKey("  radiohead "), key);
        Assert.NotEqual(key, YouTubeProvider.BuildArtistProfileCacheKey("Nirvana"));
    }

    [Fact]
    public void RebindArtistProfileStreamUrls_RebindsAllCollectionsWithoutMutatingCache()
    {
        var topTrack = new YouTubeCatalogTrack("youtube", "top0000001A", "Top", "Radiohead", "OK Computer", 200, "https://img/t.jpg", string.Empty);
        var single = new YouTubeCatalogTrack("youtube", "sng0000002A", "Single", "Radiohead", string.Empty, 180, "https://img/s.jpg", string.Empty);
        var albumTrack = new YouTubeCatalogTrack("youtube", "alb0000003A", "Album Track", "Radiohead", "In Rainbows", 220, "https://img/a.jpg", string.Empty);
        var nonYt = new YouTubeCatalogTrack("deezer", "123456", "Meta Only", "Radiohead", string.Empty, 190, "https://img/d.jpg", string.Empty);

        var cached = new ArtistProfileResponse(
            "Radiohead",
            "Artista",
            "https://img/banner.jpg",
            "https://img/avatar.jpg",
            [topTrack, nonYt],
            [new RecommendedAlbumResponse("al1", "In Rainbows", "Radiohead", "https://img/a.jpg", 1, [albumTrack])],
            [single],
            [],
            [new ArtistCardDto("r1", "Thom Yorke", "Artista", "https://img/r.jpg")]);

        var libTrack = new YouTubeCatalogTrack("youtube", "lib0000004A", "Lib", "Radiohead", "Bends", 210, "https://img/l.jpg", "https://host-a/api/catalog/stream/lib0000004A");
        var reboundA = YouTubeProvider.RebindArtistProfileStreamUrls(cached, "http://host-a", [libTrack]);
        var reboundB = YouTubeProvider.RebindArtistProfileStreamUrls(cached, "https://host-b", []);

        Assert.Equal("http://host-a/api/catalog/stream/top0000001A", reboundA.TopTracks[0].StreamUrl);
        Assert.Equal(string.Empty, reboundA.TopTracks[1].StreamUrl);
        Assert.Equal("http://host-a/api/catalog/stream/sng0000002A", reboundA.Singles[0].StreamUrl);
        Assert.Equal("http://host-a/api/catalog/stream/alb0000003A", reboundA.Albums[0].Tracks[0].StreamUrl);
        Assert.Single(reboundA.LibraryTracks);

        Assert.Equal("https://host-b/api/catalog/stream/top0000001A", reboundB.TopTracks[0].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/sng0000002A", reboundB.Singles[0].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/alb0000003A", reboundB.Albums[0].Tracks[0].StreamUrl);
        Assert.Empty(reboundB.LibraryTracks);

        // Entrada original permanece imutável.
        Assert.Equal(string.Empty, cached.TopTracks[0].StreamUrl);
        Assert.Equal(string.Empty, cached.Singles[0].StreamUrl);
        Assert.Equal(string.Empty, cached.Albums[0].Tracks[0].StreamUrl);
        Assert.Empty(cached.LibraryTracks);
    }

    [Fact]
    public void RebindArtistProfileStreamUrls_PreservesEmptyCollections()
    {
        var empty = new ArtistProfileResponse("Empty", "Artista", "", "", [], [], [], [], []);
        var rebound = YouTubeProvider.RebindArtistProfileStreamUrls(empty, "https://host-b", []);

        Assert.Empty(rebound.TopTracks);
        Assert.Empty(rebound.Singles);
        Assert.Empty(rebound.Albums);
        Assert.Empty(rebound.LibraryTracks);
    }
}
