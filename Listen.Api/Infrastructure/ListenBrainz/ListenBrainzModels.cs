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

public sealed record ListenBrainzTagRadioQuery(
    IReadOnlyList<string> Tags,
    string Operator = "OR",
    int Count = 25,
    int PopularityBegin = 0,
    int PopularityEnd = 100)
{
    public IReadOnlyList<string> NormalizeTags() =>
        (Tags ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();

    public string NormalizeOperator() =>
        (Operator ?? "OR").Trim().ToUpperInvariant();

    public void Validate()
    {
        if (NormalizeTags().Count == 0)
            throw new ArgumentException("At least one non-empty tag is required.", nameof(Tags));
        var op = NormalizeOperator();
        if (op is not ("AND" or "OR"))
            throw new ArgumentException("Operator must be AND or OR.", nameof(Operator));
        if (Count is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(Count), "Must be between 1 and 100.");
        if (PopularityBegin is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(PopularityBegin), "Must be between 0 and 100.");
        if (PopularityEnd is < 0 or > 100 || PopularityBegin >= PopularityEnd)
            throw new ArgumentOutOfRangeException(nameof(PopularityEnd), "Must be between 0 and 100 and greater than PopularityBegin.");
    }
}

public sealed record ListenBrainzTagRadioRecordingDto
{
    [JsonPropertyName("recording_mbid")]
    public string? RecordingMbid { get; init; }

    [JsonPropertyName("percent")]
    public double Percent { get; init; }

    [JsonPropertyName("tag_count")]
    public int TagCount { get; init; }
}

public sealed record ListenBrainzTagRadioCandidate(
    string RecordingMbid,
    double Percent,
    int TagCount,
    IReadOnlyList<string> QueryTags,
    string Operator);

public sealed record ListenBrainzExploreRadioQuery(
    string Prompt,
    string Mode = "easy")
{
    public const int MaxPromptLength = 240;

    public string NormalizeMode() =>
        (Mode ?? "easy").Trim().ToLowerInvariant();

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Prompt))
            throw new ArgumentException("Explore prompt is required.", nameof(Prompt));
        if (Prompt.Trim().Length > MaxPromptLength)
            throw new ArgumentException($"Explore prompt exceeds {MaxPromptLength} characters.", nameof(Prompt));
        var mode = NormalizeMode();
        if (mode is not ("easy" or "medium" or "hard"))
            throw new ArgumentException("ListenBrainz mode must be easy, medium, or hard.", nameof(Mode));
    }
}

public sealed record ListenBrainzExploreRadioTrack(
    string RecordingMbid,
    string? Title,
    string? Artist,
    string Prompt);

public static class ListenBrainzExplorePromptBuilder
{
    public const int MaxTags = 3;
    public const int MaxPromptLength = ListenBrainzExploreRadioQuery.MaxPromptLength;

    /// <summary>
    /// Constrói um prompt seguro para <c>GET /1/explore/lb-radio</c> usando apenas
    /// artista validado e tags normalizadas. Remove caracteres de sintaxe para evitar
    /// injeção de diretivas adicionais no prompt.
    /// </summary>
    public static string? Build(
        string? artistName,
        IReadOnlyCollection<string>? tags = null,
        string mode = "easy")
    {
        var cleanArtist = SanitizeToken(artistName);
        if (string.IsNullOrWhiteSpace(cleanArtist))
            return null;

        var safeMode = (mode ?? "easy").Trim().ToLowerInvariant() switch
        {
            "medium" => "medium",
            "hard" => "hard",
            _ => "easy"
        };

        var artistTerm = $"artist:({cleanArtist}):3:{safeMode}";
        if (artistTerm.Length > MaxPromptLength)
            return null;

        var cleanTags = (tags ?? Array.Empty<string>())
            .Select(SanitizeToken)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxTags)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var builder = new System.Text.StringBuilder(artistTerm);
        foreach (var tag in cleanTags)
        {
            var term = $" tag:({tag}):2";
            if (builder.Length + term.Length > MaxPromptLength)
                break;
            builder.Append(term);
        }

        return builder.ToString();
    }

    internal static string SanitizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new System.Text.StringBuilder(raw.Length);
        var prevSpace = true;
        foreach (var ch in raw.Trim())
        {
            if (char.IsControl(ch) || ch is '(' or ')' or '[' or ']' or ':' or '"' or '\\' or '\'' or ';' or '&' or ',')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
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
