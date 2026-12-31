using Listen.Api.Domain;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;

namespace Listen.Api.Tests;

public sealed class DiscoveryRadarRankingTests
{
    private static YouTubeCatalogTrack MakeTrack(string id, string artist, string title, string album = "Album") =>
        new("youtube", id, title, artist, album, 240, "https://example.com/art.jpg", $"https://example.com/api/catalog/stream/youtube/{id}");

    private static DiscoveryRadarCandidate Candidate(
        string id,
        string artist,
        string title,
        string tag,
        string mbid,
        double percent,
        int tagCount,
        string? album = null) =>
        new(
            MakeTrack(id, artist, title, album ?? $"Alb {id}"),
            tag,
            mbid,
            null,
            percent,
            tagCount);

    [Fact]
    public void ComputeListenBrainzMatchScore_MatchesExpectedMathAndSaturatesExtremes()
    {
        var score25And1 = RecommendationService.ComputeListenBrainzMatchScore(25, 1);
        Assert.Equal(0.260, score25And1, 3);

        var scoreAt10 = RecommendationService.ComputeListenBrainzMatchScore(80, 10);
        var scoreAt500 = RecommendationService.ComputeListenBrainzMatchScore(80, 500);
        Assert.Equal(scoreAt10, scoreAt500, 6);

        Assert.Equal(0.0, RecommendationService.ComputeListenBrainzMatchScore(-50, -3), 6);
        Assert.Equal(0.0, RecommendationService.ComputeListenBrainzMatchScore(double.NaN, 0), 6);
        Assert.Equal(1.0, RecommendationService.ComputeListenBrainzMatchScore(150, 999), 6);
    }

    [Fact]
    public void ComputeRadarNoveltyScore_MatchesRequiredTiersWithLikedAlwaysZero()
    {
        var liked = new RecommendationService.TrackAffinity("k", MakeTrack("aaaaaaaaaaa", "A", "T"), 10.0, DateTime.UtcNow, IsLiked: true, MostlySkippedEarly: false);
        var known = new RecommendationService.TrackAffinity("k", MakeTrack("aaaaaaaaaaa", "A", "T"), 6.0, DateTime.UtcNow, IsLiked: false, MostlySkippedEarly: false);

        Assert.Equal(0.0, RecommendationService.ComputeRadarNoveltyScore(liked, artistScore: 0.0), 6);
        Assert.Equal(0.0, RecommendationService.ComputeRadarNoveltyScore(liked, artistScore: 20.0), 6);
        Assert.Equal(0.2, RecommendationService.ComputeRadarNoveltyScore(known, artistScore: 0.0), 6);
        Assert.Equal(0.2, RecommendationService.ComputeRadarNoveltyScore(null, artistScore: 8.0), 6);
        Assert.Equal(0.6, RecommendationService.ComputeRadarNoveltyScore(null, artistScore: 3.0), 6);
        Assert.Equal(1.0, RecommendationService.ComputeRadarNoveltyScore(null, artistScore: 0.0), 6);
    }

    [Fact]
    public void RankDiscoveryRadarCandidates_OrdersByTagAffinitySpecificityPercentAndExposure()
    {
        var now = DateTime.UtcNow;
        var selectedTags = new List<DiscoveryRadarWeightedTag>
        {
            new("progressive metal", 10.0, 2),
            new("rock", 10.0, 2),
            new("ambient", 5.0, 1)
        };

        var candidates = new[]
        {
            Candidate("lowaff00001", "Artist A", "Low Affinity", "ambient", "00000000-0000-4000-8000-000000000001", percent: 80, tagCount: 5),
            Candidate("broadtag001", "Artist B", "Broad Tag", "rock", "00000000-0000-4000-8000-000000000002", percent: 80, tagCount: 5),
            Candidate("pctlow00001", "Artist C", "Low Percent", "progressive metal", "00000000-0000-4000-8000-000000000003", percent: 25, tagCount: 1),
            Candidate("exposed0001", "Artist D", "Exposed High", "progressive metal", "00000000-0000-4000-8000-000000000004", percent: 95, tagCount: 10),
            Candidate("winner00001", "Artist E", "Specific High", "progressive metal", "00000000-0000-4000-8000-000000000005", percent: 80, tagCount: 5)
        };

        var exposures = new Dictionary<string, UserRecommendationExposure>(StringComparer.OrdinalIgnoreCase)
        {
            ["youtube:exposed0001"] = new UserRecommendationExposure
            {
                Provider = "youtube",
                ExternalId = "exposed0001",
                ShelfId = "discovery-weekly",
                ShownCount = 2,
                LastShownAtUtc = now.AddHours(-2)
            }
        };

        var ranked = RecommendationService.RankDiscoveryRadarCandidates(
            candidates,
            selectedTags,
            new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            exposures: exposures,
            nowUtc: now);

        Assert.Equal(5, ranked.Count);
        Assert.Equal("winner00001", ranked[0].ExternalId);
        // "broadtag001" (rock -> specificity 0.65) must rank below "winner00001" (progressive metal -> 1.0).
        Assert.True(ranked.FindIndex(t => t.ExternalId == "winner00001") < ranked.FindIndex(t => t.ExternalId == "broadtag001"));
        // "pctlow00001" (percent=25, tagCount=1) must rank below "winner00001" (percent=80, tagCount=5).
        Assert.True(ranked.FindIndex(t => t.ExternalId == "winner00001") < ranked.FindIndex(t => t.ExternalId == "pctlow00001"));
        // "lowaff00001" (ambient weight 5/10) must rank below "winner00001" (progressive metal weight 10/10).
        Assert.True(ranked.FindIndex(t => t.ExternalId == "winner00001") < ranked.FindIndex(t => t.ExternalId == "lowaff00001"));
        // Recently exposed candidate drops to the bottom.
        Assert.Equal("exposed0001", ranked[^1].ExternalId);
    }

