using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Options;

namespace Listen.Api.Infrastructure.ListenBrainz;

/// <summary>Uses ListenBrainz Explore / LB Radio as the Track Radio discovery source.</summary>
public sealed class TrackRadioDiscoveryPipeline(
    IListenBrainzTrackRadioSource listenBrainz,
    IOptions<ListenBrainzOptions> options,
    ILogger<TrackRadioDiscoveryPipeline> logger,
    ITrackRadioCatalogLookup? catalogLookup = null,
    IListenBrainzClient? exploreClient = null)
{
    public Task<TrackRadioDiscoveryResult> DiscoverAsync(
        YouTubeCatalogTrack seed,
        string seedArtistName,
        string? seedArtistMbid,
        string baseUrl,
        int desiredCount,
        IReadOnlySet<string> excludedIdentifiers,
        CancellationToken cancellationToken = default) =>
        DiscoverAsync(Guid.Empty, "test-session", seed, seedArtistName, seedArtistMbid, baseUrl,
            desiredCount, excludedIdentifiers, seedTags: null, cancellationToken);

    public Task<TrackRadioDiscoveryResult> DiscoverAsync(
        Guid userId,
        string sessionId,
        YouTubeCatalogTrack seed,
        string seedArtistName,
        string? seedArtistMbid,
        string baseUrl,
        int desiredCount,
        IReadOnlySet<string> excludedIdentifiers,
        CancellationToken cancellationToken = default) =>
        DiscoverAsync(userId, sessionId, seed, seedArtistName, seedArtistMbid, baseUrl,
            desiredCount, excludedIdentifiers, seedTags: null, cancellationToken);

    public async Task<TrackRadioDiscoveryResult> DiscoverAsync(
        Guid userId,
        string sessionId,
        YouTubeCatalogTrack seed,
        string seedArtistName,
        string? seedArtistMbid,
        string baseUrl,
        int desiredCount,
        IReadOnlySet<string> excludedIdentifiers,
        IReadOnlyCollection<string>? seedTags,
        CancellationToken cancellationToken = default)
    {
        var desired = Math.Clamp(desiredCount, 1, 100);
        var seedKey = YouTubeProvider.BuildCanonicalTrackKey(seed.Artist, seed.Title);
        var seedBaseSongKey = RecommendationService.BuildBaseSongIdentityKey(seed);
        var candidates = Array.Empty<TrackRadioDiscoveryCandidate>();
        var resolvedCount = 0;
        var validCount = 0;
        var excludedCount = 0;
        var duplicateCount = 0;
        var temporarilyUnavailable = false;
        var hasMoreToProcess = false;
        TimeSpan? retryAfter = null;
        string? exploreReason = null;
        var exploreTemporarilyUnavailable = false;
        TimeSpan? exploreRetryAfter = null;
        var reason = !options.Value.TrackRadioEnabled ? "feature-disabled"
            : !Guid.TryParse(seedArtistMbid, out _) ? "seed-artist-mbid-unavailable"
            : "listenbrainz-empty";

        if (options.Value.TrackRadioEnabled && exploreClient is not null && catalogLookup is not null)
        {
            var explorePrompt = ListenBrainzExplorePromptBuilder.Build(seedArtistName, seedTags, mode: "easy");
            if (explorePrompt is null)
            {
                exploreReason = "explore-prompt-skipped";
            }
            else
            {
                try
                {
                    var exploreTracks = await exploreClient.GetExploreRadioAsync(
                        new ListenBrainzExploreRadioQuery(explorePrompt, "easy"),
                        cancellationToken);
                    var uniqueExplore = exploreTracks
                        .Where(t => !string.IsNullOrWhiteSpace(t.RecordingMbid)
                            && !string.IsNullOrWhiteSpace(t.Artist)
                            && !string.IsNullOrWhiteSpace(t.Title))
                        .GroupBy(t => t.RecordingMbid, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToArray();
                    if (uniqueExplore.Length == 0)
                    {
                        exploreReason = "explore-empty";
                    }
                    else
                    {
                        var exploreResolved = new List<TrackRadioDiscoveryCandidate>(Math.Min(desired, uniqueExplore.Length));
                        var seenTrackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var seenBaseSongKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var artistCounts = new Dictionary<string, int>(StringComparer.Ordinal);

                        foreach (var exploreTrack in uniqueExplore)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var candidateKey = YouTubeProvider.BuildCanonicalTrackKey(exploreTrack.Artist!, exploreTrack.Title!);
                            var candidateBaseKey = RecommendationService.BuildBaseSongIdentityKey(
                                new YouTubeCatalogTrack("youtube", "tmp", exploreTrack.Title!, exploreTrack.Artist!, string.Empty, 0, string.Empty, string.Empty));
                            if (candidateKey == seedKey || (!string.IsNullOrWhiteSpace(seedBaseSongKey) && candidateBaseKey == seedBaseSongKey))
                            {
                                excludedCount++;
                                continue;
                            }
                            if (seenTrackKeys.Contains(candidateKey) || (!string.IsNullOrWhiteSpace(candidateBaseKey) && seenBaseSongKeys.Contains(candidateBaseKey)))
                            {
                                duplicateCount++;
                                continue;
                            }

                            var playable = await catalogLookup.FindPlayableMatchAsync(
                                exploreTrack.Artist!,
                                exploreTrack.Title!,
                                lengthMs: null,
                                baseUrl,
                                cancellationToken);
                            if (playable is null || !TrackRadioProviderReference.HasValidShape(playable))
                                continue;

                            resolvedCount++;
                            validCount++;
                            if (IsSeedOrExcluded(playable, candidateArtistMbid: null, seedKey, seedBaseSongKey, seedArtistMbid, excludedIdentifiers))
                            {
                                excludedCount++;
                                continue;
                            }
                            var playableKey = YouTubeProvider.BuildCanonicalTrackKey(playable.Artist, playable.Title);
                            var playableBaseKey = RecommendationService.BuildBaseSongIdentityKey(playable);
                            if (!seenTrackKeys.Add(playableKey)
                                || (!string.IsNullOrWhiteSpace(playableBaseKey) && !seenBaseSongKeys.Add(playableBaseKey)))
                            {
                                duplicateCount++;
                                continue;
                            }

                            var artistKey = NormalizeArtist(playable.Artist);
                            artistCounts.TryGetValue(artistKey, out var count);
                            if (count >= 2) continue;
                            artistCounts[artistKey] = count + 1;

                            exploreResolved.Add(new TrackRadioDiscoveryCandidate(
                                playable,
                                TrackRadioCandidateSource.ListenBrainz,
                                RecordingMbid: exploreTrack.RecordingMbid,
                                RelatedArtistName: exploreTrack.Artist,
                                SeedArtistMbid: seedArtistMbid,
                                DiscoverySource: "explore-lb-radio"));

                            if (exploreResolved.Count >= desired)
                                break;
                        }

                        if (exploreResolved.Count > 0)
                        {
                            candidates = exploreResolved.ToArray();
                            reason = "explore-lb-radio";
                        }
                        else
                        {
                            exploreReason = "explore-empty";
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (ListenBrainzTimeoutException ex)
                {
                    exploreTemporarilyUnavailable = true;
                    exploreReason = "explore-temporarily-unavailable";
                    logger.LogWarning(ex, "TrackRadio ListenBrainz Explore timed out; falling back to artist radio. seedArtist={SeedArtist}", seedArtistName);
                }
                catch (ListenBrainzApiException ex)
                {
                    exploreTemporarilyUnavailable = true;
                    exploreRetryAfter = ex.RetryAfter;
                    exploreReason = "explore-temporarily-unavailable";
                    logger.LogWarning(ex, "TrackRadio ListenBrainz Explore failed with HTTP {StatusCode}; falling back to artist radio. seedArtist={SeedArtist}", ex.StatusCode, seedArtistName);
                }
                catch (Exception ex)
                {
                    exploreTemporarilyUnavailable = true;
                    exploreReason = "explore-temporarily-unavailable";
                    logger.LogWarning(ex, "TrackRadio ListenBrainz Explore failed; falling back to artist radio. seedArtist={SeedArtist}", seedArtistName);
                }
            }
        }

        if (options.Value.TrackRadioEnabled && candidates.Length == 0 && Guid.TryParse(seedArtistMbid, out _))
        {
            try
            {
                var discovery = await listenBrainz.DiscoverAsync(userId, sessionId, seedArtistMbid, baseUrl, cancellationToken);
                var resolved = discovery.Candidates;
                temporarilyUnavailable = discovery.TemporarilyUnavailable;
                hasMoreToProcess = discovery.HasMoreToProcess;
                retryAfter = discovery.RetryAfter;
                if (temporarilyUnavailable && !string.IsNullOrWhiteSpace(discovery.Reason))
                    reason = discovery.Reason;
                resolvedCount = resolved.Count;
                var valid = resolved
                    .Select(candidate => new TrackRadioDiscoveryCandidate(
                        candidate.Track,
                        TrackRadioCandidateSource.ListenBrainz,
                        candidate.RecordingMbid,
                        candidate.SimilarArtistMbid,
                        candidate.SimilarArtistName,
                        candidate.SeedArtistMbid,
                        candidate.TotalListenCount,
                        candidate.DiscoverySource))
                    .Where(candidate => TrackRadioProviderReference.HasValidShape(candidate.Track))
                    .ToArray();
                validCount = valid.Length;
                var afterExclusions = valid.Where(candidate => !IsSeedOrExcluded(
                    candidate.Track, candidate.RelatedArtistMbid, seedKey, seedBaseSongKey, seedArtistMbid, excludedIdentifiers)).ToArray();
                excludedCount = valid.Length - afterExclusions.Length;
                var unique = afterExclusions
                    .GroupBy(candidate => YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title), StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToArray();
                duplicateCount = afterExclusions.Length - unique.Length;

                var artistCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                candidates = unique.Where(candidate =>
                {
                    var artist = NormalizeArtist(candidate.Track.Artist);
                    artistCounts.TryGetValue(artist, out var count);
                    if (count >= 2) return false;
                    artistCounts[artist] = count + 1;
                    return true;
                }).ToArray();
                reason = discovery.Reason ?? (temporarilyUnavailable ? "discovery-temporarily-unavailable"
                    : candidates.Length == 0 ? "no-valid-listenbrainz-candidates" : "listenbrainz-lb-radio");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                reason = "listenbrainz-temporarily-unavailable";
                temporarilyUnavailable = true;
                logger.LogWarning(ex, "TrackRadio ListenBrainz discovery failed; no textual fallback will be used. seedArtistMbid={SeedArtistMbid}", seedArtistMbid);
            }
        }

        if (options.Value.TrackRadioEnabled && candidates.Length == 0 && exploreTemporarilyUnavailable)
        {
            temporarilyUnavailable = true;
            retryAfter ??= exploreRetryAfter;
            if (string.IsNullOrWhiteSpace(reason) || reason is "listenbrainz-empty" or "no-valid-listenbrainz-candidates" or "seed-artist-mbid-unavailable")
                reason = exploreReason ?? "explore-temporarily-unavailable";
        }
        else if (options.Value.TrackRadioEnabled && candidates.Length == 0 && exploreReason is not null
            && reason is "listenbrainz-empty" or "seed-artist-mbid-unavailable")
        {
            reason = exploreReason;
        }

        if (options.Value.TrackRadioEnabled && candidates.Length == 0 && catalogLookup is not null)
        {
            try
            {
                var fallbackCandidates = await catalogLookup.FindFallbackCandidatesAsync(
                    userId, seed, seedArtistName, excludedIdentifiers, desired, baseUrl, cancellationToken);
                if (fallbackCandidates.Count > 0)
                {
                    var uniqueFallback = fallbackCandidates
                        .Where(candidate => TrackRadioProviderReference.HasValidShape(candidate.Track))
                        .Where(candidate => !IsSeedOrExcluded(
                            candidate.Track, candidate.RelatedArtistMbid, seedKey, seedBaseSongKey, seedArtistMbid, excludedIdentifiers))
                        .GroupBy(candidate => YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title), StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.First())
                        .ToArray();
                    var fallbackArtistCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                    candidates = uniqueFallback.Where(candidate =>
                    {
                        var artist = NormalizeArtist(candidate.Track.Artist);
                        fallbackArtistCounts.TryGetValue(artist, out var count);
                        if (count >= 2) return false;
                        fallbackArtistCounts[artist] = count + 1;
                        return true;
                    }).ToArray();
                    if (candidates.Length > 0)
                    {
                        reason = candidates[0].DiscoverySource ?? "catalog-fallback";
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "TrackRadio catalog fallback failed. seedArtist={SeedArtist}", seedArtistName);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var counts = new TrackRadioDiscoveryCounts(
            resolvedCount, validCount, validCount - excludedCount, validCount - excludedCount - duplicateCount,
            candidates.Length);
        logger.LogInformation(
            "TrackRadio discovery seedArtist={SeedArtist} seedArtistMbid={SeedArtistMbid} source={Source} exploreStatus={ExploreStatus} resolved={Resolved} invalid={Invalid} excluded={Excluded} duplicates={Duplicates} afterArtistDiversity={AfterArtistDiversity} requested={Requested} finalCandidates={FinalCandidates}",
            seedArtistName, seedArtistMbid, reason, exploreReason ?? (reason == "explore-lb-radio" ? "explore-lb-radio" : "explore-not-used"), resolvedCount, resolvedCount - validCount, excludedCount, duplicateCount, candidates.Length, desired, candidates.Length);
        return new TrackRadioDiscoveryResult(candidates, counts, reason, temporarilyUnavailable, hasMoreToProcess, retryAfter);
    }

    private static bool IsSeedOrExcluded(
        YouTubeCatalogTrack track,
        string? candidateArtistMbid,
        string seedKey,
        string seedBaseSongKey,
        string? seedArtistMbid,
        IReadOnlySet<string> excluded) =>
        YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title) == seedKey
        || (!string.IsNullOrWhiteSpace(seedBaseSongKey)
            && RecommendationService.BuildBaseSongIdentityKey(track) == seedBaseSongKey)
        || !string.IsNullOrWhiteSpace(seedArtistMbid)
            && string.Equals(candidateArtistMbid, seedArtistMbid, StringComparison.OrdinalIgnoreCase)
        || excluded.Contains($"{track.Provider}::{track.ExternalId}");

    private static string NormalizeArtist(string? artist) =>
        YouTubeProvider.BuildCanonicalTrackKey(artist ?? string.Empty, string.Empty);
}
