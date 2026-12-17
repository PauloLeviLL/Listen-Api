using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Tests;

public sealed class YouTubeAlbumTrackMatchingTests
{
    private static YouTubeCatalogTrack Track(string title, string artist = "The Example", int duration = 240, string id = "youtube-id") =>
        new("youtube", id, title, artist, "Original album", duration, "artwork", "stream");

    private static YouTubeSearchCandidate Candidate(YouTubeCatalogTrack track) =>
        new(track, "channel", track.Artist, string.Empty, 0);

    [Fact]
    public void AcceptsMatchingTitleArtistAndDuration()
    {
        var candidate = Candidate(Track("Northern Lights", duration: 242));
        Assert.Same(candidate.Track, YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 240));
    }

    [Fact]
    public void RejectsDifferentTitleFromSameArtist()
    {
        var candidate = Candidate(Track("Completely Different Song"));
        Assert.Null(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 240));
    }

    [Fact]
    public void NormalizesPunctuationAndDiacritics()
    {
        var candidate = Candidate(Track("Café—Noir!"));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Cafe Noir", 240));
    }

    [Fact]
    public void AcceptsFeaturedArtistAndCompoundArtistCredit()
    {
        var candidate = Candidate(Track("Northern Lights (feat. Guest Singer)", "The Example & Guest Singer"));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example feat. Guest Singer", "Northern Lights", 240));
    }

    [Theory]
    [InlineData("Northern Lights - Live", "Northern Lights")]
    [InlineData("Northern Lights (Remastered 2011)", "Northern Lights")]
    public void RejectsDifferentRecordingVariant(string sourceTitle, string requestedTitle)
    {
        var candidate = Candidate(Track(sourceTitle));
        Assert.Null(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", requestedTitle, 240));
    }

    [Fact]
    public void AcceptsMatchingLiveAndRemasteredRecordings()
    {
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack(
            [Candidate(Track("Northern Lights (Live)", duration: 360))], "The Example", "Northern Lights - Live", 360));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack(
            [Candidate(Track("Northern Lights (Remastered 2011)"))], "The Example", "Northern Lights (Remastered)", 240));
    }

    [Fact]
    public void AcceptsLegitimateRecordingLongerThanTenMinutes()
    {
        var candidate = Candidate(Track("Northern Lights", duration: 725));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 720));
    }

    [Fact]
    public void RejectsUnreliableCandidatesAndDoesNotRewriteSourceMetadata()
    {
        var wrongTitle = Candidate(Track("Different Song", duration: 240));
        var wrongDuration = Candidate(Track("Northern Lights", duration: 500, id: "other-id"));
        Assert.Null(YouTubeProvider.SelectMatchingAlbumTrack([wrongTitle, wrongDuration], "The Example", "Northern Lights", 240));

        var source = Track("Northern Lights (Live)", "The Example", 360);
        var match = YouTubeProvider.SelectMatchingAlbumTrack([Candidate(source)], "The Example", "Northern Lights (Live)", 360);
        Assert.Same(source, match);
        Assert.Equal("Northern Lights (Live)", match!.Title);
        Assert.Equal(360, match.DurationSeconds);
    }

    [Theory]
    [InlineData("Northern Lights")]
    [InlineData("Nothing in common")]
    public void BothAlbumResolutionPathsUseSameStrictMatcher(string candidateTitle)
    {
        var candidate = Candidate(Track(candidateTitle));
        var match = YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 240);
        Assert.Equal(candidateTitle == "Northern Lights", match is not null);
    }

    [Fact]
    public async Task SearchesPastTheFirstFiveCandidatesAndCapsEachQuery()
    {
        var calls = 0;
        var candidates = Enumerable.Range(0, 6).Select(i => Candidate(Track(i == 5 ? "Northern Lights" : $"Other Song {i}", id: $"id-{i}"))).ToArray();
        var result = await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", "Northern Lights", 240,
            (query, limit, _) =>
            {
                calls++;
                Assert.EndsWith(" topic", query);
                Assert.Equal(YouTubeProvider.AlbumTrackCandidatesPerSearch, limit);
                return Task.FromResult(new YouTubeProvider.DetailedCandidateSearchResult(candidates, 30, 20, 2));
            }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal("id-5", result.Track!.ExternalId);
        Assert.Equal(6, result.Diagnostics.CandidatesEvaluated);
    }

    [Fact]
    public async Task UsesOneAlternativeQueryWhenFirstHasNoMatch()
    {
        var queries = new List<string>();
        var result = await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", "Northern Lights", 240,
            (query, _, _) =>
            {
                queries.Add(query);
                var track = query.EndsWith(" topic", StringComparison.Ordinal) ? Track("Unrelated Song", id: "wrong") : Track("Northern Lights", id: "right");
                return Task.FromResult(new YouTubeProvider.DetailedCandidateSearchResult([Candidate(track)], 1, 1, 0));
            }, CancellationToken.None);

        Assert.Equal(["The Example Northern Lights topic", "The Example Northern Lights"], queries);
        Assert.Equal("right", result.Track!.ExternalId);
        Assert.Equal(2, result.Diagnostics.QueriesAttempted);
    }

    [Fact]
    public async Task DeduplicatesCandidatesAcrossQueriesAndDoesNotSearchAfterMatch()
    {
        var calls = 0;
        var duplicate = Candidate(Track("Northern Lights", id: "same-id"));
        var result = await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", "Northern Lights", 240,
            (_, _, _) =>
            {
                calls++;
                return Task.FromResult(new YouTubeProvider.DetailedCandidateSearchResult([duplicate], 1, 1, 0));
            }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Same(duplicate.Track, result.Track);
    }

    [Fact]
    public async Task DeduplicatesSharedCandidatesWhenAlternativeSearchRuns()
    {
        var calls = 0;
        var shared = Candidate(Track("Wrong Song", id: "shared-id"));
        var result = await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", "Northern Lights", 240,
            (_, _, _) =>
            {
                calls++;
                var candidates = calls == 1 ? new[] { shared } : new[] { shared, Candidate(Track("Northern Lights", id: "valid-id")) };
                return Task.FromResult(new YouTubeProvider.DetailedCandidateSearchResult(candidates, candidates.Length, candidates.Length, 0));
            }, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal("valid-id", result.Track!.ExternalId);
        Assert.Equal(1, result.Diagnostics.DeduplicatedCandidates);
        Assert.Equal(2, result.Diagnostics.CandidatesEvaluated);
    }

    [Fact]
    public async Task ReturnsNoTrackWhenBothQueriesHaveNoReliableCandidate()
    {
        var calls = 0;
        var result = await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", "Northern Lights", 240,
            (_, _, _) =>
            {
                calls++;
                return Task.FromResult(new YouTubeProvider.DetailedCandidateSearchResult([Candidate(Track("Unrelated Song", id: $"wrong-{calls}"))], 1, 1, 0));
            }, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Null(result.Track);
        Assert.Equal(2, result.Diagnostics.TitleRejections);
    }

    [Fact]
    public async Task CountsSearchExceptionAndStillTriesAlternative()
    {
        var calls = 0;
        var result = await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", "Northern Lights", 240,
            (query, _, _) =>
            {
                calls++;
                if (query.EndsWith(" topic", StringComparison.Ordinal)) throw new InvalidOperationException("provider failure");
                return Task.FromResult(new YouTubeProvider.DetailedCandidateSearchResult([Candidate(Track("Northern Lights", id: "valid"))], 1, 1, 0));
            }, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(1, result.Diagnostics.SearchExceptions);
        Assert.Equal("valid", result.Track!.ExternalId);
    }

    [Fact]
    public void CategorizesTitleArtistDurationAndVariantRejections()
    {
        Assert.True(YouTubeProvider.GetAlbumTrackMatchRejections(Track("Other Song"), "The Example", "Northern Lights", 240).HasFlag(YouTubeProvider.AlbumTrackMatchRejection.Title));
        Assert.True(YouTubeProvider.GetAlbumTrackMatchRejections(Track("Northern Lights", artist: "Different Artist"), "The Example", "Northern Lights", 240).HasFlag(YouTubeProvider.AlbumTrackMatchRejection.Artist));
        Assert.True(YouTubeProvider.GetAlbumTrackMatchRejections(Track("Northern Lights", duration: 500), "The Example", "Northern Lights", 240).HasFlag(YouTubeProvider.AlbumTrackMatchRejection.Duration));
        Assert.True(YouTubeProvider.GetAlbumTrackMatchRejections(Track("Northern Lights - Live"), "The Example", "Northern Lights", 240).HasFlag(YouTubeProvider.AlbumTrackMatchRejection.Variant));
    }

    [Fact]
    public async Task BatchResolutionNeverExceedsFourConcurrentTracks()
    {
        var active = 0;
        var maxActive = 0;
        async Task<YouTubeProvider.AlbumTrackCandidateResolution> Resolve(int i) =>
            await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", $"Song {i}", 240,
            async (query, _, ct) =>
            {
                var now = Interlocked.Increment(ref active);
                UpdateMax(ref maxActive, now);
                await Task.Delay(20, ct);
                Interlocked.Decrement(ref active);
                return new YouTubeProvider.DetailedCandidateSearchResult([Candidate(Track($"Song {i}", id: $"id-{i}"))], 1, 1, 0);
            }, CancellationToken.None);

        await YouTubeProvider.ResolveInBatchesAsync(Enumerable.Range(0, 9).ToArray(), YouTubeProvider.AlbumTrackResolutionBatchSize,
            Resolve, CancellationToken.None);
        Assert.InRange(maxActive, 1, YouTubeProvider.AlbumTrackResolutionBatchSize);
    }

    private static void UpdateMax(ref int max, int value)
    {
        var observed = Volatile.Read(ref max);
        while (value > observed)
        {
            var prior = Interlocked.CompareExchange(ref max, value, observed);
            if (prior == observed) return;
            observed = prior;
        }
    }
}
