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
        var sixLocal = Enumerable.Range(0, 6)
            .Select(index => Ranked(Track("Creep", $"Radiohead {index}", $"localVid00{index}"), 190))
            .ToList();

        Assert.True(TrackRankingService.HasSixStrongLocalMatches(sixLocal, "Creep"));
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(sixLocal.Take(5).ToList(), "Creep"));
        var includesOnlyPrefixMatches = sixLocal.ToList();
        includesOnlyPrefixMatches[5] = Ranked(Track("Creep Extended", "Radiohead", "prefixVid01"), 165);
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(includesOnlyPrefixMatches, "Creep"));
    }

    [Fact]
    public void SixStrongLocalMatches_EnforcesPlayableYouTubeSourceDistinctIdentityAndScoreThresholds()
    {
        // 1. Seis candidatos Deezer fortes retornam false (mesmo com ID de 11 dígitos)
        var sixDeezer = Enumerable.Range(0, 6)
            .Select(index => Ranked(
                new YouTubeCatalogTrack("deezer", $"1234567890{index}", "Creep", $"Radiohead {index}", "Album", 200, "", ""),
                190))
            .ToList();
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(sixDeezer, "Creep"));
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(sixDeezer, "Radiohead Creep"));

        // 2. Cinco candidatos YouTube válidos e um Deezer forte retornam false
        var fiveYouTubeOneDeezer = Enumerable.Range(0, 5)
            .Select(index => Ranked(Track("Creep", $"Radiohead {index}", $"validYt000{index}"), 190))
            .Append(Ranked(
                new YouTubeCatalogTrack("deezer", "987654321", "Creep", "Radiohead 5", "Album", 200, "", ""),
                190))
            .ToList();
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(fiveYouTubeOneDeezer, "Creep"));

        // 3. Seis candidatos YouTube válidos e distintos retornam true (case-insensitive e com espaços externos)
        var sixValidYouTube = Enumerable.Range(0, 6)
            .Select(index => Ranked(
                new YouTubeCatalogTrack(
                    index % 3 == 0 ? "YouTube" : index % 3 == 1 ? "YOUTUBE" : " youtube ",
                    index == 5 ? $"  validYt000{index}  " : $"validYt000{index}",
                    $"Song {index}",
                    "Radiohead",
                    "Album",
                    200,
                    "",
                    $"https://api.test/stream/validYt000{index}"),
                180))
            .ToList();
        Assert.True(TrackRankingService.HasSixStrongLocalMatches(sixValidYouTube, "Radiohead"));

        // 4. AUD-P1-01: cada formato inválido individualmente impede o 6º match quando combinado com 5 YouTube válidos
        var fiveValidYouTube = Enumerable.Range(0, 5)
            .Select(index => Ranked(Track($"Song {index}", "Radiohead", $"validYt000{index}"), 190))
            .ToList();
        string?[] invalidIds = [null, "", "   ", "local0", "123456789012", "bad!id!1234", "has space12", "slash/id123"];
        foreach (var badId in invalidIds)
        {
            var fiveValidPlusOneInvalid = fiveValidYouTube
                .Append(Ranked(Track("Song 5", "Radiohead", badId!), 190))
                .ToList();
            Assert.False(TrackRankingService.HasSixStrongLocalMatches(fiveValidPlusOneInvalid, "Radiohead"));
        }

        string?[] nonEligibleProviders = [null, "", "   ", "deezer", "spotify", "unknown"];
        foreach (var badProvider in nonEligibleProviders)
        {
            var fiveValidPlusInvalidProvider = fiveValidYouTube
                .Append(Ranked(
                    new YouTubeCatalogTrack(badProvider!, "validYt0005", "Song 5", "Radiohead", "Album", 200, "", ""),
                    190))
                .ToList();
            Assert.False(TrackRankingService.HasSixStrongLocalMatches(fiveValidPlusInvalidProvider, "Radiohead"));
        }

        // 5. Duplicatas da mesma gravação não contam como seis resultados distintos
        var withDuplicateRecording = Enumerable.Range(0, 5)
            .Select(index => Ranked(Track($"Song {index}", "Radiohead", $"validYt000{index}"), 190))
            .Append(Ranked(Track("Song 0 (Remastered)", "Radiohead", "validYt9999"), 190))
            .ToList();
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(withDuplicateRecording, "Radiohead"));

        // 6. Limites de relevância: 180 para 1 token e 100 para >= 2 tokens
        var singleTokenBelowThreshold = sixValidYouTube
            .Select((c, i) => i == 5 ? c with { TextRelevanceScore = 179 } : c)
            .ToList();
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(singleTokenBelowThreshold, "Radiohead"));

        var multiTokenAtThreshold = sixValidYouTube
            .Select(c => c with { TextRelevanceScore = 100 })
            .ToList();
        Assert.True(TrackRankingService.HasSixStrongLocalMatches(multiTokenAtThreshold, "Radiohead Creep"));

        var multiTokenBelowThreshold = multiTokenAtThreshold
            .Select((c, i) => i == 5 ? c with { TextRelevanceScore = 99 } : c)
            .ToList();
        Assert.False(TrackRankingService.HasSixStrongLocalMatches(multiTokenBelowThreshold, "Radiohead Creep"));
    }

    [Fact]
    public void SearchComposition_DeduplicatesSameRecordingAcrossProviders()
    {
        var svc = new TrackRankingService();
        var ytTrack = new YouTubeCatalogTrack(
            "youtube", "localVid001", "Café-Rock!", "João & Maria", string.Empty, 200, string.Empty, "https://api.test/stream/localVid001");
        var local = Ranked(ytTrack, 150);
        var externalTrack = new YouTubeCatalogTrack(
            "deezer", "998877", "Cafe Rock", "Joao Maria", "Album", 200, "https://img.test/dz.jpg", string.Empty);
        var external = Ranked(externalTrack, 150);

        var result = svc.ComposeSearchResults([local], [external], limit: 10);

        var winner = Assert.Single(result);
        Assert.Equal("youtube", winner.Provider);
        Assert.Equal("localVid001", winner.ExternalId);
        Assert.Equal("https://api.test/stream/localVid001", winner.StreamUrl);
        Assert.Equal("Album", winner.Album);
        Assert.Equal("https://img.test/dz.jpg", winner.ArtworkUrl);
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

    [Fact]
    public void Deduplication_Scenario1_ScoreTie_PreservesPlayableYouTubeAcrossAllPipelines()
    {
        var svc = new TrackRankingService();
        var ytTrack = new YouTubeCatalogTrack(
            "youtube", "XFkzRNyygfk", "Creep", "Radiohead", string.Empty, 238, "https://img.test/yt.jpg", "https://api.test/stream/XFkzRNyygfk");
        var dzTrack = new YouTubeCatalogTrack(
            "deezer", "138545995", "Creep", "Radiohead", "Pablo Honey", 238, "https://img.test/dz.jpg", string.Empty);

        // RankAndFilter (independent channel HighConfidence tie, Deezer primero na entrada)
        var rankedFromRaw = svc.RankAndFilter(
        [
            new YouTubeSearchCandidate(dzTrack, string.Empty, "Radiohead", string.Empty, 0),
            new YouTubeSearchCandidate(ytTrack, "UC_radiohead", "Radiohead", string.Empty, 0)
        ], "Creep");
        var rawWinner = Assert.Single(rankedFromRaw);
        Assert.Equal("youtube", rawWinner.Track.Provider);
        Assert.Equal("XFkzRNyygfk", rawWinner.Track.ExternalId);
        Assert.Equal("https://api.test/stream/XFkzRNyygfk", rawWinner.Track.StreamUrl);
        Assert.Equal("Pablo Honey", rawWinner.Track.Album);

        // RankCatalogCandidates e ComposeSearchResults (em ambas as ordens)
        var ytRanked = Ranked(ytTrack, 190, OfficialTrustLevel.HighConfidence, 0, 20);
        var dzRanked = Ranked(dzTrack, 190, OfficialTrustLevel.HighConfidence, 0, 20);

        var catalogWinner = Assert.Single(svc.RankCatalogCandidates([dzRanked, ytRanked], "Creep"));
        Assert.Equal("youtube", catalogWinner.Track.Provider);
        Assert.Equal("XFkzRNyygfk", catalogWinner.Track.ExternalId);
        Assert.Equal("https://api.test/stream/XFkzRNyygfk", catalogWinner.Track.StreamUrl);
        Assert.Equal("Pablo Honey", catalogWinner.Track.Album);

        var composedWinner = Assert.Single(svc.ComposeSearchResults([dzRanked], [ytRanked], limit: 10));
        Assert.Equal("youtube", composedWinner.Provider);
        Assert.Equal("XFkzRNyygfk", composedWinner.ExternalId);
        Assert.Equal("https://api.test/stream/XFkzRNyygfk", composedWinner.StreamUrl);
        Assert.Equal("Pablo Honey", composedWinner.Album);
    }

    [Fact]
    public void Deduplication_Scenario2_DeezerHigherTextRelevance_StillSelectsYouTubeAndPreservesGroupMaxRelevance()
    {
        var svc = new TrackRankingService();
        var ytRemaster = new YouTubeCatalogTrack(
            "youtube", "XFkzRNyygfk", "Creep (Remastered)", "Radiohead", string.Empty, 238, string.Empty, "https://api.test/stream/XFkzRNyygfk");
        var dzClean = new YouTubeCatalogTrack(
            "deezer", "138545995", "Creep", "Radiohead", "Pablo Honey", 238, "https://img.test/pablo.jpg", string.Empty);
        var otherRecording = new YouTubeCatalogTrack(
            "youtube", "otherVid001", "Creep Acoustic Tribute", "Other Band", "Other Album", 210, "https://img.test/other.jpg", "https://api.test/stream/otherVid001");

        var dzRawScore = svc.GetTextRelevanceScore(dzClean.Title, dzClean.Artist, "Creep");
        var ytRawScore = svc.GetTextRelevanceScore(ytRemaster.Title, ytRemaster.Artist, "Creep");
        Assert.True(dzRawScore > ytRawScore);

        var ranked = svc.RankAndFilter(
        [
            new YouTubeSearchCandidate(dzClean, string.Empty, "Radiohead", string.Empty, 0),
            new YouTubeSearchCandidate(ytRemaster, "UC_topic", "Radiohead - Topic", string.Empty, 0)
        ], "Creep");

        var winner = Assert.Single(ranked);
        Assert.Equal("youtube", winner.Track.Provider);
        Assert.Equal("XFkzRNyygfk", winner.Track.ExternalId);
        Assert.Equal("https://api.test/stream/XFkzRNyygfk", winner.Track.StreamUrl);
        Assert.Equal("Pablo Honey", winner.Track.Album);
        Assert.Equal("https://img.test/pablo.jpg", winner.Track.ArtworkUrl);
        Assert.Equal(dzRawScore, winner.TextRelevanceScore);

        // ComposeSearchResults quando o Deezer externo tem score maior que o YouTube local e há outra gravação intermediária (score 175)
        var intermediateOther = Ranked(otherRecording, 175, OfficialTrustLevel.ConfirmedOfficial, 110, 30);
        var localYt = Ranked(ytRemaster, ytRawScore, OfficialTrustLevel.ConfirmedOfficial, 110, 20);
        var externalDz = Ranked(dzClean, dzRawScore, OfficialTrustLevel.HighConfidence, 0, 20);

        var composed = svc.ComposeSearchResults([localYt, intermediateOther], [externalDz], limit: 10);
        Assert.Equal(2, composed.Count);
        Assert.Equal("XFkzRNyygfk", composed[0].ExternalId);
        Assert.Equal("youtube", composed[0].Provider);
        Assert.Equal("https://api.test/stream/XFkzRNyygfk", composed[0].StreamUrl);
        Assert.Equal("Pablo Honey", composed[0].Album);
        Assert.Equal("otherVid001", composed[1].ExternalId);
    }

    [Fact]
    public void Deduplication_Scenario3_UnmatchedDeezerCandidate_RemainsInResultsWithoutStreamUrl()
    {
        var svc = new TrackRankingService();
        var dzOnly = new YouTubeCatalogTrack(
            "deezer", "138545995", "Motion Picture Soundtrack", "Radiohead", "Kid A", 200, "https://img.test/kida.jpg", string.Empty);

        var ranked = svc.RankAndFilter(
            [new YouTubeSearchCandidate(dzOnly, string.Empty, "Radiohead", string.Empty, 0)],
            "Radiohead Motion Picture Soundtrack");
        var rankedSingle = Assert.Single(ranked);
        Assert.Equal("deezer", rankedSingle.Track.Provider);
        Assert.Equal("138545995", rankedSingle.Track.ExternalId);
        Assert.Equal(string.Empty, rankedSingle.Track.StreamUrl);

        var composed = svc.ComposeSearchResults([], ranked, limit: 10);
        var composedSingle = Assert.Single(composed);
        Assert.Equal("deezer", composedSingle.Provider);
        Assert.Equal(string.Empty, composedSingle.StreamUrl);
    }

    [Fact]
    public void Deduplication_Scenario4_DifferentRecordings_AreBothPreservedWithGlobalOrderingIntact()
    {
        var svc = new TrackRankingService();
        var dzExact = new YouTubeCatalogTrack(
            "deezer", "555111", "Karma Police", "Radiohead", "OK Computer", 264, "https://img.test/okc.jpg", string.Empty);
        var ytDifferentRecording = new YouTubeCatalogTrack(
            "youtube", "NoSurpVid01", "Karma Police Tribute Mix", "Another Artist", string.Empty, 250, "https://img.test/yt.jpg", "https://api.test/stream/NoSurpVid01");

        var dzCandidate = Ranked(dzExact, 190, OfficialTrustLevel.HighConfidence, 0, 20);
        var ytCandidate = Ranked(ytDifferentRecording, 140, OfficialTrustLevel.ConfirmedOfficial, 110, 50);

        var composed = svc.ComposeSearchResults([ytCandidate], [dzCandidate], limit: 10);

        Assert.Equal(2, composed.Count);
        // Gravação Deezer mais relevante continua acima de gravação diferente do YouTube
        Assert.Equal("deezer", composed[0].Provider);
        Assert.Equal("555111", composed[0].ExternalId);
        Assert.Equal(string.Empty, composed[0].StreamUrl);
        Assert.Equal("youtube", composed[1].Provider);
        Assert.Equal("NoSurpVid01", composed[1].ExternalId);
    }

    [Fact]
    public void Deduplication_Scenario5_MetadataEnrichment_FillsMissingFieldsWithoutOverwritingYouTubeIdentity()
    {
        var svc = new TrackRankingService();
        var ytMissingAlbumAndArt = new YouTubeCatalogTrack(
            "youtube", "XFkzRNyygfk", "Creep", "Radiohead", string.Empty, 238, string.Empty, "https://api.test/stream/XFkzRNyygfk");
        var dzRich = new YouTubeCatalogTrack(
            "deezer", "138545995", "Creep", "Radiohead", "Pablo Honey", 238, "https://img.test/pablo-honey.jpg", string.Empty);

        var composed = svc.ComposeSearchResults(
            [Ranked(dzRich, 190)],
            [Ranked(ytMissingAlbumAndArt, 190)],
            limit: 10);

        var enriched = Assert.Single(composed);
        Assert.Equal("youtube", enriched.Provider);
        Assert.Equal("XFkzRNyygfk", enriched.ExternalId);
        Assert.Equal("https://api.test/stream/XFkzRNyygfk", enriched.StreamUrl);
        Assert.Equal("Pablo Honey", enriched.Album);
        Assert.Equal("https://img.test/pablo-honey.jpg", enriched.ArtworkUrl);

        // Quando o YouTube já possui capa própria, preserva a capa do YouTube e aproveita apenas o álbum faltante
        var ytWithArt = ytMissingAlbumAndArt with { ArtworkUrl = "https://img.test/yt-existing.jpg" };
        var composedPreservingArt = svc.ComposeSearchResults(
            [Ranked(dzRich, 190)],
            [Ranked(ytWithArt, 190)],
            limit: 10);

        var preservedArt = Assert.Single(composedPreservingArt);
        Assert.Equal("youtube", preservedArt.Provider);
        Assert.Equal("XFkzRNyygfk", preservedArt.ExternalId);
        Assert.Equal("https://api.test/stream/XFkzRNyygfk", preservedArt.StreamUrl);
        Assert.Equal("Pablo Honey", preservedArt.Album);
        Assert.Equal("https://img.test/yt-existing.jpg", preservedArt.ArtworkUrl);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("youtube", "youtube")]
    [InlineData("YouTube", "youtube")]
    [InlineData(" YOUTUBE ", "youtube")]
    [InlineData("Deezer", "deezer")]
    public void CatalogPlaybackReference_NormalizeProvider_TrimsAndLowercases(string? input, string expected)
    {
        Assert.Equal(expected, CatalogPlaybackReference.NormalizeProvider(input));
    }

    [Theory]
    [InlineData("youtube", "dQw4w9WgXcQ", true, "https://api.test/api/catalog/stream/dQw4w9WgXcQ")]
    [InlineData("YouTube", "dQw4w9WgXcQ", true, "https://api.test/api/catalog/stream/dQw4w9WgXcQ")]
    [InlineData(" youtube ", "  dQw4w9WgXcQ  ", true, "https://api.test/api/catalog/stream/dQw4w9WgXcQ")]
    [InlineData("youtube", "a1_B2-c3D4e", true, "https://api.test/api/catalog/stream/a1_B2-c3D4e")]
    [InlineData("deezer", "138545995", false, "")]
    [InlineData("deezer", "12345678901", false, "")]
    [InlineData("spotify", "dQw4w9WgXcQ", false, "")]
    [InlineData("unknown", "dQw4w9WgXcQ", false, "")]
    [InlineData(null, "dQw4w9WgXcQ", false, "")]
    [InlineData("", "dQw4w9WgXcQ", false, "")]
    [InlineData("youtube", null, false, "")]
    [InlineData("youtube", "", false, "")]
    [InlineData("youtube", "   ", false, "")]
    [InlineData("youtube", "short12345", false, "")]
    [InlineData("youtube", "tooLong12345", false, "")]
    [InlineData("youtube", "bad!id!1234", false, "")]
    [InlineData("youtube", "has space12", false, "")]
    [InlineData("youtube", "slash/id123", false, "")]
    public void CatalogPlaybackReference_ValidatesEligibilityAndBuildsSafeStreamUrl(
        string? provider,
        string? externalId,
        bool expectedEligible,
        string expectedStreamUrl)
    {
        Assert.Equal(expectedEligible, CatalogPlaybackReference.HasPlayableYouTubeReference(provider, externalId));
        Assert.Equal(expectedStreamUrl, CatalogPlaybackReference.BuildCatalogStreamUrl("https://api.test/", provider, externalId));
        Assert.Equal(expectedStreamUrl, CatalogPlaybackReference.BuildCatalogStreamUrl("https://api.test", provider, externalId));
    }
}
