using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Listen.Api.Infrastructure.ListenBrainz;

public sealed class ListenBrainzClient(
    HttpClient httpClient,
    IOptions<ListenBrainzOptions> options,
    IMemoryCache cache,
    ListenBrainzRequestGate requestGate) : IListenBrainzClient, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ListenBrainzOptions _options = options.Value;

    public void Dispose() => httpClient.Dispose();

    public async Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(
        string seedArtistMbid,
        ListenBrainzRadioQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(seedArtistMbid, out var parsedSeedMbid))
            throw new ArgumentException("Seed artist MBID must be a valid UUID.", nameof(seedArtistMbid));

        _options.Validate();
        query ??= _options.GetDefaultQuery();
        query.Validate();
        var canonicalSeedMbid = parsedSeedMbid.ToString("D");
        var cacheKey = BuildCacheKey(canonicalSeedMbid, query);

        if (_options.CacheMinutes > 0
            && cache.TryGetValue(cacheKey, out IReadOnlyList<ListenBrainzRadioCandidate>? cached)
            && cached is not null)
            return cached;

        var uri = $"/1/lb-radio/artist/{canonicalSeedMbid}"
            + $"?mode={Uri.EscapeDataString(query.Mode)}"
            + $"&max_similar_artists={query.MaxSimilarArtists.ToString(CultureInfo.InvariantCulture)}"
            + $"&max_recordings_per_artist={query.MaxRecordingsPerArtist.ToString(CultureInfo.InvariantCulture)}"
            + $"&pop_begin={query.PopularityBegin.ToString(CultureInfo.InvariantCulture)}"
            + $"&pop_end={query.PopularityEnd.ToString(CultureInfo.InvariantCulture)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var json = await SendForJsonAsync(request, cancellationToken);
        Dictionary<string, List<ListenBrainzRadioRecordingDto>>? payload;
        try
        {
            using var document = JsonDocument.Parse(json);
            ThrowIfApiError(document.RootElement);
            payload = JsonSerializer.Deserialize<Dictionary<string, List<ListenBrainzRadioRecordingDto>>>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ListenBrainzApiException(
                $"ListenBrainz returned invalid JSON ({ex.GetType().Name}).",
                HttpStatusCode.OK);
        }

        var candidates = new List<ListenBrainzRadioCandidate>();
        if (payload is not null)
        {
            foreach (var (artistBucketMbid, recordings) in payload)
            {
                if (recordings is null)
                    continue;

                foreach (var recording in recordings)
                {
                    candidates.Add(new ListenBrainzRadioCandidate(
                        recording.RecordingMbid,
                        recording.SimilarArtistMbid ?? artistBucketMbid,
                        recording.SimilarArtistName,
                        recording.TotalListenCount,
                        canonicalSeedMbid,
                        "listenbrainz-lb-radio"));
                }
            }
        }

        IReadOnlyList<ListenBrainzRadioCandidate> result = Array.AsReadOnly(candidates.ToArray());
        if (_options.CacheMinutes > 0)
            cache.Set(cacheKey, result, TimeSpan.FromMinutes(_options.CacheMinutes));

        return result;
    }

    public async Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(
        IReadOnlyCollection<string> recordingMbids,
        CancellationToken cancellationToken = default)
    {
        var validMbids = recordingMbids
            .Where(id => Guid.TryParse(id, out _))
            .Select(id => Guid.Parse(id).ToString("D"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        if (validMbids.Length == 0)
            return new Dictionary<string, ListenBrainzRecordingMetadataDto>();

        var cacheKey = $"listenbrainz:recording-metadata:{string.Join(',', validMbids)}";
        if (_options.CacheMinutes > 0
            && cache.TryGetValue(cacheKey, out IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>? cached)
            && cached is not null)
            return cached;

        var result = new Dictionary<string, ListenBrainzRecordingMetadataDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in validMbids.Chunk(50))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = JsonSerializer.Serialize(new
            {
                recording_mbids = batch,
                inc = "artist"
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, "/1/metadata/recording/")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
            var json = await SendForJsonAsync(request, cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(json);
                ThrowIfApiError(document.RootElement);
                var metadata = JsonSerializer.Deserialize<Dictionary<string, ListenBrainzRecordingMetadataDto>>(json, JsonOptions);
                if (metadata is not null)
                {
                    foreach (var (mbid, value) in metadata)
                        result[mbid] = value;
                }
            }
            catch (JsonException ex)
            {
                throw new ListenBrainzApiException(
                    $"ListenBrainz returned invalid recording metadata JSON ({ex.GetType().Name}).",
                    HttpStatusCode.OK);
            }
        }

        IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto> readOnlyResult =
            new Dictionary<string, ListenBrainzRecordingMetadataDto>(result, StringComparer.OrdinalIgnoreCase);
        if (_options.CacheMinutes > 0)
            cache.Set(cacheKey, readOnlyResult, TimeSpan.FromMinutes(_options.CacheMinutes));

        return readOnlyResult;
    }

    private async Task<string> SendForJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await requestGate.WaitAsync(cancellationToken);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ListenBrainzTimeoutException("The ListenBrainz request timed out.", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfterHeader = response.Headers.RetryAfter;
                var retryAfter = retryAfterHeader?.Delta
                    ?? (retryAfterHeader?.Date is { } retryDate ? retryDate - DateTimeOffset.UtcNow : null);
                if (retryAfter is { } delay && delay < TimeSpan.Zero)
                    retryAfter = TimeSpan.Zero;
                throw new ListenBrainzApiException(
                    "ListenBrainz rate limit exceeded (HTTP 429).",
                    response.StatusCode,
                    retryAfter);
            }

            if (!response.IsSuccessStatusCode)
                throw new ListenBrainzApiException(
                    $"ListenBrainz returned HTTP {(int)response.StatusCode}.",
                    response.StatusCode);

            try
            {
                return await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ListenBrainzTimeoutException("The ListenBrainz response timed out.", ex);
            }
        }
    }

    private static void ThrowIfApiError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var apiError))
        {
            var message = root.TryGetProperty("message", out var apiMessage)
                ? (apiMessage.ValueKind == JsonValueKind.String ? apiMessage.GetString() : apiMessage.ToString())
                : null;
            throw new ListenBrainzApiException(
                $"ListenBrainz returned an API error: {message ?? apiError.ToString()}.",
                HttpStatusCode.OK);
        }
    }

    private static string BuildCacheKey(string seedArtistMbid, ListenBrainzRadioQuery query) =>
        $"listenbrainz:lb-radio:artist:{seedArtistMbid}:{query.Mode}:{query.MaxSimilarArtists}:"
        + $"{query.MaxRecordingsPerArtist}:{query.PopularityBegin}:{query.PopularityEnd}";
}
