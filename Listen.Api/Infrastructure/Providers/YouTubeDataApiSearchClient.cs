using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Listen.Api.Services;
using Microsoft.Extensions.Configuration;

namespace Listen.Api.Infrastructure.Providers;

public enum YouTubeDataApiSearchStatus
{
    CompletedWithCandidates,
    CompletedWithoutCandidates,
    RecoverableFailure
}

public sealed record YouTubeDataApiSearchResult(
    YouTubeDataApiSearchStatus Status,
    IReadOnlyList<YouTubeSearchCandidate> Candidates)
{
    public bool IsRecoverableFailure => Status == YouTubeDataApiSearchStatus.RecoverableFailure;

    public static YouTubeDataApiSearchResult Completed(IReadOnlyList<YouTubeSearchCandidate> candidates) =>
        new(
            candidates.Count > 0
                ? YouTubeDataApiSearchStatus.CompletedWithCandidates
                : YouTubeDataApiSearchStatus.CompletedWithoutCandidates,
            candidates);

    public static YouTubeDataApiSearchResult Empty() =>
        new(YouTubeDataApiSearchStatus.CompletedWithoutCandidates, []);

    public static YouTubeDataApiSearchResult Failure() =>
        new(YouTubeDataApiSearchStatus.RecoverableFailure, []);
}

/// <summary>
/// Official YouTube Data API v3 candidate discovery using <c>search.list</c> with
/// <c>type=video</c>, <c>videoEmbeddable=true</c>, and <c>maxResults=10</c>, enriched via
/// <c>videos.list</c> (<c>contentDetails,status</c>). Active only when an official API key
/// is configured via <c>YouTube:ApiKey</c> or <c>YOUTUBE_API_KEY</c>.
/// <para>
/// <c>videoEmbeddable=true</c> in <c>search.list</c> is only a filter hint. A candidate is
/// returned only when <c>videos.list</c> explicitly confirms <c>status.embeddable=true</c> and
/// a valid positive duration.
/// </para>
/// </summary>
public sealed partial class YouTubeDataApiSearchClient
{
    public const int MaxResultsPerSearch = 10;

    /// <summary>
    /// HTTP timeout for each Data API request. Aligned with the resolver's Data API phase budget
    /// (half of <see cref="PlaybackAlternativeResolver.DefaultSearchTimeout"/>) so an internal
    /// client timeout never leaves the fallback with a nearly expired shared budget.
    /// </summary>
    internal static readonly TimeSpan DefaultHttpTimeout = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<YouTubeDataApiSearchClient>? _logger;
    private readonly HttpClient? _directHttpClient;

