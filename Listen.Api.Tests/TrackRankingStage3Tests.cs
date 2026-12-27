using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;

namespace Listen.Api.Tests;

public sealed class TrackRankingStage3Tests
{
    private static YouTubeSearchCandidate Candidate(
        string provider,
        string externalId,
        string title,
        string artist,
        int durationSeconds,
        string streamUrl = "https://api.test/stream",
        string channelTitle = "") =>
        new(
            new YouTubeCatalogTrack(provider, externalId, title, artist, "", durationSeconds, "", streamUrl),
            ChannelId: provider == "youtube" ? "UC_test" : string.Empty,
            ChannelTitle: string.IsNullOrEmpty(channelTitle) ? $"{artist} - Topic" : channelTitle,
            Description: provider == "youtube" ? "Provided to YouTube" : string.Empty,
            ViewCount: provider == "youtube" ? 100_000 : 0);

    [Fact]
    public void Scenario1_ShortLegitimateTrack_IsAcceptedWithLowerPopularityThanStandard()
    {
        var ranker = new TrackRankingService();
        var intro = Candidate("youtube", "yt_intro", "Intro", "Band", 35);
        var main = Candidate("youtube", "yt_main", "Intro Main", "Band", 200);

        var ranked = ranker.RankAndFilter([intro, main], "Band Intro", includeHighConfidence: true);

        Assert.Equal(2, ranked.Count);
        var introRanked = ranked.Single(r => r.Track.ExternalId == "yt_intro");
        var mainRanked = ranked.Single(r => r.Track.ExternalId == "yt_main");
        Assert.True(introRanked.PopularityScore < mainRanked.PopularityScore);
    }

    [Fact]
    public void Scenario2_LongLegitimateTrack_IsAccepted()
    {
        var ranker = new TrackRankingService();
        var prog = Candidate("youtube", "yt_long", "Echoes", "Pink Floyd", 1410);

        var ranked = ranker.RankAndFilter([prog], "Pink Floyd Echoes", includeHighConfidence: true);

        Assert.Single(ranked);
    }

    [Fact]
    public void Scenario3_MissingOrInvalidDuration_RejectsInvalidAndYouTubeZero_AllowsDeezerZero()
    {
        var ranker = new TrackRankingService();
        var invalidNeg = Candidate("deezer", "dz_neg", "Song", "Artist", -5, streamUrl: "");
        var ytZero = Candidate("youtube", "yt_zero", "Song", "Artist", 0);
        var ytTooShort = Candidate("youtube", "yt_short", "Song", "Artist", 10);
        var dzZero = Candidate("deezer", "dz_zero", "Song", "Artist", 0, streamUrl: "");

        Assert.Empty(ranker.RankAndFilter([invalidNeg, ytZero, ytTooShort], "Artist Song"));
        Assert.Single(ranker.RankAndFilter([dzZero], "Artist Song"));
    }

    [Fact]
    public void Scenario4And5_LiveVersion_RanksBelowStudioInGenericQuery_AndAboveInLiveQuery()
    {
        var ranker = new TrackRankingService();
        var studio = Candidate("youtube", "yt_studio", "Hotel California", "Eagles", 390);
        var live = Candidate("youtube", "yt_live", "Hotel California (Live)", "Eagles", 410);

        var generic = ranker.RankAndFilter([live, studio], "Eagles Hotel California");
        Assert.Equal(2, generic.Count);
        Assert.Equal("yt_studio", generic[0].Track.ExternalId);
        Assert.Equal("yt_live", generic[1].Track.ExternalId);

        var liveQuery = ranker.RankAndFilter([studio, live], "Eagles Hotel California Live");
        Assert.Equal(2, liveQuery.Count);
        Assert.Equal("yt_live", liveQuery[0].Track.ExternalId);
        Assert.True(liveQuery[0].TextRelevanceScore > liveQuery[1].TextRelevanceScore);
    }

    [Fact]
    public void Scenario6_AcousticQuery_PrioritizesAcousticVersion()
    {
        var ranker = new TrackRankingService();
        var studio = Candidate("youtube", "yt_studio", "Everlong", "Foo Fighters", 250);
        var acoustic = Candidate("youtube", "yt_acoustic", "Everlong (Acoustic)", "Foo Fighters", 240);

        var ranked = ranker.RankAndFilter([studio, acoustic], "Foo Fighters Everlong Acoustic");

        Assert.Equal(2, ranked.Count);
        Assert.Equal("yt_acoustic", ranked[0].Track.ExternalId);
    }

