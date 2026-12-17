using Listen.Api.Infrastructure.Providers;
using Listen.Api.Domain;
using Listen.Api.Services;

namespace Listen.Api.Tests;

public class TrackRankingServiceTests
{
    private static YouTubeCatalogTrack Track(string title, string artist, string externalId = "dQw4w9WgXcQ", int duration = 200) =>
        new("youtube", externalId, title, artist, "Album", duration, "", "");

    private static HashSet<string> Verified(params string[] names) => new(names);

    private static YouTubeSearchCandidate Candidate(
        YouTubeCatalogTrack track,
        string channelTitle,
        string channelId = "",
        long views = 0) => new(track, channelId, channelTitle, string.Empty, views);

    private static RankedCandidate Ranked(
        YouTubeCatalogTrack track,
        int textScore,
        OfficialTrustLevel trust = OfficialTrustLevel.HighConfidence,
        int authenticity = 0,
        double popularity = 0) => new(
            track,
            trust,
            authenticity,
            popularity,
            YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title),
            string.Empty,
            track.Artist,
            textScore);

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

    [Fact]
    public void ExactArtistAndTitle_RanksAboveSameTitleByAnotherArtist()
    {
        var svc = new TrackRankingService();
        var wrongArtist = Track("Creep", "Stone Temple Pilots", "wrong");
        var correct = Track("Creep", "Radiohead", "correct");

        var result = svc.RankAndFilter(new[]
        {
            Candidate(wrongArtist, "Stone Temple Pilots - Topic"),
            Candidate(correct, "Radiohead - Topic")
        }, "Radiohead Creep");

        Assert.Equal("correct", result[0].Track.ExternalId);
        Assert.DoesNotContain(result, candidate => candidate.Track.ExternalId == "wrong");
    }

    [Fact]
    public void CombinedQuery_DoesNotAcceptCandidateMatchingOnlyTitle()
    {
        var svc = new TrackRankingService();
        var result = svc.RankAndFilter(new[]
        {
            Candidate(Track("Creep", "Unrelated Artist"), "Unrelated Artist - Topic")
        }, "Radiohead Creep");

        Assert.Empty(result);
    }

    [Fact]
    public void TitleOnlyQuery_StillFindsExactTitle()
    {
        var svc = new TrackRankingService();
        var result = svc.RankAndFilter(new[]
        {
            Candidate(Track("Creep", "Radiohead"), "Radiohead - Topic")
        }, "Creep");

        Assert.Single(result);
    }

    [Fact]
    public void ArtistOnlyQuery_StillFindsExactArtist()
    {
        var svc = new TrackRankingService();
        var result = svc.RankAndFilter(new[]
        {
            Candidate(Track("Creep", "Radiohead"), "Radiohead - Topic")
        }, "Radiohead");

        Assert.Single(result);
    }

    [Fact]
    public void FuzzyArtistSpelling_RemainsRankable()
    {
        var svc = new TrackRankingService();
        var result = svc.RankAndFilter(new[]
        {
            Candidate(Track("Creep", "Radiohed"), "Radiohed - Topic")
        }, "Radiohead Creep");

        Assert.Single(result);
    }

    [Fact]
    public void AccentAndPunctuationDifferences_RankAsTextMatch()
    {
        var svc = new TrackRankingService();
        var result = svc.RankAndFilter(new[]
        {
            Candidate(Track("Café-Rock!", "João & Maria"), "João & Maria - Topic")
        }, "joao maria cafe rock");

        Assert.Single(result);
    }

    [Fact]
    public void TextRelevance_PrecedesOfficialSourceTrust()
    {
        var svc = new TrackRankingService();
        var partialButOfficial = Candidate(
            Track("Radiohead Creep", "Other Band", "official"), "Other Band - Topic", views: 9_000_000);
        var exactText = Candidate(
            Track("Creep Song", "Radiohead", "text"), "Independent Channel", views: 1);

        var result = svc.RankAndFilter(new[] { partialButOfficial, exactText }, "Radiohead Creep Song");

        Assert.Equal("text", result[0].Track.ExternalId);
    }

    [Fact]
    public void EquivalentTextRelevance_UsesTrustAsSecondaryTieBreaker()
    {
        var svc = new TrackRankingService();
        var regular = Candidate(Track("Creep", "Band A", "regular"), "Band A", views: 1);
        var topic = Candidate(Track("Creep", "Band B", "topic"), "Band B - Topic", views: 0);

        var result = svc.RankAndFilter(new[] { regular, topic }, "Creep");

        Assert.Equal("topic", result[0].Track.ExternalId);
        Assert.Equal(result[0].TextRelevanceScore, result[1].TextRelevanceScore);
    }

    [Fact]
    public void LocalCatalogCandidates_AreRankedBeforeTheFinalLimit()
    {
        var svc = new TrackRankingService();
        var approximate = Track("Creeps", "Radiohead", "approximate");
        var exact = Track("Creep", "Radiohead", "exact");
        var candidates = new[]
        {
            Ranked(approximate, svc.GetTextRelevanceScore(approximate.Title, approximate.Artist, "Radiohead Creep")),
            Ranked(exact, svc.GetTextRelevanceScore(exact.Title, exact.Artist, "Radiohead Creep"))
        };

        var result = svc.RankCatalogCandidates(candidates, "Radiohead Creep").Take(1).ToList();

        Assert.Equal("exact", Assert.Single(result).Track.ExternalId);
    }

    [Fact]
    public void MoreRelevantExternalCandidate_RanksBeforeLessRelevantLocalCandidate()
    {
        var svc = new TrackRankingService();
        var local = Ranked(Track("Creeps", "Radiohead", "local"), 88, OfficialTrustLevel.ConfirmedOfficial, 120, 1000);
        var external = Ranked(Track("Creep", "Radiohead", "external"), 100);

        var result = svc.ComposeSearchResults([local], [external], limit: 10);

        Assert.Equal("external", result[0].ExternalId);
    }

    [Fact]
    public void SearchComposition_CombinesBothSourcesInTheSameOrder()
    {
        var svc = new TrackRankingService();
        var local = Ranked(Track("Creep", "Radiohead", "local"), 100);
        var external = Ranked(Track("Creeps", "Radiohead", "external"), 88);

        var progressive = svc.ComposeSearchResults([local], [], limit: 10);
        var completed = svc.ComposeSearchResults([local], [external], limit: 10);

        Assert.Equal("local", progressive[0].ExternalId);
        Assert.Equal(new[] { "local", "external" }, completed.Select(track => track.ExternalId));
    }

    [Fact]
    public void SixStrongLocalMatches_MaySkipExternalSearch_ButFewerMayNot()
    {
        var svc = new TrackRankingService();
        var sixLocal = Enumerable.Range(0, 6)
            .Select(index => Ranked(Track("Creep", $"Radiohead {index}", $"local{index}"), 190))
            .ToList();

        Assert.True(TrackRankingService.HasSixStrongLocalMatches(sixLocal, "Creep"));
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(sixLocal.Take(5).ToList(), "Creep"));
        var includesOnlyPrefixMatches = sixLocal.ToList();
        includesOnlyPrefixMatches[5] = Ranked(Track("Creep Extended", "Radiohead", "prefix"), 165);
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(includesOnlyPrefixMatches, "Creep"));
    }

    [Fact]
    public void SearchComposition_DeduplicatesSameRecordingAcrossProviders()
    {
        var svc = new TrackRankingService();
        var local = Ranked(Track("Café-Rock!", "João & Maria", "local"), 150);
        var externalTrack = new YouTubeCatalogTrack(
            "deezer", "external", "Cafe Rock", "Joao Maria", "Album", 200, string.Empty, string.Empty);
        var external = Ranked(externalTrack, 150);

        var result = svc.ComposeSearchResults([local], [external], limit: 10);

        Assert.Single(result);
        Assert.Equal("external", result[0].ExternalId);
    }

    [Fact]
    public void SearchComposition_DeduplicatesSameProviderAndExternalId()
    {
        var svc = new TrackRankingService();
        var original = Ranked(Track("Creep", "Radiohead", "same-id"), 190);
        var duplicateId = Ranked(Track("Unrelated Title", "Different Artist", "same-id"), 60);

        var result = svc.ComposeSearchResults([original], [duplicateId], limit: 10);

        Assert.Single(result);
        Assert.Equal("same-id", result[0].ExternalId);
        Assert.Equal("Creep", result[0].Title);
    }

    [Fact]
    public void SearchComposition_PreservesDifferentRecordingVersions()
    {
        var svc = new TrackRankingService();
        var studio = Ranked(Track("Creep", "Radiohead", "studio"), 150);
        var remastered = Ranked(Track("Creep (Remastered 2017)", "Radiohead", "remaster"), 150);
        var live = Ranked(Track("Creep (Live)", "Radiohead", "live"), 150);

        var result = svc.ComposeSearchResults([studio], [remastered, live], limit: 10);
        var rankedVersions = svc.RankAndFilter(
        [
            Candidate(studio.Track, "Radiohead - Topic"),
            Candidate(remastered.Track, "Radiohead - Topic")
        ], "Creep");

        Assert.Equal(3, result.Count);
        Assert.Equal(2, rankedVersions.Count);
    }

    [Fact]
    public void SearchComposition_RepeatedSnapshotsRemainRankedAndEmptyOverviewInputStaysEmpty()
    {
        var svc = new TrackRankingService();
        var lessRelevant = Ranked(Track("Creeps", "Radiohead", "less"), 88);
        var moreRelevant = Ranked(Track("Creep", "Radiohead", "more"), 100);

        var initial = svc.ComposeSearchResults([lessRelevant], [], limit: 10);
        var updated = svc.ComposeSearchResults([lessRelevant], [moreRelevant], limit: 10);
        var rejectedOverviewCandidates = svc.RankAndFilter(
            [Track("Unrelated Song", "Another Artist", "rejected")], "Radiohead Creep");
        var noApprovedOverviewTracks = svc.ComposeSearchResults([], rejectedOverviewCandidates, limit: 24);

        Assert.Equal("less", initial[0].ExternalId);
        Assert.Equal(new[] { "more", "less" }, updated.Select(track => track.ExternalId));
        Assert.Empty(noApprovedOverviewTracks);
    }
}
