using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;

namespace Listen.Api.Tests;

public class TrackRankingServiceTests
{
    private static YouTubeCatalogTrack Track(string title, string artist, string externalId = "dQw4w9WgXcQ", int duration = 200) =>
        new("youtube", externalId, title, artist, "Album", duration, "", "");

    private static HashSet<string> Verified(params string[] names) => new(names);

    [Fact]
    public void ExactMatch_ReturnsTrack()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Bohemian Rhapsody", "Queen") };
        var result = svc.RankAndFilter(tracks, "bohemian rhapsody queen", verifiedArtistNames: Verified("queen"));
        Assert.Single(result);
    }

    [Fact]
    public void OneCharTypo_LongToken_StillMatches()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Bohemian Rhapsody", "Queen") };
        var result = svc.RankAndFilter(tracks, "bohemian rhapsody queee", verifiedArtistNames: Verified("queen"));
        Assert.Single(result);
    }

    [Fact]
    public void ShortToken_DistanceOne_StillMatches()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Hey Jude", "Beatles") };
        var result = svc.RankAndFilter(tracks, "hxy jude", verifiedArtistNames: Verified("beatles"));
        Assert.Single(result);
    }

    [Fact]
    public void TwoCharTypo_LongToken_StillMatches()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Testing Song", "Singer") };
        var result = svc.RankAndFilter(tracks, "tesng song", verifiedArtistNames: Verified("singer"));
        Assert.Single(result);
    }

    [Fact]
    public void ShortToken_NoFuzzy()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Bohemian Rhapsody", "Queen") };
        var result = svc.RankAndFilter(tracks, "q x", verifiedArtistNames: Verified("queen"));
        Assert.Empty(result);
    }

    [Fact]
    public void DistanceAboveLimit_DoesNotMatch()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Bohemian Rhapsody", "Queen") };
        var result = svc.RankAndFilter(tracks, "xyzabc defghi", verifiedArtistNames: Verified("queen"));
        Assert.Empty(result);
    }

    [Fact]
    public void MultipleTokens_Matches()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Bohemian Rhapsody", "Queen") };
        var result = svc.RankAndFilter(tracks, "bohemian queen", verifiedArtistNames: Verified("queen"));
        Assert.Single(result);
    }

    [Fact]
    public void AccentNormalization_Matches()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Café com Leite", "João") };
        var result = svc.RankAndFilter(tracks, "cafe com leite joao", verifiedArtistNames: Verified("joão"));
        Assert.Single(result);
    }

    [Fact]
    public void SpecialChars_Normalized()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Rock & Roll", "AC/DC") };
        var result = svc.RankAndFilter(tracks, "rock roll", verifiedArtistNames: Verified("ac dc"));
        Assert.Single(result);
    }

    [Fact]
    public void ExactMatch_Prioritized_OverFuzzy()
    {
        var svc = new TrackRankingService();
        var exact = Track("Bohemian Rhapsody", "Queen", "aaaaaaaaaaa");
        var fuzzy = Track("Bohemian Rhapsody", "Quean", "bbbbbbbbbbb");
        var result = svc.RankAndFilter(new[] { fuzzy, exact }, "bohemian rhapsody queen", verifiedArtistNames: Verified("queen"));
        Assert.NotEmpty(result);
        Assert.Equal("aaaaaaaaaaa", result[0].Track.ExternalId);
    }

    [Fact]
    public void UnofficialContent_Filtered()
    {
        var svc = new TrackRankingService();
        var tracks = new[] { Track("Bohemian Rhapsody (karaoke)", "Queen") };
        var result = svc.RankAndFilter(tracks, "bohemian rhapsody", verifiedArtistNames: Verified("queen"));
        Assert.Empty(result);
    }

    [Fact]
    public void TrustAndScores_Preserved()
    {
        var svc = new TrackRankingService();
        var official = Track("Bohemian Rhapsody", "Queen", "aaaaaaaaaaa", 200);
        var result = svc.RankAndFilter(new[] { official }, "bohemian rhapsody queen", verifiedArtistNames: Verified("queen"));
        Assert.Single(result);
        Assert.True(result[0].AuthenticityScore > 0);
        Assert.True(result[0].PopularityScore > 0);
    }
}
