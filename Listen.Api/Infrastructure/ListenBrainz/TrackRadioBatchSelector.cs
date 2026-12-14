using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Infrastructure.ListenBrainz;

/// <summary>
/// Selects from the candidates resolved in the current request. HasMore means this in-memory
/// result has additional usable candidates; it does not imply source pagination or more upstream data.
/// </summary>
public sealed class TrackRadioBatchSelector(ILogger<TrackRadioBatchSelector> logger)
{
    public TrackRadioBatchSelection Select(
        IEnumerable<TrackRadioDiscoveryCandidate> ranked,
        int limit,
        IReadOnlySet<string> excludedIdentifiers)
    {
        var available = ranked
            .Where(candidate => !excludedIdentifiers.Contains($"{candidate.Track.Provider}::{candidate.Track.ExternalId}"))
            .Where(candidate => TrackRadioProviderReference.HasValidShape(candidate.Track))
            .ToArray();
        var selected = available.Take(Math.Clamp(limit, 1, 100)).ToArray();

        foreach (var candidate in selected)
        {
            logger.LogInformation(
                "TrackRadio recommendation source={Source} recordingMbid={RecordingMbid} relatedArtistMbid={RelatedArtistMbid} relatedArtist={RelatedArtist} provider={Provider}",
                candidate.Source,
                candidate.RecordingMbid,
                candidate.RelatedArtistMbid,
                candidate.RelatedArtistName,
                candidate.Track.Provider);
        }

        return new TrackRadioBatchSelection(selected, available.Length > selected.Length);
    }
}
