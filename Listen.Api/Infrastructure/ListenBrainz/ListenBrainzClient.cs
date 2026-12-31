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

    public async Task<IReadOnlyList<ListenBrainzTagRadioCandidate>> GetTagRadioAsync(
        ListenBrainzTagRadioQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        _options.Validate();
        query.Validate();

        var normalizedTags = query.NormalizeTags();
        var normalizedOperator = query.NormalizeOperator();
        var cacheKey = BuildTagRadioCacheKey(normalizedTags, normalizedOperator, query);

        if (_options.TagRadioCacheMinutes > 0
            && cache.TryGetValue(cacheKey, out IReadOnlyList<ListenBrainzTagRadioCandidate>? cached)
            && cached is not null)
        {
            return cached;
        }

        var queryParts = normalizedTags
            .Select(t => $"tag={Uri.EscapeDataString(t)}")
            .Append($"operator={Uri.EscapeDataString(normalizedOperator)}")
            .Append($"count={query.Count.ToString(CultureInfo.InvariantCulture)}")
            .Append($"pop_begin={query.PopularityBegin.ToString(CultureInfo.InvariantCulture)}")
            .Append($"pop_end={query.PopularityEnd.ToString(CultureInfo.InvariantCulture)}");
        var uri = $"/1/lb-radio/tags?{string.Join('&', queryParts)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var json = await SendForJsonAsync(request, cancellationToken);
        List<ListenBrainzTagRadioRecordingDto>? payload;
        try
        {
            using var document = JsonDocument.Parse(json);
            ThrowIfApiError(document.RootElement);
            payload = document.RootElement.ValueKind == JsonValueKind.Array
                ? JsonSerializer.Deserialize<List<ListenBrainzTagRadioRecordingDto>>(json, JsonOptions)
                : throw new ListenBrainzApiException(
                    "ListenBrainz tag radio returned an unexpected JSON payload.",
                    HttpStatusCode.OK);
        }
        catch (JsonException ex)
        {
            throw new ListenBrainzApiException(
                $"ListenBrainz returned invalid tag radio JSON ({ex.GetType().Name}).",
                HttpStatusCode.OK);
        }

        var candidates = new List<ListenBrainzTagRadioCandidate>();
        if (payload is not null)
        {
            foreach (var item in payload)
            {
                if (!Guid.TryParse(item.RecordingMbid, out var parsedMbid))
                    continue;

                candidates.Add(new ListenBrainzTagRadioCandidate(
                    parsedMbid.ToString("D"),
                    item.Percent,
                    item.TagCount,
                    normalizedTags,
                    normalizedOperator));
            }
        }

        IReadOnlyList<ListenBrainzTagRadioCandidate> result = Array.AsReadOnly(candidates.ToArray());
        if (_options.TagRadioCacheMinutes > 0)
            cache.Set(cacheKey, result, TimeSpan.FromMinutes(_options.TagRadioCacheMinutes));

        return result;
    }

    public async Task<IReadOnlyList<ListenBrainzExploreRadioTrack>> GetExploreRadioAsync(
        ListenBrainzExploreRadioQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        _options.Validate();
        query.Validate();

        var normalizedPrompt = query.Prompt.Trim();
        var normalizedMode = query.NormalizeMode();
        var cacheKey = BuildExploreRadioCacheKey(normalizedMode, normalizedPrompt);

        if (_options.ExploreCacheMinutes > 0
            && cache.TryGetValue(cacheKey, out IReadOnlyList<ListenBrainzExploreRadioTrack>? cached)
            && cached is not null)
        {
            return cached;
        }

        var uri = $"/1/explore/lb-radio?prompt={Uri.EscapeDataString(normalizedPrompt)}&mode={Uri.EscapeDataString(normalizedMode)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var json = await SendForJsonAsync(request, cancellationToken);

        var tracks = new List<ListenBrainzExploreRadioTrack>();
        var seenMbids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            ThrowIfApiError(root);
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ListenBrainzApiException(
                    "ListenBrainz explore radio returned an unexpected JSON payload.",
                    HttpStatusCode.OK);
            }

            if (root.TryGetProperty("payload", out var payloadEl)
                && payloadEl.ValueKind == JsonValueKind.Object
                && payloadEl.TryGetProperty("jspf", out var jspfEl)
                && jspfEl.ValueKind == JsonValueKind.Object
                && jspfEl.TryGetProperty("playlist", out var playlistEl)
                && playlistEl.ValueKind == JsonValueKind.Object
                && playlistEl.TryGetProperty("track", out var trackArray)
                && trackArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in trackArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;

                    var mbid = ExtractRecordingMbid(item);
                    if (mbid is null || !seenMbids.Add(mbid))
                        continue;

                    var title = item.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? tEl.GetString()?.Trim()
                        : null;
                    var artist = item.TryGetProperty("creator", out var cEl) && cEl.ValueKind == JsonValueKind.String
                        ? cEl.GetString()?.Trim()
                        : null;

                    tracks.Add(new ListenBrainzExploreRadioTrack(mbid, title, artist, normalizedPrompt));
                }
            }
        }
        catch (JsonException ex)
        {
            throw new ListenBrainzApiException(
                $"ListenBrainz returned invalid explore radio JSON ({ex.GetType().Name}).",
                HttpStatusCode.OK);
        }

        IReadOnlyList<ListenBrainzExploreRadioTrack> result = Array.AsReadOnly(tracks.ToArray());
        if (_options.ExploreCacheMinutes > 0)
            cache.Set(cacheKey, result, TimeSpan.FromMinutes(_options.ExploreCacheMinutes));

        return result;
    }

    private static string? ExtractRecordingMbid(JsonElement trackElement)
    {
        if (!trackElement.TryGetProperty("identifier", out var idEl))
            return null;

        if (idEl.ValueKind == JsonValueKind.String)
            return ParseRecordingMbid(idEl.GetString());

        if (idEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in idEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String) continue;
                var parsed = ParseRecordingMbid(entry.GetString());
                if (parsed is not null) return parsed;
            }
        }

        return null;
    }

    private static string? ParseRecordingMbid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (Guid.TryParse(trimmed, out var direct))
            return direct.ToString("D");

        const string marker = "/recording/";
        var idx = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var tail = trimmed[(idx + marker.Length)..].TrimEnd('/');
            var qIdx = tail.IndexOf('?');
            if (qIdx >= 0) tail = tail[..qIdx];
            if (Guid.TryParse(tail, out var fromUrl))
                return fromUrl.ToString("D");
        }

        return null;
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

        var result = new Dictionary<string, ListenBrainzRecordingMetadataDto>(StringComparer.OrdinalIgnoreCase);
        var missingMbids = new List<string>();
        foreach (var mbid in validMbids)
        {
            var perMbidKey = BuildRecordingMetadataItemCacheKey(mbid);
            if (_options.MetadataCacheMinutes > 0
                && cache.TryGetValue(perMbidKey, out ListenBrainzRecordingMetadataDto? cachedItem)
                && cachedItem is not null)
            {
                result[mbid] = cachedItem;
            }
            else
            {
                missingMbids.Add(mbid);
            }
        }

        foreach (var batch in missingMbids.Chunk(50))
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
                    {
                        var canonicalMbid = Guid.TryParse(mbid, out var parsed) ? parsed.ToString("D") : mbid;
                        result[canonicalMbid] = value;
                        if (_options.MetadataCacheMinutes > 0)
                            cache.Set(BuildRecordingMetadataItemCacheKey(canonicalMbid), value, TimeSpan.FromMinutes(_options.MetadataCacheMinutes));
                    }
                }
            }
            catch (JsonException ex)
            {
                throw new ListenBrainzApiException(
                    $"ListenBrainz returned invalid recording metadata JSON ({ex.GetType().Name}).",
                    HttpStatusCode.OK);
            }
        }

        return new Dictionary<string, ListenBrainzRecordingMetadataDto>(result, StringComparer.OrdinalIgnoreCase);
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
                    ?? (retryAfterHeader?.Date is { } retryDate ? (TimeSpan?)(retryDate - DateTimeOffset.UtcNow) : null)
                    ?? ParseRateLimitResetIn(response);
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

    private static TimeSpan? ParseRateLimitResetIn(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-RateLimit-Reset-In", out var values))
        {
            var raw = values.FirstOrDefault()?.Trim();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
                return TimeSpan.FromSeconds(seconds);
        }
        return null;
    }

    internal static string BuildExploreRadioCacheKey(string normalizedMode, string normalizedPrompt) =>
        $"listenbrainz:explore:lb-radio:{normalizedMode}:{normalizedPrompt}";

    internal static string BuildTagRadioCacheKey(
        IReadOnlyList<string> normalizedTags,
        string normalizedOperator,
        ListenBrainzTagRadioQuery query) =>
        $"listenbrainz:lb-radio:tags:{normalizedOperator}:{query.PopularityBegin}:{query.PopularityEnd}:"
        + $"{query.Count}:{string.Join(',', normalizedTags)}";

    internal static string BuildRecordingMetadataItemCacheKey(string canonicalMbid) =>
        $"listenbrainz:recording-metadata:mbid:{canonicalMbid}";

    private static string BuildCacheKey(string seedArtistMbid, ListenBrainzRadioQuery query) =>
        $"listenbrainz:lb-radio:artist:{seedArtistMbid}:{query.Mode}:{query.MaxSimilarArtists}:"
        + $"{query.MaxRecordingsPerArtist}:{query.PopularityBegin}:{query.PopularityEnd}";
}
