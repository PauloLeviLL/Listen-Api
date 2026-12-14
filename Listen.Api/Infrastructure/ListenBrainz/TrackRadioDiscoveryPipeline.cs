using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Options;

namespace Listen.Api.Infrastructure.ListenBrainz;

/// <summary>Runs ListenBrainz first and invokes legacy discovery only when LB is ineligible or below threshold.</summary>
public sealed class TrackRadioDiscoveryPipeline(
    IListenBrainzTrackRadioSource listenBrainz,
    IOptions<ListenBrainzOptions> options,
    ILogger<TrackRadioDiscoveryPipeline> logger)
{
    public async Task<TrackRadioDiscoveryResult> DiscoverAsync(
        YouTubeCatalogTrack seed,
        string seedArtistName,
        string? seedArtistMbid,
        string baseUrl,
        int desiredCount,
        IReadOnlySet<string> excludedIdentifiers,
        Func<int, CancellationToken, Task<IReadOnlyList<YouTubeCatalogTrack>>> legacyDiscovery,
        CancellationToken cancellationToken = default)
    {
        var desired = Math.Clamp(desiredCount, 1, 100);
        var seedKey = YouTubeProvider.BuildCanonicalTrackKey(seed.Artist, seed.Title);
        var seedArtistKey = NormalizeArtist(seedArtistName);
        var excluded = new HashSet<string>(excludedIdentifiers, StringComparer.OrdinalIgnoreCase);
        var fromListenBrainz = Array.Empty<TrackRadioDiscoveryCandidate>();
        var lbResolved = 0;
        var lbValidReferences = 0;
        var lbAfterExclusions = 0;
        var lbAfterDeduplication = 0;
        var lbAfterDiversity = 0;

        if (options.Value.TrackRadioEnabled && Guid.TryParse(seedArtistMbid, out _))
        {
            IReadOnlyList<ListenBrainzResolvedTrackCandidate> resolved;
            try
            {
                resolved = await listenBrainz.DiscoverAsync(seedArtistMbid, baseUrl, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "ListenBrainz Track Radio source failed; continuing with legacy discovery.");
                resolved = Array.Empty<ListenBrainzResolvedTrackCandidate>();
            }
            lbResolved = resolved.Count;
            var withValidReferences = resolved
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
            lbValidReferences = withValidReferences.Length;
            var afterExclusions = withValidReferences
                .Where(candidate => !IsSeedOrExcluded(
                    candidate.Track, candidate.RelatedArtistMbid, candidate.RelatedArtistName,
                    seedKey, seedArtistMbid, seedArtistKey, excluded))
                .ToArray();
            lbAfterExclusions = afterExclusions.Length;
            fromListenBrainz = afterExclusions
                .GroupBy(candidate => YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray();
            lbAfterDeduplication = fromListenBrainz.Length;

            var threshold = Math.Min(desired, options.Value.MinimumValidTrackRadioCandidates);
            lbAfterDiversity = CountAfterArtistDiversityCap(fromListenBrainz);
            if (lbAfterDiversity >= threshold)
            {
                var counts = new TrackRadioDiscoveryCounts(
                    lbResolved, lbValidReferences, lbAfterExclusions, lbAfterDeduplication,
                    lbAfterDiversity, 0, 0, 0, fromListenBrainz.Length);
                LogSummary(seedArtistMbid, counts, fallbackUsed: false, legacyRequestedLimit: 0);
                return new TrackRadioDiscoveryResult(fromListenBrainz, counts, false, 0);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var remaining = Math.Max(1, desired - lbAfterDiversity);
        var legacyRequestedLimit = Math.Clamp(remaining * 3, 1, 100);
        var legacy = await legacyDiscovery(legacyRequestedLimit, cancellationToken);
        var legacyReturned = legacy.Count;
        var legacyValidReferences = legacy
            .Where(TrackRadioProviderReference.HasValidShape)
            .ToArray();
        var legacyAfterExclusions = legacyValidReferences
            .Select(track => new TrackRadioDiscoveryCandidate(track, TrackRadioCandidateSource.LegacyDiscovery))
            .Where(candidate => !IsSeedOrExcluded(
                candidate.Track, null, candidate.Track.Artist,
                seedKey, seedArtistMbid, seedArtistKey, excluded))
            .ToArray();

        var combined = new List<TrackRadioDiscoveryCandidate>(fromListenBrainz);
        combined.AddRange(legacyAfterExclusions);

        var deduplicated = combined
            .GroupBy(candidate => YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var finalCounts = new TrackRadioDiscoveryCounts(
            lbResolved, lbValidReferences, lbAfterExclusions, lbAfterDeduplication,
            lbAfterDiversity, legacyReturned, legacyValidReferences.Length,
            legacyAfterExclusions.Length, deduplicated.Length);
        LogSummary(seedArtistMbid, finalCounts, fallbackUsed: true, legacyRequestedLimit);
        return new TrackRadioDiscoveryResult(deduplicated, finalCounts, true, legacyRequestedLimit);
    }

    private void LogSummary(
        string? seedArtistMbid,
        TrackRadioDiscoveryCounts counts,
        bool fallbackUsed,
        int legacyRequestedLimit) =>
        logger.LogInformation(
            "TrackRadio discovery seedArtistMbid={SeedArtistMbid} lbResolved={LbResolved} lbInvalidReferences={LbInvalidReferences} lbExcluded={LbExcluded} lbDuplicates={LbDuplicates} lbRemovedByArtistDiversity={LbRemovedByArtistDiversity} lbEffective={LbEffective} legacyFallbackUsed={LegacyFallbackUsed} legacyRequestedLimit={LegacyRequestedLimit} legacyReturned={LegacyReturned} legacyInvalidReferences={LegacyInvalidReferences} legacyExcluded={LegacyExcluded} combinedDuplicates={CombinedDuplicates} finalCandidates={FinalCandidates}",
            seedArtistMbid,
            counts.ListenBrainzResolved,
            counts.ListenBrainzResolved - counts.ListenBrainzValidReferences,
            counts.ListenBrainzValidReferences - counts.ListenBrainzAfterExclusions,
            counts.ListenBrainzAfterExclusions - counts.ListenBrainzAfterDeduplication,
            counts.ListenBrainzAfterDeduplication - counts.ListenBrainzAfterDiversity,
            counts.ListenBrainzAfterDiversity,
            fallbackUsed,
            legacyRequestedLimit,
            counts.LegacyReturned,
            counts.LegacyReturned - counts.LegacyValidReferences,
            counts.LegacyValidReferences - counts.LegacyAfterExclusions,
            counts.ListenBrainzAfterDeduplication + counts.LegacyAfterExclusions - counts.CombinedAfterDeduplication,
            counts.CombinedAfterDeduplication);

    private static int CountAfterArtistDiversityCap(IEnumerable<TrackRadioDiscoveryCandidate> candidates) =>
        candidates.GroupBy(candidate => NormalizeArtist(candidate.Track.Artist), StringComparer.Ordinal)
            .Sum(group => Math.Min(2, group.Count()));

    private static bool IsSeedOrExcluded(
        YouTubeCatalogTrack track,
        string? candidateArtistMbid,
        string? candidateArtistName,
        string seedKey,
        string? seedArtistMbid,
        string seedArtistKey,
        IReadOnlySet<string> excluded) =>
        YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title) == seedKey
        || !string.IsNullOrWhiteSpace(seedArtistMbid)
            && string.Equals(candidateArtistMbid, seedArtistMbid, StringComparison.OrdinalIgnoreCase)
        || string.Equals(NormalizeArtist(candidateArtistName), seedArtistKey, StringComparison.Ordinal)
        || excluded.Contains($"{track.Provider}::{track.ExternalId}");

    private static string NormalizeArtist(string? artist) =>
        YouTubeProvider.BuildCanonicalTrackKey(artist ?? string.Empty, string.Empty);
}