    [Fact]
    public void RankDiscoveryRadarCandidates_HandlesSingleTagTieBreakingByRecordingMbidAndMissingData()
    {
        var selectedTags = new List<DiscoveryRadarWeightedTag> { new("post-rock", 8.0, 1) };
        var tieA = Candidate("tievid0000a", "Artist Z", "Song Z", "post-rock", "99999999-9999-4999-8999-999999999999", percent: 70, tagCount: 4);
        var tieB = Candidate("tievid0000b", "Artist A", "Song A", "post-rock", "11111111-1111-4111-8111-111111111111", percent: 70, tagCount: 4);
        var missingTag = Candidate("misstag0001", "Artist M", "Song M", "", "", percent: 0, tagCount: -5);

        var ranked1 = RecommendationService.RankDiscoveryRadarCandidates(
            [tieA, tieB, missingTag],
            selectedTags,
            new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));

        var ranked2 = RecommendationService.RankDiscoveryRadarCandidates(
            [missingTag, tieB, tieA],
            selectedTags,
            new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(["tievid0000b", "tievid0000a", "misstag0001"], ranked1.Select(t => t.ExternalId));
        Assert.Equal(ranked1.Select(t => t.ExternalId), ranked2.Select(t => t.ExternalId));
    }

    [Fact]
    public void RankDiscoveryRadarCandidates_EnforcesOnePerArtistOnePerAlbumFourPerTagAndTwelveTotal()
    {
        var tags = new List<DiscoveryRadarWeightedTag>
        {
            new("tag-1", 10, 1),
            new("tag-2", 9, 1),
            new("tag-3", 8, 1),
            new("tag-4", 7, 1)
        };

        var candidates = new List<DiscoveryRadarCandidate>();
        var seq = 1;
        foreach (var tag in tags.Select(t => t.Tag))
        {
            for (var i = 1; i <= 6; i++)
            {
                candidates.Add(Candidate(
                    $"rnk{seq:00000000}",
                    $"Artist {seq}",
                    $"Title {seq}",
                    tag,
                    $"00000000-0000-4000-8000-{seq:000000000000}",
                    percent: 95 - i,
                    tagCount: 5,
                    album: $"Album {seq}"));
                seq++;
            }
        }
        // Duplicate artist and album on top candidate.
        candidates.Add(Candidate("dupart00001", "Artist 1", "Other Title", "tag-1", "00000000-0000-4000-8000-900000000001", percent: 99, tagCount: 10, album: "Other Album"));

        var ranked = RecommendationService.RankDiscoveryRadarCandidates(
            candidates,
            tags,
            new Dictionary<string, RecommendationService.TrackAffinity>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(12, ranked.Count);
        Assert.All(ranked.GroupBy(t => t.Artist), g => Assert.Single(g));
        Assert.All(ranked.GroupBy(t => $"{t.Artist}::{t.Album}"), g => Assert.Single(g));
        var tagById = candidates.ToDictionary(c => c.Track.ExternalId, c => c.SourceTag, StringComparer.OrdinalIgnoreCase);
        Assert.All(ranked.GroupBy(t => tagById[t.ExternalId]), g => Assert.True(g.Count() <= DiscoveryRadarService.MaxPerTag));
    }
}
