using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;

namespace Listen.Api.Tests;

public sealed class RecommendationShelfSeparationTests
{
    private static YouTubeCatalogTrack Track(
        string id,
        string artist,
        string title,
        string album = "",
        string provider = "youtube") =>
        new(provider, id, title, artist, album, 200, "https://img.example/a.jpg", "");

    [Fact]
    public void MixAndRadarHaveNoOverlapWhenSufficientCandidatesExist()
    {
        var candidates = Enumerable.Range(1, 24)
            .Select(i => Track($"vid{i:D2}", $"Artist {i}", $"Song {i}", $"Album {i}"))
            .ToList();

        var affinities = new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase);
        var artists = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var albums = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var mix = RecommendationService.SelectDailyMix(candidates, affinities, artists, albums, limit: 12);
        var mixIds = mix.Select(RecommendationService.BuildTrackIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var radar = RecommendationService.SelectDiscoveryRadar(candidates, affinities, artists, albums, mixIds, limit: 12);

        Assert.Equal(12, mix.Count);
        Assert.Equal(12, radar.Count);
        Assert.Empty(radar.Select(RecommendationService.BuildTrackIdentityKey).Intersect(mixIds));
    }

    [Fact]
    public void RadarPrioritizesUnexploredArtistsOverHeavilyPlayedArtists()
    {
        var known = Track("vidKnown1", "Top Artist", "Known Hit", "Album K");
        var unknown = Track("vidNew1", "New Artist", "Fresh Track", "Album N");

        var affinities = new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase);
        var artists = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Top Artist"] = 20.0
        };
        var albums = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var radar = RecommendationService.SelectDiscoveryRadar([known, unknown], affinities, artists, albums, limit: 2);

        Assert.Equal("vidNew1", radar[0].ExternalId);
        Assert.Equal("vidKnown1", radar[1].ExternalId);
    }

    [Fact]
    public void DiversityLimitsRespectMaxPerArtistAndMaxPerAlbum()
    {
        var candidates = new[]
        {
            Track("v1", "Same Artist", "S1", "Same Album"),
            Track("v2", "Same Artist", "S2", "Same Album"),
            Track("v3", "Same Artist", "S3", "Same Album"),
            Track("v4", "Other Artist", "S4", "Other Album")
        };

        var affinities = new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase);
        var artists = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var albums = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var mix = RecommendationService.SelectDailyMix(candidates, affinities, artists, albums, maxPerArtist: 2, maxPerAlbum: 2, limit: 10);
        var radar = RecommendationService.SelectDiscoveryRadar(candidates, affinities, artists, albums, maxPerArtist: 1, maxPerAlbum: 1, limit: 10);

        Assert.Equal(2, mix.Count(t => t.Artist == "Same Artist"));
        Assert.Equal(1, radar.Count(t => t.Artist == "Same Artist"));
    }

    [Fact]
    public void IdentityKeyDistinguishesHomonymousTracksWithDifferentIds()
    {
        var t1 = Track("id-one", "Band", "Same Title");
        var t2 = Track("id-two", "Band", "Same Title");

        Assert.NotEqual(
            RecommendationService.BuildTrackIdentityKey(t1),
            RecommendationService.BuildTrackIdentityKey(t2));
    }
}
