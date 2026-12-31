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

    [Fact]
    public void BaseSongRuleCollapsesEvenLiveAcousticAndChannelVariantsInRadar()
    {
        var candidates = new[]
        {
            Track("v1", "Dream Theater", "Pull Me Under"),
            Track("v2", "Dream Theater - Topic", "Pull Me Under (Official Audio)"),
            Track("v3", "Dream Theater Official", "Pull Me Under (Live)"),
            Track("v4", "Dream Theater Music", "Pull Me Under [Lyrics]"),
            Track("v5", "Dream TheaterVEVO", "Pull Me Under - Acoustic"),
            Track("v6", "Symphony X", "Sea of Lies")
        };

        var radar = RecommendationService.SelectDiscoveryRadar(
            candidates,
            new Dictionary<string, RecommendationService.TrackAffinity>(),
            new Dictionary<string, double>(),
            new Dictionary<string, double>(),
            limit: 12);

        Assert.Equal(2, radar.Count);
        Assert.Equal(1, radar.Count(t => t.Title.Contains("Pull Me Under", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(radar, t => t.Artist == "Symphony X");
    }

    [Fact]
    public void RecordingIdentityPrioritizesIsrcAndMbidAndHandlesIncompleteMetadata()
    {
        var a = Track("pub-1", "Dream Theater", "Pull Me Under");
        var b = Track("pub-2", "Dream Theater - Topic", "Pull Me Under (Official Audio)");
        Assert.Equal(
            RecommendationService.BuildRecordingIdentityKey(a, isrc: "USAT20001234"),
            RecommendationService.BuildRecordingIdentityKey(b, isrc: "usat20001234"));

        var incomplete1 = Track("inc-1", "", "Untitled");
        var incomplete2 = Track("inc-2", "", "Untitled");
        Assert.NotEqual(
            RecommendationService.BuildBaseSongIdentityKey(incomplete1),
            RecommendationService.BuildBaseSongIdentityKey(incomplete2));
    }

    [Fact]
    public void CoverByDifferentArtistKeepsDistinctBaseSongKey()
    {
        var original = Track("orig", "Dream Theater", "Pull Me Under");
        var cover = Track("cov", "Some Cover Band", "Pull Me Under (Cover)");

        Assert.NotEqual(
            RecommendationService.BuildBaseSongIdentityKey(original),
            RecommendationService.BuildBaseSongIdentityKey(cover));
    }

    [Fact]
    public void LegitimateBracketedSubtitlesRemainDistinct()
    {
        var part1 = Track("p1", "Band", "Track (Part 1)");
        var part2 = Track("p2", "Band", "Track (Part 2)");
        var chapter1 = Track("c1", "Band", "Track [Chapter 1]");
        var chapter2 = Track("c2", "Band", "Track [Chapter 2]");
        var intro = Track("i1", "Band", "Track (Introduction)");
        var conclusion = Track("i2", "Band", "Track (Conclusion)");

        Assert.NotEqual(
            RecommendationService.BuildBaseSongIdentityKey(part1),
            RecommendationService.BuildBaseSongIdentityKey(part2));
        Assert.NotEqual(
            RecommendationService.BuildBaseSongIdentityKey(chapter1),
            RecommendationService.BuildBaseSongIdentityKey(chapter2));
        Assert.NotEqual(
            RecommendationService.BuildBaseSongIdentityKey(intro),
            RecommendationService.BuildBaseSongIdentityKey(conclusion));
    }

    [Fact]
    public void KnownEditorialMarkersAreRemovedRegardlessOfParensOrBrackets()
    {
        var plain = Track("e0", "Dream Theater", "Pull Me Under");
        var officialParens = Track("e1", "Dream Theater", "Pull Me Under (Official Audio)");
        var officialBrackets = Track("e2", "Dream Theater", "Pull Me Under [Official Audio]");
        var lyrics = Track("e3", "Dream Theater", "Pull Me Under [Lyrics]");
        var remastered = Track("e4", "Dream Theater", "Pull Me Under (Remastered 2007)");
        var hd = Track("e5", "Dream Theater", "Pull Me Under (HD)");

        var expected = RecommendationService.BuildBaseSongIdentityKey(plain);
        Assert.Equal(expected, RecommendationService.BuildBaseSongIdentityKey(officialParens));
        Assert.Equal(expected, RecommendationService.BuildBaseSongIdentityKey(officialBrackets));
        Assert.Equal(expected, RecommendationService.BuildBaseSongIdentityKey(lyrics));
        Assert.Equal(expected, RecommendationService.BuildBaseSongIdentityKey(remastered));
        Assert.Equal(expected, RecommendationService.BuildBaseSongIdentityKey(hd));
    }

    [Fact]
    public void LiveAndAcousticRemainDistinctInRecordingIdentity()
    {
        var studio = Track("s1", "Dream Theater", "Pull Me Under");
        var live = Track("l1", "Dream Theater", "Pull Me Under (Live)");
        var acoustic = Track("a1", "Dream Theater", "Pull Me Under (Acoustic)");

        Assert.NotEqual(
            RecommendationService.BuildRecordingIdentityKey(live),
            RecommendationService.BuildRecordingIdentityKey(acoustic));
        Assert.NotEqual(
            RecommendationService.BuildRecordingIdentityKey(studio),
            RecommendationService.BuildRecordingIdentityKey(live));
        Assert.NotEqual(
            RecommendationService.BuildRecordingIdentityKey(studio),
            RecommendationService.BuildRecordingIdentityKey(acoustic));
    }
}
