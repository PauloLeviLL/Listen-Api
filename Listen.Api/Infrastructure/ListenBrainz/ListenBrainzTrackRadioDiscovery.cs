using System.Globalization;
using System.Text;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Options;

namespace Listen.Api.Infrastructure.ListenBrainz;

public interface IListenBrainzTrackRadioSource
{
    Task<ListenBrainzTrackRadioSourceResult> DiscoverAsync(
        Guid userId,
        string sessionId,
        string? seedArtistMbid,
        string baseUrl,
        CancellationToken cancellationToken = default);
}

/// <summary>Discovers candidate recordings via ListenBrainz and resolves only strict official YouTube matches.</summary>
public sealed class ListenBrainzTrackRadioDiscovery(
    IListenBrainzClient client,
    IYouTubeProvider youtube,
    TrackRadioDiscoverySessionStore sessions,
    IOptions<ListenBrainzOptions> options,
    ILogger<ListenBrainzTrackRadioDiscovery> logger,
    ITrackRadioCatalogLookup? catalogLookup = null) : IListenBrainzTrackRadioSource
{
    public Task<ListenBrainzTrackRadioSourceResult> DiscoverAsync(
        string? seedArtistMbid,
        string baseUrl,
        CancellationToken cancellationToken = default) =>
        DiscoverAsync(Guid.Empty, "test-session", seedArtistMbid, baseUrl, cancellationToken);

    public async Task<ListenBrainzTrackRadioSourceResult> DiscoverAsync(
        Guid userId,
        string sessionId,
        string? seedArtistMbid,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        if (!options.Value.TrackRadioEnabled || !Guid.TryParse(seedArtistMbid, out var seedId))
            return new ListenBrainzTrackRadioSourceResult(Array.Empty<ListenBrainzResolvedTrackCandidate>());

        var seed = seedId.ToString("D");
        TrackRadioSessionSeedScope seedScope;
        try
        {
            seedScope = await sessions.GetSeedScopeAsync(userId, sessionId, seed,
                () => client.GetArtistRadioAsync(seed, cancellationToken: cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TrackRadio ListenBrainz root seed lookup failed. sessionId={SessionId}", sessionId);
            return new ListenBrainzTrackRadioSourceResult(Array.Empty<ListenBrainzResolvedTrackCandidate>(), true,
                Reason: "listenbrainz-temporarily-unavailable");
        }
        if (!seedScope.IsAllowed)
            return new ListenBrainzTrackRadioSourceResult(Array.Empty<ListenBrainzResolvedTrackCandidate>(),
                Reason: seedScope.Reason ?? "seed-outside-root-neighborhood");

        TrackRadioDiscoverySessionState? stateSnapshot = null;
        try
        {
        return await sessions.ExecuteAsync(userId, sessionId, seed, async state =>
        {
            stateSnapshot = state;
            var rawCandidates = state.SourceCandidates;
            if (rawCandidates is null)
            {
                try
                {
                    rawCandidates = seedScope.InitialCandidates
                        ?? await client.GetArtistRadioAsync(seed, cancellationToken: cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "TrackRadio ListenBrainz source temporarily unavailable. sessionId={SessionId}", sessionId);
                    return new ListenBrainzTrackRadioSourceResult(state.ResolvedCandidates.ToArray(), true,
                        Reason: "listenbrainz-temporarily-unavailable");
                }
                var identityValid = rawCandidates
                    .Where(c => Guid.TryParse(c.RecordingMbid, out _)
                        && Guid.TryParse(c.SimilarArtistMbid, out _)
                        && !string.Equals(c.SimilarArtistMbid, seed, StringComparison.OrdinalIgnoreCase))
                    .Where(c => seedScope.RelatedArtistMbids.Contains(c.SimilarArtistMbid!))
                    .GroupBy(c => c.RecordingMbid!, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToArray();
                state.SourceCandidates = rawCandidates = InterleaveArtists(identityValid, identityValid.Length);
            }

            var start = state.NextCandidateIndex;
            var batch = rawCandidates.Skip(start).Take(options.Value.MaxTrackRadioCandidatesToResolve).ToArray();
            IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto> metadata;
            try
            {
                metadata = batch.Length == 0
                    ? new Dictionary<string, ListenBrainzRecordingMetadataDto>()
                    : await client.GetRecordingMetadataAsync(batch.Select(c => c.RecordingMbid!).ToArray(), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "TrackRadio MusicBrainz metadata temporarily unavailable. sessionId={SessionId}", sessionId);
                return new ListenBrainzTrackRadioSourceResult(state.ResolvedCandidates.ToArray(), true,
                    state.NextCandidateIndex < rawCandidates.Count, Reason: "musicbrainz-temporarily-unavailable");
            }
            var diagnostics = new DiscoveryDiagnostics(rawCandidates.Count, rawCandidates.Count, rawCandidates.Count, batch.Length);
            var temporarilyUnavailable = false;
            var youtubeRateLimited = false;
            var deferredBeforeBreak = false;
            string? temporaryReason = null;
            TimeSpan? retryAfter = null;

            for (var index = 0; index < batch.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = batch[index];
                if (state.ProcessedRecordingMbids.Contains(candidate.RecordingMbid!))
                {
                    if (!deferredBeforeBreak)
                        state.NextCandidateIndex = start + index + 1;
                    continue;
                }
                if (!metadata.TryGetValue(candidate.RecordingMbid!, out var details)
                    || string.IsNullOrWhiteSpace(details.Recording?.Name)
                    || details.Artist?.Artists is not { Count: > 0 } credits)
                {
                    diagnostics.MetadataRejected++;
                    MarkProcessed(state, candidate);
                    if (!deferredBeforeBreak)
                        state.NextCandidateIndex = start + index + 1;
                    continue;
                }
                if (credits.Any(a => string.Equals(a.ArtistMbid, seed, StringComparison.OrdinalIgnoreCase)))
                {
                    diagnostics.SeedRecordingRejected++;
                    MarkProcessed(state, candidate);
                    if (!deferredBeforeBreak)
                        state.NextCandidateIndex = start + index + 1;
                    continue;
                }
                var relatedCredit = credits.FirstOrDefault(a =>
                    string.Equals(a.ArtistMbid, candidate.SimilarArtistMbid, StringComparison.OrdinalIgnoreCase));
                if (relatedCredit is null || string.IsNullOrWhiteSpace(relatedCredit.Name))
                {
                    diagnostics.RelatedArtistRejected++;
                    MarkProcessed(state, candidate);
                    if (!deferredBeforeBreak)
                        state.NextCandidateIndex = start + index + 1;
                    continue;
                }

                var equivalentKey = YouTubeProvider.BuildCanonicalTrackKey(relatedCredit.Name, details.Recording.Name);
                if (state.SearchedTrackKeys.Contains(equivalentKey))
                {
                    diagnostics.EquivalentSearchSuppressed++;
                    MarkProcessed(state, candidate);
                    if (!deferredBeforeBreak)
                        state.NextCandidateIndex = start + index + 1;
                    continue;
                }

                YouTubeCatalogTrack? exact = catalogLookup is not null
                    ? await catalogLookup.FindPlayableMatchAsync(
                        relatedCredit.Name,
                        details.Recording.Name,
                        details.Recording.LengthMilliseconds,
                        baseUrl,
                        cancellationToken)
                    : null;

                if (exact is not null)
                {
                    state.SearchedTrackKeys.Add(equivalentKey);
                    MarkProcessed(state, candidate);
                    if (!deferredBeforeBreak)
                        state.NextCandidateIndex = start + index + 1;
                }
                else
                {
                    if (youtubeRateLimited)
                    {
                        deferredBeforeBreak = true;
                        continue;
                    }

                    IReadOnlyList<YouTubeCatalogTrack> matches;
                    try
                    {
                        matches = await youtube.SearchAsync($"{relatedCredit.Name} {details.Recording.Name}", baseUrl,
                            limit: 8, officialOnly: true, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (YoutubeExplode.Exceptions.RequestLimitExceededException ex)
                    {
                        temporarilyUnavailable = true;
                        youtubeRateLimited = true;
                        temporaryReason = "youtube-rate-limited";
                        deferredBeforeBreak = true;
                        logger.LogWarning(ex, "TrackRadio YouTube candidate search was rate limited; remaining candidates were deferred. sessionId={SessionId}", sessionId);
                        if (catalogLookup is null) break;
                        continue;
                    }
                    catch (YouTubeTemporarilyUnavailableException ex)
                    {
                        temporarilyUnavailable = true;
                        youtubeRateLimited = true;
                        temporaryReason = "youtube-rate-limited";
                        retryAfter = ex.RetryAfter;
                        deferredBeforeBreak = true;
                        logger.LogWarning(ex, "TrackRadio YouTube candidate search was temporarily unavailable; remaining candidates were deferred. sessionId={SessionId}", sessionId);
                        if (catalogLookup is null) break;
                        continue;
                    }
                    catch (YouTubeRateLimitCircuitOpenException ex)
                    {
                        temporarilyUnavailable = true;
                        youtubeRateLimited = true;
                        temporaryReason = "youtube-rate-limited";
                        retryAfter = ex.RetryAfter;
                        deferredBeforeBreak = true;
                        logger.LogWarning(ex, "TrackRadio YouTube candidate search was deferred by the provider rate-limit circuit. sessionId={SessionId}", sessionId);
                        if (catalogLookup is null) break;
                        continue;
                    }
                    catch (Exception ex)
                    {
                        diagnostics.YouTubeSearchFailed++;
                        MarkProcessed(state, candidate);
                        if (!deferredBeforeBreak)
                            state.NextCandidateIndex = start + index + 1;
                        logger.LogWarning(ex, "TrackRadio YouTube candidate search failed for recording {RecordingMbid}; continuing with remaining candidates. sessionId={SessionId}", candidate.RecordingMbid, sessionId);
                        continue;
                    }

                    state.SearchedTrackKeys.Add(equivalentKey);
                    MarkProcessed(state, candidate);
                    if (!deferredBeforeBreak)
                        state.NextCandidateIndex = start + index + 1;
                    exact = matches.FirstOrDefault(track =>
                        string.Equals(track.Provider, "youtube", StringComparison.OrdinalIgnoreCase)
                        && MatchesStrictIdentity(track, relatedCredit.Name, details.Recording.Name!)
                        && !YouTubeProvider.IsOfficialOrVariantNoise(track.Title, track.Artist, track.DurationSeconds, string.Empty)
                        && (details.Recording.LengthMilliseconds is not > 0
                            || track.DurationSeconds > 0 && Math.Abs(track.DurationSeconds - details.Recording.LengthMilliseconds.Value / 1000d) <= 12));
                    if (exact is null)
                    {
                        diagnostics.NoStrictYouTubeMatch++;
                        continue;
                    }
                }

                var normalizedTrack = exact with { Artist = relatedCredit.Name, Title = details.Recording.Name! };
                var resolved = new ListenBrainzResolvedTrackCandidate(normalizedTrack, candidate.RecordingMbid!,
                    candidate.SimilarArtistMbid!, relatedCredit.Name, seed, candidate.TotalListenCount, candidate.DiscoverySource);
                if (state.ResolvedCandidates.All(item => !string.Equals(
                        YouTubeProvider.BuildCanonicalTrackKey(item.Track.Artist, item.Track.Title),
                        YouTubeProvider.BuildCanonicalTrackKey(normalizedTrack.Artist, normalizedTrack.Title),
                        StringComparison.OrdinalIgnoreCase)))
                    state.ResolvedCandidates.Add(resolved);
            }

            var final = state.ResolvedCandidates.ToArray();
            LogDiagnostics(seed, diagnostics, final.Length, final.Length);
            logger.LogInformation("TrackRadio discovery session sessionId={SessionId} userId={UserId} seedArtistMbid={SeedArtistMbid} raw={Raw} processed={Processed} resolved={Resolved} nextCandidateIndex={NextCandidateIndex} hasMoreToProcess={HasMoreToProcess} temporarilyUnavailable={TemporarilyUnavailable}",
                sessionId, userId, seed, rawCandidates.Count, state.NextCandidateIndex, final.Length,
                state.NextCandidateIndex, state.NextCandidateIndex < rawCandidates.Count, temporarilyUnavailable);
            var reason = temporarilyUnavailable ? temporaryReason ?? "youtube-temporarily-unavailable" : null;
            return new ListenBrainzTrackRadioSourceResult(final, temporarilyUnavailable,
                state.NextCandidateIndex < rawCandidates.Count, retryAfter, reason);
        }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TrackRadio discovery session failed. sessionId={SessionId}", sessionId);
            return new ListenBrainzTrackRadioSourceResult(stateSnapshot?.ResolvedCandidates.ToArray()
                ?? Array.Empty<ListenBrainzResolvedTrackCandidate>(), true,
                stateSnapshot?.SourceCandidates is { } candidates
                    && stateSnapshot.NextCandidateIndex < candidates.Count,
                Reason: "discovery-temporarily-unavailable");
        }
    }

    private static void MarkProcessed(TrackRadioDiscoverySessionState state, ListenBrainzRadioCandidate candidate) =>
        state.ProcessedRecordingMbids.Add(candidate.RecordingMbid!);

    private void LogDiagnostics(string seedArtistMbid, DiscoveryDiagnostics diagnostics, int resolved, int deduplicated) =>
        logger.LogInformation(
            "TrackRadio ListenBrainz seedArtistMbid={SeedArtistMbid} raw={Raw} invalidOrSeedArtist={InvalidOrSeedArtist} duplicateRecordings={DuplicateRecordings} cappedByResolveLimit={CappedByResolveLimit} metadataRejected={MetadataRejected} seedRecordingsRejected={SeedRecordingsRejected} relatedArtistRejected={RelatedArtistRejected} equivalentSearchSuppressed={EquivalentSearchSuppressed} youtubeSearchFailed={YouTubeSearchFailed} noStrictYouTubeMatch={NoStrictYouTubeMatch} resolved={Resolved} duplicatePlayableTracks={DuplicatePlayableTracks} finalResolved={FinalResolved}",
            seedArtistMbid,
            diagnostics.Raw,
            diagnostics.Raw - diagnostics.IdentityValid,
            diagnostics.IdentityValid - diagnostics.UniqueRecordings,
            diagnostics.UniqueRecordings - diagnostics.SelectedForResolution,
            diagnostics.MetadataRejected,
            diagnostics.SeedRecordingRejected,
            diagnostics.RelatedArtistRejected,
            diagnostics.EquivalentSearchSuppressed,
            diagnostics.YouTubeSearchFailed,
            diagnostics.NoStrictYouTubeMatch,
            resolved,
            resolved - deduplicated,
            deduplicated);

    private sealed class DiscoveryDiagnostics(int raw, int identityValid, int uniqueRecordings, int selectedForResolution)
    {
        public int Raw { get; } = raw;
        public int IdentityValid { get; } = identityValid;
        public int UniqueRecordings { get; } = uniqueRecordings;
        public int SelectedForResolution { get; } = selectedForResolution;
        public int MetadataRejected { get; set; }
        public int SeedRecordingRejected { get; set; }
        public int RelatedArtistRejected { get; set; }
        public int EquivalentSearchSuppressed { get; set; }
        public int YouTubeSearchFailed { get; set; }
        public int NoStrictYouTubeMatch { get; set; }
    }

    private static bool MatchesStrictIdentity(YouTubeCatalogTrack track, string expectedArtist, string expectedTitle)
    {
        if (SameArtistIdentity(track.Artist, expectedArtist) && SameIdentity(track.Title, expectedTitle))
            return true;

        var separators = new[] { " - ", " – ", " — " };
        foreach (var sep in separators)
        {
            var idx = track.Title.IndexOf(sep, StringComparison.Ordinal);
            if (idx <= 0) continue;
            var left = track.Title[..idx];
            var right = track.Title[(idx + sep.Length)..];
            if (SameArtistIdentity(left, expectedArtist) && SameIdentity(right, expectedTitle))
                return true;
        }

        return false;
    }

    private static bool SameArtistIdentity(string? left, string? right) =>
        NormalizeArtistSuffix(left) == NormalizeArtistSuffix(right);

    private static string NormalizeArtistSuffix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var trimmed = value.Trim();
        if (trimmed.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^" - Topic".Length].Trim();
        if (trimmed.EndsWith("VEVO", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
            trimmed = trimmed[..^4].Trim();
        return Normalize(trimmed);
    }

    private static bool SameIdentity(string? left, string? right) => Normalize(left) == Normalize(right);

    private static ListenBrainzRadioCandidate[] InterleaveArtists(
        IEnumerable<ListenBrainzRadioCandidate> candidates,
        int limit)
    {
        var buckets = candidates
            .GroupBy(candidate => candidate.SimilarArtistMbid!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new Queue<ListenBrainzRadioCandidate>(group))
            .ToArray();
        var selected = new List<ListenBrainzRadioCandidate>(Math.Min(limit, candidates.Count()));
        while (selected.Count < limit)
        {
            var added = false;
            foreach (var bucket in buckets)
            {
                if (bucket.Count == 0) continue;
                selected.Add(bucket.Dequeue());
                added = true;
                if (selected.Count == limit) break;
            }
            if (!added) break;
        }
        return selected.ToArray();
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(ch))
                builder.Append(char.ToLowerInvariant(ch));
        return builder.ToString();
    }
}
