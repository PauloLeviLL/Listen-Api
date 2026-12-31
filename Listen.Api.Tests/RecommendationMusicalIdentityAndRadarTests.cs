using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;

namespace Listen.Api.Tests;

public sealed class RecommendationMusicalIdentityAndRadarTests
{
    private static YouTubeCatalogTrack Track(
        string id,
        string artist,
        string title,
        string album = "") =>
        new("youtube", id, title, artist, album, 240, "", "");

    [Fact]
    public void PullMeUnder_MultipleUploadsFromSameArtistCollapseToSingleRadarSlot()
    {
        var candidates = new[]
        {
            Track("vid-1", "Dream Theater", "Pull Me Under"),
            Track("vid-2", "Dream Theater - Topic", "Pull Me Under (Official Audio)"),
            Track("vid-3", "Dream Theater", "Pull Me Under [Lyrics]"),
            Track("vid-4", "Dream Theater - Topic", "Pull Me Under (HD)"),
            Track("vid-5", "Opeth", "Windowpane"),
            Track("vid-6", "Porcupine Tree", "Trains")
        };

        var radar = RecommendationService.SelectDiscoveryRadar(
            candidates,
            new Dictionary<string, RecommendationService.TrackAffinity>(),
            new Dictionary<string, double>(),
            new Dictionary<string, double>(),
            limit: 12);

        Assert.Equal(3, radar.Count);
        Assert.Equal(1, radar.Count(t => t.Title.Contains("Pull Me Under", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(radar, t => t.Artist == "Opeth");
        Assert.Contains(radar, t => t.Artist == "Porcupine Tree");
    }

    [Fact]
    public void HomonymousTracksFromDifferentArtistsRemainDistinct()
    {
        var candidates = new[]
        {
            Track("vid-a", "Dream Theater", "Pull Me Under"),
            Track("vid-b", "Another Artist", "Pull Me Under"),
            Track("vid-c", "Third Band", "Pull Me Under")
        };

        var radar = RecommendationService.SelectDiscoveryRadar(
            candidates,
            new Dictionary<string, RecommendationService.TrackAffinity>(),
            new Dictionary<string, double>(),
            new Dictionary<string, double>(),
            limit: 12);

        Assert.Equal(3, radar.Count);
        Assert.Equal(3, radar.Select(RecommendationService.BuildMusicalIdentityKey).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void VariantsProduceDistinctMusicalKeysWhileDuplicateUploadsOfSameVariantCollapse()
    {
        var studio1 = Track("s1", "Dream Theater", "Pull Me Under");
        var studio2 = Track("s2", "Dream Theater - Topic", "Pull Me Under (Official Audio)");
        var live1 = Track("l1", "Dream Theater", "Pull Me Under (Live)");
        var live2 = Track("l2", "Dream Theater - Topic", "Pull Me Under (Live)");
        var remix = Track("r1", "Dream Theater", "Pull Me Under (Remix)");
        var cover = Track("c1", "Dream Theater", "Pull Me Under (Cover)");

        Assert.Equal(
            RecommendationService.BuildMusicalIdentityKey(studio1),
            RecommendationService.BuildMusicalIdentityKey(studio2));
        Assert.Equal(
            RecommendationService.BuildMusicalIdentityKey(live1),
            RecommendationService.BuildMusicalIdentityKey(live2));
        Assert.NotEqual(
            RecommendationService.BuildMusicalIdentityKey(studio1),
            RecommendationService.BuildMusicalIdentityKey(live1));
        Assert.NotEqual(
            RecommendationService.BuildMusicalIdentityKey(studio1),
            RecommendationService.BuildMusicalIdentityKey(remix));
        Assert.NotEqual(
            RecommendationService.BuildMusicalIdentityKey(studio1),
            RecommendationService.BuildMusicalIdentityKey(cover));
    }

    [Fact]
    public void RadarExcludesAlternateUploadsOfDailyMixSongsByMusicalIdentity()
    {
        var dailyMixTrack = Track("daily-id", "Dream Theater", "Pull Me Under");
        var radarCandidates = new[]
        {
            Track("other-upload-id", "Dream Theater - Topic", "Pull Me Under (Official Audio)"),
            Track("fresh-id", "Haken", "Cockroach King")
        };

        var excludedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            RecommendationService.BuildTrackIdentityKey(dailyMixTrack)
        };
        var excludedMusical = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            RecommendationService.BuildMusicalIdentityKey(dailyMixTrack)
        };

        var radar = RecommendationService.SelectDiscoveryRadar(
            radarCandidates,
            new Dictionary<string, RecommendationService.TrackAffinity>(),
            new Dictionary<string, double>(),
            new Dictionary<string, double>(),
            excludedIdentityKeys: excludedIds,
            excludedMusicalKeys: excludedMusical,
            limit: 12);

        Assert.Single(radar);
        Assert.Equal("Haken", radar[0].Artist);
    }

    [Fact]
    public void SparseCandidatePoolDoesNotPadWithDuplicateUploads()
    {
        var candidates = new[]
        {
            Track("u1", "Dream Theater", "Pull Me Under"),
            Track("u2", "Dream Theater - Topic", "Pull Me Under"),
            Track("u3", "Dream Theater", "Pull Me Under [Lyrics]")
        };

        var radar = RecommendationService.SelectDiscoveryRadar(
            candidates,
            new Dictionary<string, RecommendationService.TrackAffinity>(),
            new Dictionary<string, double>(),
            new Dictionary<string, double>(),
            limit: 12);

        Assert.Single(radar);
    }
}
