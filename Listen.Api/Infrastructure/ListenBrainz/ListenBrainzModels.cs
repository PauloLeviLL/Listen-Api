using System.Net;
using System.Text.Json.Serialization;
using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Infrastructure.ListenBrainz;

public sealed record ListenBrainzRadioRecordingDto
{
    [JsonPropertyName("recording_mbid")]
    public string? RecordingMbid { get; init; }

    [JsonPropertyName("similar_artist_mbid")]
    public string? SimilarArtistMbid { get; init; }

    [JsonPropertyName("similar_artist_name")]
    public string? SimilarArtistName { get; init; }

    [JsonPropertyName("total_listen_count")]
    public long TotalListenCount { get; init; }
}

public sealed record ListenBrainzRadioCandidate(
    string? RecordingMbid,
    string? SimilarArtistMbid,
    string? SimilarArtistName,
    long TotalListenCount,
    string SeedArtistMbid,
    string DiscoverySource);

public sealed record ListenBrainzResolvedTrackCandidate(
    YouTubeCatalogTrack Track,
    string RecordingMbid,
    string SimilarArtistMbid,
    string SimilarArtistName,
    string SeedArtistMbid,
    long TotalListenCount,
    string DiscoverySource);

public enum TrackRadioCandidateSource
{
    CatalogFallback = 0,
    ListenBrainz = 1
}

public sealed record TrackRadioDiscoveryCandidate(
    YouTubeCatalogTrack Track,
    TrackRadioCandidateSource Source,
    string? RecordingMbid = null,
    string? RelatedArtistMbid = null,
    string? RelatedArtistName = null,
    string? SeedArtistMbid = null,
    long? TotalListenCount = null,
    string? DiscoverySource = null);

public sealed record TrackRadioDiscoveryCounts(
    int ListenBrainzResolved,
    int ListenBrainzValidReferences,
    int ListenBrainzAfterExclusions,
    int ListenBrainzAfterDeduplication,
    int ListenBrainzAfterDiversity);

public sealed record TrackRadioDiscoveryResult(
    IReadOnlyList<TrackRadioDiscoveryCandidate> Candidates,
    TrackRadioDiscoveryCounts Counts,
    string Reason = "unknown",
    bool TemporarilyUnavailable = false,
    bool HasMoreToProcess = false,
    TimeSpan? RetryAfter = null);

public sealed record ListenBrainzTrackRadioSourceResult(
    IReadOnlyList<ListenBrainzResolvedTrackCandidate> Candidates,
    bool TemporarilyUnavailable = false,
    bool HasMoreToProcess = false,
    TimeSpan? RetryAfter = null,
    string? Reason = null);

public sealed record TrackRadioBatchSelection(
    IReadOnlyList<TrackRadioDiscoveryCandidate> Candidates,
    bool HasMore);

public sealed record ListenBrainzRecordingMetadataDto
{
    [JsonPropertyName("artist")]
    public ListenBrainzRecordingArtistDto? Artist { get; init; }

    [JsonPropertyName("recording")]
    public ListenBrainzRecordingDetailsDto? Recording { get; init; }
}

public sealed record ListenBrainzRecordingArtistDto
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("artists")]
    public IReadOnlyList<ListenBrainzRecordingArtistCreditDto>? Artists { get; init; }
}

public sealed record ListenBrainzRecordingArtistCreditDto
{
    [JsonPropertyName("artist_mbid")]
    public string? ArtistMbid { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

public sealed record ListenBrainzRecordingDetailsDto
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("length")]
    public long? LengthMilliseconds { get; init; }
}

public sealed class ListenBrainzApiException : Exception
{
    public ListenBrainzApiException(string message, HttpStatusCode? statusCode = null, TimeSpan? retryAfter = null)
        : base(message)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode? StatusCode { get; }
    public TimeSpan? RetryAfter { get; }
}

public sealed class ListenBrainzTimeoutException(string message, Exception? innerException = null)
    : Exception(message, innerException);
