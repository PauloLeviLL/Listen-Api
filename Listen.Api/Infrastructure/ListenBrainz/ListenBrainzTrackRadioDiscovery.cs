using System.Globalization;
using System.Text;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Options;

namespace Listen.Api.Infrastructure.ListenBrainz;

public interface IListenBrainzTrackRadioSource
{
    Task<IReadOnlyList<ListenBrainzResolvedTrackCandidate>> DiscoverAsync(
        string? seedArtistMbid,
        string baseUrl,
        CancellationToken cancellationToken = default);
}

/// <summary>Discovers candidate recordings via ListenBrainz and resolves only strict official YouTube matches.</summary>
public sealed class ListenBrainzTrackRadioDiscovery(
    IListenBrainzClient client,
    IYouTubeProvider youtube,
    IOptions<ListenBrainzOptions> options,
    ILogger<ListenBrainzTrackRadioDiscovery> logger) : IListenBrainzTrackRadioSource
{
    public async Task<IReadOnlyList<ListenBrainzResolvedTrackCandidate>> DiscoverAsync(
        string? seedArtistMbid,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        if (!options.Value.TrackRadioEnabled || !Guid.TryParse(seedArtistMbid, out var seedId))
            return Array.Empty<ListenBrainzResolvedTrackCandidate>();

        try
        {
            var seed = seedId.ToString("D");
            var candidates = await client.GetArtistRadioAsync(seed, cancellationToken: cancellationToken);
            var identityValid = candidates
                .Where(c => Guid.TryParse(c.RecordingMbid, out _)
                    && Guid.TryParse(c.SimilarArtistMbid, out _)
                    && !string.Equals(c.SimilarArtistMbid, seed, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var uniqueRecordings = identityValid
                .GroupBy(c => c.RecordingMbid!, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();
            var unique = InterleaveArtists(uniqueRecordings, options.Value.MaxTrackRadioCandidatesToResolve);
            var diagnostics = new DiscoveryDiagnostics(candidates.Count, identityValid.Length,
                uniqueRecordings.Length, unique.Length);
            if (unique.Length == 0)
            {
                LogDiagnostics(seed, diagnostics, 0, 0);
                return Array.Empty<ListenBrainzResolvedTrackCandidate>();
            }

            var metadata = await client.GetRecordingMetadataAsync(
                unique.Select(c => c.RecordingMbid!).ToArray(), cancellationToken);
            var resolved = new List<ListenBrainzResolvedTrackCandidate>();
            var searchedEquivalentRecordings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toResolve = new List<(ListenBrainzRadioCandidate Candidate, ListenBrainzRecordingMetadataDto Details, string RelatedArtist)>();
            foreach (var candidate in unique)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!metadata.TryGetValue(candidate.RecordingMbid!, out var details)
                    || string.IsNullOrWhiteSpace(details.Recording?.Name)
                    || details.Artist?.Artists is not { Count: > 0 } credits)
                {
                    diagnostics.MetadataRejected++;
                    continue;
                }

                // Require a MusicBrainz credit matching the radio bucket and reject any seed credit.
                if (credits.Any(a => string.Equals(a.ArtistMbid, seed, StringComparison.OrdinalIgnoreCase)))
                {
                    diagnostics.SeedRecordingRejected++;
                    continue;
                }
                var relatedCredit = credits.FirstOrDefault(a =>
                    string.Equals(a.ArtistMbid, candidate.SimilarArtistMbid, StringComparison.OrdinalIgnoreCase));
                if (relatedCredit is null || string.IsNullOrWhiteSpace(relatedCredit.Name))
                {
                    diagnostics.RelatedArtistRejected++;
                    continue;
                }

                var equivalentRecordingKey = YouTubeProvider.BuildCanonicalTrackKey(relatedCredit.Name, details.Recording.Name);
                if (!searchedEquivalentRecordings.Add(equivalentRecordingKey))
                {
                    diagnostics.EquivalentSearchSuppressed++;
                    continue;
                }

                toResolve.Add((candidate, details, relatedCredit.Name));
            }

            foreach (var batch in toResolve.Chunk(5))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batchResults = await Task.WhenAll(batch.Select(async item =>
                {
                    IReadOnlyList<YouTubeCatalogTrack> matches;
                    try
                    {
                        var query = $"{item.RelatedArtist} {item.Details.Recording!.Name}";
                        matches = await youtube.SearchAsync(query, baseUrl, limit: 8, officialOnly: true, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "ListenBrainz playback resolution failed for recording {RecordingMbid}", item.Candidate.RecordingMbid);
                        return (Status: "failed", Candidate: (ListenBrainzResolvedTrackCandidate?)null);
                    }

                    var exact = matches.FirstOrDefault(track =>
                        string.Equals(track.Provider, "youtube", StringComparison.OrdinalIgnoreCase)
                        && MatchesStrictIdentity(track, item.RelatedArtist, item.Details.Recording!.Name!)
                        && !YouTubeProvider.IsOfficialOrVariantNoise(track.Title, track.Artist, track.DurationSeconds, string.Empty)
                        && (item.Details.Recording.LengthMilliseconds is not > 0
                            || track.DurationSeconds > 0 && Math.Abs(track.DurationSeconds - item.Details.Recording.LengthMilliseconds.Value / 1000d) <= 12));

                    if (exact is null)
                        return (Status: "no-match", Candidate: (ListenBrainzResolvedTrackCandidate?)null);

                    var normalizedTrack = exact with
                    {
                        Artist = item.RelatedArtist,
                        Title = item.Details.Recording!.Name!
                    };
                    return (Status: "matched", Candidate: (ListenBrainzResolvedTrackCandidate?)new ListenBrainzResolvedTrackCandidate(
                        normalizedTrack,
                        item.Candidate.RecordingMbid!,
                        item.Candidate.SimilarArtistMbid!,
                        item.RelatedArtist,
                        seed,
                        item.Candidate.TotalListenCount,
                        item.Candidate.DiscoverySource));
                }));

                foreach (var outcome in batchResults)
                {
                    if (outcome.Status == "failed") diagnostics.YouTubeSearchFailed++;
                    else if (outcome.Status == "no-match") diagnostics.NoStrictYouTubeMatch++;
                    else if (outcome.Candidate is not null) resolved.Add(outcome.Candidate);
                }
            }

            var deduplicated = resolved
                .GroupBy(t => YouTubeProvider.BuildCanonicalTrackKey(t.Track.Artist, t.Track.Title), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();
            LogDiagnostics(seed, diagnostics, resolved.Count, deduplicated.Length);
            return deduplicated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "ListenBrainz Track Radio discovery failed; no textual fallback will be used.");
            return Array.Empty<ListenBrainzResolvedTrackCandidate>();
        }
    }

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