    private static readonly HttpClient FallbackClient = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = DefaultHttpTimeout
    };

    public YouTubeDataApiSearchClient(
        IHttpClientFactory? httpClientFactory = null,
        IConfiguration? configuration = null,
        ILogger<YouTubeDataApiSearchClient>? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    internal YouTubeDataApiSearchClient(
        HttpClient httpClient,
        IConfiguration? configuration,
        ILogger<YouTubeDataApiSearchClient>? logger = null)
    {
        _directHttpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ResolveApiKey());

    public async Task<YouTubeDataApiSearchResult> SearchEmbeddableVideosAsync(
        string query,
        string? expectedArtist,
        string baseUrl,
        int maxResults = MaxResultsPerSearch,
        CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return YouTubeDataApiSearchResult.Failure();

        var cleanQuery = (query ?? string.Empty).Trim();
        if (cleanQuery.Length < 2)
            return YouTubeDataApiSearchResult.Empty();

        var cappedResults = Math.Clamp(maxResults, 1, MaxResultsPerSearch);
        var client = GetClient();
        var timer = Stopwatch.StartNew();

        try
        {
            var searchUri = BuildSearchUri(cleanQuery, cappedResults, apiKey);
            using var searchResponse = await client.GetAsync(searchUri, ct);
            if (!searchResponse.IsSuccessStatusCode)
            {
                timer.Stop();
                _logger?.LogWarning(
                    "EmbedFailover event=youtube_data_api_search_failed http_status={StatusCode} elapsed_ms={ElapsedMs:F1}",
                    (int)searchResponse.StatusCode,
                    timer.Elapsed.TotalMilliseconds);
                return YouTubeDataApiSearchResult.Failure();
            }

            await using var searchStream = await searchResponse.Content.ReadAsStreamAsync(ct);
            using var searchDoc = await JsonDocument.ParseAsync(searchStream, cancellationToken: ct);

            if (searchDoc.RootElement.ValueKind != JsonValueKind.Object ||
                !searchDoc.RootElement.TryGetProperty("items", out var itemsElement) ||
                itemsElement.ValueKind != JsonValueKind.Array)
            {
                _logger?.LogWarning("EmbedFailover event=youtube_data_api_search_incomplete_response");
                return YouTubeDataApiSearchResult.Failure();
            }

            var rawItems = new List<(string VideoId, string Title, string ChannelId, string ChannelTitle, string ThumbnailUrl)>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var incompleteSearchResponse = false;

            foreach (var item in itemsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    incompleteSearchResponse = true;
                    continue;
                }

                if (!item.TryGetProperty("id", out var idObj) ||
                    idObj.ValueKind != JsonValueKind.Object ||
                    !idObj.TryGetProperty("videoId", out var vidProp) ||
                    vidProp.ValueKind != JsonValueKind.String)
                {
                    incompleteSearchResponse = true;
                    continue;
                }

                var videoId = (vidProp.GetString() ?? string.Empty).Trim();
                if (!CatalogPlaybackReference.HasPlayableYouTubeReference(CatalogPlaybackReference.YouTubeProviderName, videoId))
                {
                    incompleteSearchResponse = true;
                    continue;
                }

                if (!item.TryGetProperty("snippet", out var snippet) ||
                    snippet.ValueKind != JsonValueKind.Object ||
                    !snippet.TryGetProperty("title", out var titleProp) ||
                    titleProp.ValueKind != JsonValueKind.String)
                {
                    incompleteSearchResponse = true;
                    continue;
                }

                var rawTitle = DecodeHtml(titleProp.GetString());
                if (string.IsNullOrWhiteSpace(rawTitle))
                {
                    incompleteSearchResponse = true;
                    continue;
                }

                if (!TryReadOptionalString(snippet, "channelTitle", out var rawChannel))
                {
                    incompleteSearchResponse = true;
                    rawChannel = string.Empty;
                }

                if (!TryReadOptionalString(snippet, "channelId", out var channelId))
                {
                    incompleteSearchResponse = true;
                    channelId = string.Empty;
                }

                if (!seenIds.Add(videoId))
                    continue;

                rawChannel = DecodeHtml(rawChannel);
                var thumb = ExtractThumbnailUrl(snippet, videoId);
                rawItems.Add((videoId, rawTitle, channelId, rawChannel, thumb));

                if (rawItems.Count >= cappedResults)
                    break;
            }

            if (rawItems.Count == 0)
            {
                if (incompleteSearchResponse)
                {
                    _logger?.LogWarning("EmbedFailover event=youtube_data_api_search_incomplete_items");
                    return YouTubeDataApiSearchResult.Failure();
                }

                return YouTubeDataApiSearchResult.Empty();
            }

            var requestedIds = new HashSet<string>(rawItems.Select(i => i.VideoId), StringComparer.Ordinal);
            var returnedIds = new HashSet<string>(StringComparer.Ordinal);
            var validatedDurations = new Dictionary<string, int>(StringComparer.Ordinal);
            var viewCounts = new Dictionary<string, long>(StringComparer.Ordinal);
            var incompleteEnrichment = false;

            var detailsUri = BuildVideosDetailsUri(rawItems.Select(i => i.VideoId), apiKey);
            using var detailsResponse = await client.GetAsync(detailsUri, ct);
            if (!detailsResponse.IsSuccessStatusCode)
            {
                _logger?.LogWarning(
                    "EmbedFailover event=youtube_data_api_videos_details_failed http_status={StatusCode}",
                    (int)detailsResponse.StatusCode);
                return YouTubeDataApiSearchResult.Failure();
            }

            await using var detailsStream = await detailsResponse.Content.ReadAsStreamAsync(ct);
            using var detailsDoc = await JsonDocument.ParseAsync(detailsStream, cancellationToken: ct);
            if (detailsDoc.RootElement.ValueKind != JsonValueKind.Object ||
                !detailsDoc.RootElement.TryGetProperty("items", out var detailItems) ||
                detailItems.ValueKind != JsonValueKind.Array)
            {
                _logger?.LogWarning("EmbedFailover event=youtube_data_api_videos_details_incomplete_response");
                return YouTubeDataApiSearchResult.Failure();
            }

            foreach (var row in detailItems.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                {
                    incompleteEnrichment = true;
                    continue;
                }

                if (!row.TryGetProperty("id", out var rowId) || rowId.ValueKind != JsonValueKind.String)
                {
                    incompleteEnrichment = true;
                    continue;
                }

                var id = (rowId.GetString() ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(id))
                {
                    incompleteEnrichment = true;
                    continue;
                }

                if (!requestedIds.Contains(id))
                    continue;

                returnedIds.Add(id);

                // Only explicit videos.list confirmation makes a candidate eligible.
                if (!row.TryGetProperty("status", out var statusObj) ||
                    statusObj.ValueKind != JsonValueKind.Object ||
                    !statusObj.TryGetProperty("embeddable", out var embProp))
                {
                    incompleteEnrichment = true;
                    continue;
                }

                if (embProp.ValueKind == JsonValueKind.False)
                    continue;

                if (embProp.ValueKind != JsonValueKind.True)
                {
                    incompleteEnrichment = true;
                    continue;
                }

                if (!row.TryGetProperty("contentDetails", out var cdObj) ||
                    cdObj.ValueKind != JsonValueKind.Object ||
                    !cdObj.TryGetProperty("duration", out var durProp) ||
                    durProp.ValueKind != JsonValueKind.String ||
                    !TryParseIso8601DurationSeconds(durProp.GetString(), out var durationSeconds))
                {
                    incompleteEnrichment = true;
                    continue;
                }

                if (durationSeconds <= 0)
                    continue;

                validatedDurations[id] = durationSeconds;

                if (row.TryGetProperty("statistics", out var statsObj) &&
                    statsObj.ValueKind == JsonValueKind.Object &&
                    statsObj.TryGetProperty("viewCount", out var vcProp) &&
                    vcProp.ValueKind == JsonValueKind.String &&
                    long.TryParse(
                        vcProp.GetString(),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var views))
                {
                    viewCounts[id] = views;
                }
            }

            var candidates = new List<YouTubeSearchCandidate>(rawItems.Count);
            foreach (var item in rawItems)
            {
                if (!validatedDurations.TryGetValue(item.VideoId, out var durationSeconds))
                    continue;

                if (durationSeconds < 45)
                    continue;

                var (parsedArtist, parsedTitle) = YouTubeProvider.SplitArtistAndTitle(
                    item.Title,
                    item.ChannelTitle,
                    expectedArtist);

                var track = new YouTubeCatalogTrack(
                    Provider: CatalogPlaybackReference.YouTubeProviderName,
                    ExternalId: item.VideoId,
                    Title: parsedTitle,
                    Artist: parsedArtist,
                    Album: string.Empty,
                    DurationSeconds: durationSeconds,
                    ArtworkUrl: item.ThumbnailUrl,
                    StreamUrl: CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, CatalogPlaybackReference.YouTubeProviderName, item.VideoId));

                candidates.Add(new YouTubeSearchCandidate(
                    Track: track,
                    ChannelId: item.ChannelId,
                    ChannelTitle: string.IsNullOrWhiteSpace(item.ChannelTitle) ? parsedArtist : item.ChannelTitle,
                    Description: string.Empty,
                    ViewCount: viewCounts.GetValueOrDefault(item.VideoId, 0)));
            }

            if (candidates.Count > 0)
                return YouTubeDataApiSearchResult.Completed(candidates);

            if (incompleteSearchResponse || incompleteEnrichment || returnedIds.Count < requestedIds.Count)
            {
                _logger?.LogWarning(
                    "EmbedFailover event=youtube_data_api_videos_details_incomplete matched={Matched} requested={Requested} search_items_incomplete={SearchItemsIncomplete}",
                    returnedIds.Count,
                    requestedIds.Count,
                    incompleteSearchResponse);
                return YouTubeDataApiSearchResult.Failure();
            }

            return YouTubeDataApiSearchResult.Empty();
        }
        catch (JsonException)
        {
            timer.Stop();
            _logger?.LogWarning(
                "EmbedFailover event=youtube_data_api_json_invalid elapsed_ms={ElapsedMs:F1}",
                timer.Elapsed.TotalMilliseconds);
            return YouTubeDataApiSearchResult.Failure();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timer.Stop();
            _logger?.LogWarning(
                "EmbedFailover event=youtube_data_api_timeout elapsed_ms={ElapsedMs:F1}",
                timer.Elapsed.TotalMilliseconds);
            return YouTubeDataApiSearchResult.Failure();
        }
        catch (HttpRequestException)
        {
            timer.Stop();
            _logger?.LogWarning(
                "EmbedFailover event=youtube_data_api_network_error elapsed_ms={ElapsedMs:F1}",
                timer.Elapsed.TotalMilliseconds);
            return YouTubeDataApiSearchResult.Failure();
        }
        catch (IOException)
        {
            timer.Stop();
            _logger?.LogWarning(
                "EmbedFailover event=youtube_data_api_io_error elapsed_ms={ElapsedMs:F1}",
                timer.Elapsed.TotalMilliseconds);
            return YouTubeDataApiSearchResult.Failure();
        }
    }

    internal static Uri BuildSearchUri(string query, int maxResults, string apiKey)
    {
        var capped = Math.Clamp(maxResults, 1, MaxResultsPerSearch);
        var qs = $"part=snippet&type=video&videoEmbeddable=true&maxResults={capped}&q={Uri.EscapeDataString(query)}&key={Uri.EscapeDataString(apiKey)}";
        return new Uri($"https://www.googleapis.com/youtube/v3/search?{qs}", UriKind.Absolute);
    }

    internal static Uri BuildVideosDetailsUri(IEnumerable<string> videoIds, string apiKey)
    {
        var ids = string.Join(",", videoIds);
        var qs = $"part=contentDetails,status,statistics&id={Uri.EscapeDataString(ids)}&key={Uri.EscapeDataString(apiKey)}";
        return new Uri($"https://www.googleapis.com/youtube/v3/videos?{qs}", UriKind.Absolute);
    }

    internal static int ParseIso8601DurationSeconds(string? isoDuration) =>
        TryParseIso8601DurationSeconds(isoDuration, out var seconds) ? seconds : 0;

    internal static bool TryParseIso8601DurationSeconds(string? isoDuration, out int seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(isoDuration))
            return false;

        var match = IsoDurationRegex().Match(isoDuration.Trim());
        if (!match.Success)
            return false;

        long totalSeconds = 0;

        if (match.Groups[1].Success)
        {
            if (!int.TryParse(
                    match.Groups[1].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var hours))
            {
                return false;
            }

            totalSeconds += (long)hours * 3600;
        }

        if (match.Groups[2].Success)
        {
            if (!int.TryParse(
                    match.Groups[2].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var minutes))
            {
                return false;
            }

            totalSeconds += (long)minutes * 60;
        }

        if (match.Groups[3].Success)
        {
            if (!int.TryParse(
                    match.Groups[3].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var secs))
            {
                return false;
            }

            totalSeconds += secs;
        }

        if (totalSeconds > int.MaxValue)
            return false;

        seconds = (int)totalSeconds;
        return true;
    }

    private static bool TryReadOptionalString(JsonElement parent, string propertyName, out string value)
    {
        value = string.Empty;
        if (!parent.TryGetProperty(propertyName, out var prop))
            return true;

        return prop.ValueKind switch
        {
            JsonValueKind.String => SetString(prop, out value),
            JsonValueKind.Null => true,
            _ => false
        };
    }

    private static bool SetString(JsonElement element, out string value)
    {
        value = element.GetString() ?? string.Empty;
        return true;
    }

    private string? ResolveApiKey()
    {
        var configured = _configuration?["YouTube:ApiKey"]
            ?? _configuration?["YouTube:DataApiKey"]
            ?? _configuration?["YOUTUBE_API_KEY"]
            ?? Environment.GetEnvironmentVariable("YOUTUBE_API_KEY");

        return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
    }

    private HttpClient GetClient()
    {
        if (_directHttpClient is not null)
            return _directHttpClient;

        if (_httpClientFactory is not null)
        {
            try
            {
                return _httpClientFactory.CreateClient("YouTubeDataApi");
            }
            catch
            {
                return FallbackClient;
            }
        }

        return FallbackClient;
    }

    private static string ExtractThumbnailUrl(JsonElement snippet, string videoId)
    {
        if (snippet.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "high", "medium", "default" })
            {
                if (thumbs.TryGetProperty(key, out var t) &&
                    t.ValueKind == JsonValueKind.Object &&
                    t.TryGetProperty("url", out var urlProp) &&
                    urlProp.ValueKind == JsonValueKind.String)
                {
                    var url = urlProp.GetString();
                    if (!string.IsNullOrWhiteSpace(url))
                        return url;
                }
            }
        }

        return $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";
    }

    private static string DecodeHtml(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : WebUtility.HtmlDecode(value).Trim();

    [GeneratedRegex(@"^PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IsoDurationRegex();
}