    [Fact]
    public void Scenario7And8_RemasteredRadioEditRemixAndExtended_AreHandledProperly()
    {
        var ranker = new TrackRankingService();
        var remastered = Candidate("deezer", "dz_rem", "Time (Remastered)", "Pink Floyd", 413, streamUrl: "");
        var radioEdit = Candidate("deezer", "dz_rad", "Time (Radio Edit)", "Pink Floyd", 210, streamUrl: "");
        var remix = Candidate("youtube", "yt_rmx", "Around the World (Remix)", "Daft Punk", 320);
        var extended = Candidate("youtube", "yt_ext", "Around the World (Extended)", "Daft Punk", 450);

        // Remastered e Radio Edit deduplicam para a mesma identidade base
        var floydRanked = ranker.RankAndFilter([remastered, radioEdit], "Pink Floyd Time");
        Assert.Single(floydRanked);

        // Remix e Extended são versões musicalmente distintas e preservadas
        var daftRanked = ranker.RankAndFilter([remix, extended], "Daft Punk Around the World");
        Assert.Equal(2, daftRanked.Count);
    }

    [Fact]
    public void Scenario9_DifferentArtistsWithSameTitle_AreNotDeduplicated()
    {
        var ranker = new TrackRankingService();
        var track1 = Candidate("youtube", "yt_1", "Closer", "The Chainsmokers", 244);
        var track2 = Candidate("youtube", "yt_2", "Closer", "Nine Inch Nails", 373);

        var ranked = ranker.RankAndFilter([track1, track2], "Closer");

        Assert.Equal(2, ranked.Count);
    }

    [Fact]
    public void Scenario10_AccentAndPunctuationNormalization_MatchesCleanly()
    {
        var ranker = new TrackRankingService();
        var track = Candidate("deezer", "dz_ac", "Águas de Março!", "Tom Jobim", 212, streamUrl: "");

        var ranked = ranker.RankAndFilter([track], "aguas de marco tom jobim");

        var match = Assert.Single(ranked);
        Assert.True(match.TextRelevanceScore >= 55);
    }

    [Fact]
    public void Scenario11_DeezerWithoutStreamUrl_SurvivesRanking()
    {
        var ranker = new TrackRankingService();
        var dz = Candidate("deezer", "dz_100", "Rare Track", "Artist", 195, streamUrl: "", channelTitle: "Artist");

        var ranked = ranker.RankAndFilter([dz], "Artist Rare Track");

        var match = Assert.Single(ranked);
        Assert.Equal("deezer", match.Track.Provider);
        Assert.Equal(string.Empty, match.Track.StreamUrl);
    }

    [Fact]
    public void Scenario12_DistinctVersions_AreNotCollapsedByDeduplication()
    {
        var ranker = new TrackRankingService();
        var studio = Candidate("youtube", "yt_s", "Numb", "Linkin Park", 187);
        var live = Candidate("youtube", "yt_l", "Numb (Live)", "Linkin Park", 210);
        var acoustic = Candidate("youtube", "yt_a", "Numb (Acoustic)", "Linkin Park", 195);

        var ranked = ranker.RankAndFilter([studio, live, acoustic], "Linkin Park Numb");

        Assert.Equal(3, ranked.Count);
    }

    [Fact]
    public void Scenario13_PartialStrongMatch_PassesMinimumRelevance()
    {
        var ranker = new TrackRankingService();
        var track = Candidate("youtube", "yt_p", "Bohemian Rhapsody", "Queen", 354);

        var ranked = ranker.RankAndFilter([track], "Queen Bohemian Rhapsody 1975");

        Assert.Single(ranked);
    }

    [Fact]
    public void Scenario14_IrrelevantNoise_IsStillRejected()
    {
        var ranker = new TrackRankingService();
        var karaoke = Candidate("youtube", "yt_k", "Yellow (Karaoke)", "Band", 260);
        var nightcore = Candidate("youtube", "yt_n", "Yellow (Nightcore)", "Band", 200);
        var reaction = Candidate("youtube", "yt_r", "Yellow Reaction", "ReactChannel", 300);
        var tutorial = Candidate("youtube", "yt_t", "Yellow Guitar Tutorial", "Lessons", 300);
        var typeBeat = Candidate("youtube", "yt_b", "Coldplay Type Beat", "Producer", 180);

        var ranked = ranker.RankAndFilter([karaoke, nightcore, reaction, tutorial, typeBeat], "Coldplay Yellow");

        Assert.Empty(ranked);
    }
}
