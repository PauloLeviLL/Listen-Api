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

    [Fact]
    public async Task InRainbowsTenTrackFixtureMatchesAndPreservesAlbumOrder()
    {
        var tracks = new (string Title, int Duration)[]
        {
            ("15 Step", 237), ("Bodysnatchers", 242), ("Nude", 255), ("Weird Fishes/Arpeggi", 318),
            ("All I Need", 228), ("Faust Arp", 129), ("Reckoner", 290), ("House of Cards", 328),
            ("Jigsaw Falling into Place", 249), ("Videotape", 279)
        };

        var resolved = await YouTubeProvider.ResolveInBatchesAsync(tracks, YouTubeProvider.AlbumTrackResolutionBatchSize,
            item => Task.FromResult(YouTubeProvider.SelectMatchingAlbumTrack(
                [Candidate(Track(item.Title, "Radiohead", item.Duration, $"video-{item.Title}"))],
                "Radiohead", item.Title, item.Duration)), CancellationToken.None);

        Assert.Equal(10, resolved.Count);
        Assert.Equal(tracks.Select(track => track.Title), resolved.Select(track => track!.Title));
    }

    [Fact]
    public void ParsesExplicitArtistPrefixWhenChannelBelongsToALabel()
    {
        var parsed = YouTubeProvider.SplitArtistAndTitle("Radiohead - Nude", "XL Recordings", "Radiohead");

        Assert.Equal(("Radiohead", "Nude"), parsed);
    }

    [Fact]
    public void UsesTopicChannelArtistWhenVideoTitleHasNoArtistPrefix()
    {
        var parsed = YouTubeProvider.SplitArtistAndTitle("Weird Fishes/Arpeggi", "Radiohead - Topic");

        Assert.Equal(("Radiohead", "Weird Fishes/Arpeggi"), parsed);
    }

    [Fact]
    public void RemovesRedundantArtistPrefixFromArtistChannelTitle()
    {
        var parsed = YouTubeProvider.SplitArtistAndTitle("Radiohead - 15 Step", "Radiohead");

        Assert.Equal(("Radiohead", "15 Step"), parsed);
    }

    [Theory]
    [InlineData("RÁDIOHEAD — Jigsaw Falling into Place!", "RÁDIOHEAD", "Jigsaw Falling into Place!")]
    [InlineData("The Artist & Guest – Song: Part II", "The Artist & Guest", "Song: Part II")]
    public void ParsesArtistPrefixWithUnicodeSeparatorsAndPunctuation(string source, string artist, string title)
    {
        var parsed = YouTubeProvider.SplitArtistAndTitle(source, "Label Channel", artist);

        Assert.Equal((artist, title), parsed);
    }

    [Theory]
    [InlineData("Another Artist - Nude", "Radiohead")]
    [InlineData("Radiohead - Part I - Part II", "Radiohead")]
    [InlineData("Weird Fishes - Arpeggi", "Radiohead")]
    public void LeavesAmbiguousOrMismatchedTitlesUnsplit(string source, string expectedArtist)
    {
        var parsed = YouTubeProvider.SplitArtistAndTitle(source, "XL Recordings", expectedArtist);

        Assert.Equal(("XL Recordings", source), parsed);
    }

    [Fact]
    public void DoesNotInferArtistPrefixWhenChannelAndExpectedArtistAreUnknown()
    {
        var parsed = YouTubeProvider.SplitArtistAndTitle("Radiohead - Nude", string.Empty);

        Assert.Equal((string.Empty, "Radiohead - Nude"), parsed);
    }

    [Fact]
    public async Task PreservesProcessedBatchWhenContinuationFails()
    {
        var processed = new List<int>();
        var result = await YouTubeProvider.ConsumeSearchBatchesAsync(
            YieldBatchThenFail([1, 2], new HttpRequestException("HTTP 403", null, System.Net.HttpStatusCode.Forbidden)),
            12,
            processed.Add,
            CancellationToken.None);

        Assert.Equal([1, 2], processed);
        Assert.Equal(2, result.ItemsConsumed);
        Assert.True(result.IsPartial);
        Assert.False(result.IsRateLimited);
        Assert.True(result.IsTerminalFailure);
    }

    [Fact]
    public async Task StopsAtCandidateLimitWithoutRequestingAnotherBatch()
    {
        var continuationRequested = false;
        var processed = new List<int>();

        var result = await YouTubeProvider.ConsumeSearchBatchesAsync(
            YieldBatches([Enumerable.Range(1, 12).ToArray()], () => continuationRequested = true),
            12,
            processed.Add,
            CancellationToken.None);

        Assert.Equal(12, result.ItemsConsumed);
        Assert.False(continuationRequested);
        Assert.Equal(12, processed.Count);
    }

    [Fact]
    public async Task CancellationIsPropagatedInsteadOfReturningPartialResults()
    {
        using var cancellation = new CancellationTokenSource();
        var processed = new List<int>();
        var batches = YieldBatchThenCancel([1, 2], cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            YouTubeProvider.ConsumeSearchBatchesAsync(batches, 12, processed.Add, cancellation.Token));
        Assert.Equal([1, 2], processed);
    }

    [Fact]
    public async Task CandidateAfterTheTwelveItemLimitIsNotEvaluatedOrReturned()
    {
        var ranked = Enumerable.Range(0, 12)
            .Select(i => Candidate(Track($"Unrelated Song {i}", id: $"wrong-{i}")))
            .Append(Candidate(Track("Northern Lights", id: "valid-thirteenth")))
            .ToArray();

        var availableToMatcher = YouTubeProvider.TakeRankedCandidates(ranked, YouTubeProvider.AlbumTrackCandidatesPerSearch);
        var result = await YouTubeProvider.ResolveAlbumTrackCandidatesAsync("The Example", "Northern Lights", 240,
            (_, _, _) => Task.FromResult(new YouTubeProvider.DetailedCandidateSearchResult(availableToMatcher, 39, 30, 0)),
            CancellationToken.None);

        Assert.Equal(12, availableToMatcher.Count);
        Assert.DoesNotContain(availableToMatcher, candidate => candidate.Track.ExternalId == "valid-thirteenth");
        Assert.Null(result.Track);
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> YieldBatchThenFail<T>(IReadOnlyList<T> first, Exception failure)
    {
        yield return first;
        await Task.Yield();
        throw failure;
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> YieldBatches<T>(
        IReadOnlyList<IReadOnlyList<T>> items,
        Action onContinuationRequested)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) onContinuationRequested();
            yield return items[i];
            if (i == items.Count - 1) onContinuationRequested();
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> YieldBatchThenCancel<T>(IReadOnlyList<T> first, CancellationTokenSource cancellation)
    {
        yield return first;
        await Task.Yield();
        cancellation.Cancel();
        cancellation.Token.ThrowIfCancellationRequested();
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
