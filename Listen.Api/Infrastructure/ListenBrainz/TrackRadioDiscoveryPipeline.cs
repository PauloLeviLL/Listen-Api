using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Options;

namespace Listen.Api.Infrastructure.ListenBrainz;

/// <summary>Uses ListenBrainz LB Radio as the only Track Radio discovery source.</summary>
public sealed class TrackRadioDiscoveryPipeline(
    IListenBrainzTrackRadioSource listenBrainz,
    IOptions<ListenBrainzOptions> options,
    ILogger<TrackRadioDiscoveryPipeline> logger,
    ITrackRadioCatalogLookup? catalogLookup = null)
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
            desiredCount, excludedIdentifiers, cancellationToken);

    public async Task<TrackRadioDiscoveryResult> DiscoverAsync(
        Guid userId,
        string sessionId,
        YouTubeCatalogTrack seed,
        string seedArtistName,
        string? seedArtistMbid,
        string baseUrl,
        int desiredCount,
        IReadOnlySet<string> excludedIdentifiers,
        CancellationToken cancellationToken = default)
    {
        var desired = Math.Clamp(desiredCount, 1, 100);
        var seedKey = YouTubeProvider.BuildCanonicalTrackKey(seed.Artist, seed.Title);
        var candidates = Array.Empty<TrackRadioDiscoveryCandidate>();
        var resolvedCount = 0;
        var validCount = 0;
        var excludedCount = 0;
        var duplicateCount = 0;
        var temporarilyUnavailable = false;
        var hasMoreToProcess = false;
        TimeSpan? retryAfter = null;
        var reason = !options.Value.TrackRadioEnabled ? "feature-disabled"
            : !Guid.TryParse(seedArtistMbid, out _) ? "seed-artist-mbid-unavailable"
            : "listenbrainz-empty";

        if (options.Value.TrackRadioEnabled && Guid.TryParse(seedArtistMbid, out _))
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
                    candidate.Track, candidate.RelatedArtistMbid, seedKey, seedArtistMbid, excludedIdentifiers)).ToArray();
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
                            candidate.Track, candidate.RelatedArtistMbid, seedKey, seedArtistMbid, excludedIdentifiers))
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
            "TrackRadio discovery seedArtist={SeedArtist} seedArtistMbid={SeedArtistMbid} source={Source} resolved={Resolved} invalid={Invalid} excluded={Excluded} duplicates={Duplicates} afterArtistDiversity={AfterArtistDiversity} requested={Requested} finalCandidates={FinalCandidates}",
            seedArtistName, seedArtistMbid, reason, resolvedCount, resolvedCount - validCount, excludedCount, duplicateCount, candidates.Length, desired, candidates.Length);
        return new TrackRadioDiscoveryResult(candidates, counts, reason, temporarilyUnavailable, hasMoreToProcess, retryAfter);
    }

    private static bool IsSeedOrExcluded(
        YouTubeCatalogTrack track,
        string? candidateArtistMbid,
        string seedKey,
        string? seedArtistMbid,
        IReadOnlySet<string> excluded) =>
        YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title) == seedKey
        || !string.IsNullOrWhiteSpace(seedArtistMbid)
            && string.Equals(candidateArtistMbid, seedArtistMbid, StringComparison.OrdinalIgnoreCase)
        || excluded.Contains($"{track.Provider}::{track.ExternalId}");

    private static string NormalizeArtist(string? artist) =>
        YouTubeProvider.BuildCanonicalTrackKey(artist ?? string.Empty, string.Empty);
}
