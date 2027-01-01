using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Listen.Api.Contracts;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Performance;
using Listen.Api.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using YoutubeExplode;
using YoutubeExplode.Channels;
using YoutubeExplode.Common;
using YoutubeExplode.Playlists;
using YoutubeExplode.Search;
using YoutubeExplode.Videos.Streams;
using YoutubeExplode.Videos;

namespace Listen.Api.Infrastructure.Providers;

public sealed record YouTubeCatalogTrack(
    string Provider,
    string ExternalId,
    string Title,
    string Artist,
    string Album,
    int DurationSeconds,
    string ArtworkUrl,
    string StreamUrl,
    int? TrackNumber = null
);

public sealed record YouTubeSearchCandidate(
    YouTubeCatalogTrack Track,
    string ChannelId,
    string ChannelTitle,
    string Description,
    long ViewCount
);

public sealed record YouTubeAlbumSearchResult(
    string AlbumTitle,
    string Artist,
    string ArtworkUrl,
    IReadOnlyList<YouTubeCatalogTrack> Tracks,
    string? SourceProvider = "youtube-playlist",
    string? SourceAlbumId = null
);

public sealed partial class YouTubeProvider : IDisposable, Listen.Api.Services.IYouTubeProvider
{
    private sealed record ArtistVisualMedia(string? AvatarUrl, string? BannerUrl);

    internal sealed record OfficialArtistChannels(
        string? MainChannelId,
        string? TopicChannelId,
        string? MainChannelTitle
    );

    internal sealed record DeezerAlbumInfo(
        long Id,
        string Title,
        string CoverUrl,
        string RecordType,
        string ReleaseDate,
        int TrackCount
    );

    private sealed record DeezerAlbumTrack(
        string ExternalId,
        string Title,
        string Artist,
        int DurationSeconds,
        int? TrackNumber
    );

    private sealed record LrclibResult(string? SyncedLyrics, string? PlainLyrics);

    private sealed record LyricsOvhResult(string? Lyrics);

    private static readonly HttpClient FallbackHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxConnectionsPerServer = 24
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static readonly SemaphoreSlim MediaLookupSemaphore = new(8, 8);
    private const int AlbumResolutionConcurrency = 6;
    private static readonly SemaphoreSlim AlbumResolutionSemaphore = new(AlbumResolutionConcurrency, AlbumResolutionConcurrency);
    internal const int AlbumTrackCandidatesPerSearch = 12;
    internal const int AlbumTrackMaximumSearchesPerTrack = 2;
    internal const int AlbumTrackResolutionBatchSize = 4;

    [Flags]
    internal enum AlbumTrackMatchRejection
    {
        None = 0,
        MissingVideoId = 1,
        Title = 2,
        Artist = 4,
        Duration = 8,
        Variant = 16
    }

    internal sealed record DetailedCandidateSearchResult(
        IReadOnlyList<YouTubeSearchCandidate> Candidates,
        int RawResults,
        int CandidatesAfterFilters,
        int DeduplicatedCandidates,
        bool IsPartial = false,
        bool IsRateLimited = false,
        bool IsTerminalFailure = false,
        IReadOnlyList<YouTubeSearchCandidate>? AllFilteredCandidates = null);

    internal sealed record SearchBatchConsumption(int ItemsConsumed, bool IsPartial, bool IsRateLimited, bool IsTerminalFailure = false);
    private sealed record PlaylistTracklistResolution(AlbumTracklistResponse Response, bool IsPartial);

    internal sealed record AlbumTrackResolutionDiagnostics(
        int QueriesAttempted,
        int RawResults,
        int CandidatesAfterFilters,
        int CandidatesEvaluated,
        int TitleRejections,
        int ArtistRejections,
        int DurationRejections,
        int VariantRejections,
        int SearchesWithoutResults,
        int SearchExceptions,
        int DeduplicatedCandidates)
    {
        public static AlbumTrackResolutionDiagnostics Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        public static AlbumTrackResolutionDiagnostics operator +(
            AlbumTrackResolutionDiagnostics left,
            AlbumTrackResolutionDiagnostics right) =>
            new(
                left.QueriesAttempted + right.QueriesAttempted,
                left.RawResults + right.RawResults,
                left.CandidatesAfterFilters + right.CandidatesAfterFilters,
                left.CandidatesEvaluated + right.CandidatesEvaluated,
                left.TitleRejections + right.TitleRejections,
                left.ArtistRejections + right.ArtistRejections,
                left.DurationRejections + right.DurationRejections,
                left.VariantRejections + right.VariantRejections,
                left.SearchesWithoutResults + right.SearchesWithoutResults,
                left.SearchExceptions + right.SearchExceptions,
                left.DeduplicatedCandidates + right.DeduplicatedCandidates);
    }

    internal sealed record AlbumTrackCandidateResolution(
        YouTubeCatalogTrack? Track,
        AlbumTrackResolutionDiagnostics Diagnostics);

    private static readonly string[] HardNoiseKeywords =
    [
        "karaoke",
        "instrumental",
        "backing track",
        "slowed",
        "sped up",
        "speed up",
        "8d audio",
        "nightcore",
        "megamix",
        "full album",
        "álbum completo",
        "compilation",
        "reaction",
        "tutorial",
        "type beat",
        "free beat",
        "free for profit",
        "tradução",
        "legendado"
    ];

    private static readonly string[] ParallelVersionKeywords =
    [
        "live",
        "ao vivo",
        "en vivo",
        "acoustic",
        "acústico",
        "acustico",
        "remix",
        "cover",
        "tribute",
        "unplugged",
        "mashup",
        "parody",
        "paródia",
        "session",
        "sessions"
    ];

    private static readonly string[] NonArtistChannelKeywords =
    [
        "vamos tocar",
        "como tocar",
        "tocar sax",
        "partitura",
        "cifra",
        "cifras",
        "tablatura",
        "aula de",
        "aulas de",
        "curso de",
        "lesson",
        "lessons",
        "how to play",
        "sheet music",
        "backing",
        "karaoke",
        "instrumental",
        "cover",
        "covers",
        "tribute",
        "dj set",
        "mixtape",
        "compilação",
        "compilation",
        "playlist",
        "radio",
        "tv",
        "canal",
        "oficial da",
        "fã clube",
        "fan club",
        "lyrics",
        "letras",
        "traduções",
        "traducoes",
        "reaction",
        "react",
        "podcast",
        "cortes"
    ];

    private readonly IMemoryCache _cache;
    private readonly PlaybackEmbedCandidateCache _embedCandidateCache;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<YouTubeProvider>? _logger;
    private readonly YouTubeRateLimitCircuit _rateLimitCircuit;
    private static long _mediaLookupWaiters;
    private static long _albumResolutionWaiters;
    private readonly YoutubeClient _youtube;
    private readonly ConcurrentDictionary<string, SingleFlightEntry> _sharedFlights = new(StringComparer.Ordinal);

    internal sealed class SingleFlightEntry(TimeSpan? operationTimeout) : IDisposable
    {
        private readonly object _gate = new();
        private CancellationTokenSource? _cts = operationTimeout is { } timeout && timeout > TimeSpan.Zero
            ? new CancellationTokenSource(timeout)
            : new CancellationTokenSource();
        private int _activeWaiters;
        private bool _cancelRequested;
        private bool _cancelling;
        private bool _taskCompleted;
        private bool _disposed;

        public Lazy<Task<object?>> TaskLazy = null!;

        internal bool IsDisposed
        {
            get
            {
                lock (_gate)
                    return _disposed;
            }
        }

        public CancellationToken GetToken()
        {
            lock (_gate)
            {
                if (_disposed || _cts is null)
                    return new CancellationToken(canceled: true);
                return _cts.Token;
            }
        }

        public bool TryEnterWaiter(out int waitersAfterJoin)
        {
            lock (_gate)
            {
                if (_cancelRequested || _taskCompleted || _disposed)
                {
                    waitersAfterJoin = 0;
                    return false;
                }

                waitersAfterJoin = ++_activeWaiters;
                return true;
            }
        }

        public void MarkTaskCompleted()
        {
            CancellationTokenSource? toDispose = null;
            lock (_gate)
            {
                _taskCompleted = true;
                if (_activeWaiters == 0 && !_cancelling && !_disposed)
                {
                    _disposed = true;
                    toDispose = _cts;
                    _cts = null;
                }
            }

            toDispose?.Dispose();
        }

        public void ReleaseWaiter(string key, ConcurrentDictionary<string, SingleFlightEntry> registry)
        {
            CancellationTokenSource? toCancel = null;
            CancellationTokenSource? toDispose = null;
            var removeEntry = false;

            lock (_gate)
            {
                _activeWaiters--;
                if (_activeWaiters == 0)
                {
                    if (!_taskCompleted && !_cancelRequested)
                    {
                        _cancelRequested = true;
                        _cancelling = true;
                        removeEntry = true;
                        toCancel = _cts;
                    }
                    else if (_taskCompleted && !_cancelling && !_disposed)
                    {
                        _disposed = true;
                        toDispose = _cts;
                        _cts = null;
                    }
                }
            }

            if (removeEntry)
                registry.TryRemove(new KeyValuePair<string, SingleFlightEntry>(key, this));

            if (toCancel is not null)
            {
                try
                {
                    toCancel.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    CancellationTokenSource? deferredDispose = null;
                    lock (_gate)
                    {
                        _cancelling = false;
                        if (_taskCompleted && _activeWaiters == 0 && !_disposed)
                        {
                            _disposed = true;
                            deferredDispose = _cts;
                            _cts = null;
                        }
                    }

                    deferredDispose?.Dispose();
                }
            }

            toDispose?.Dispose();
        }

        public void Dispose()
        {
            CancellationTokenSource? toDispose;
            lock (_gate)
            {
                if (_disposed || _cancelling) return;
                _disposed = true;
                toDispose = _cts;
                _cts = null;
            }

            toDispose?.Dispose();
        }
    }
    private readonly ConcurrentDictionary<string, Lazy<Task<AlbumTracklistResponse>>> _albumTracklistFlights = new(StringComparer.Ordinal);

    public YouTubeProvider(
        IMemoryCache cache,
        IHttpClientFactory? httpClientFactory = null,
        IConfiguration? configuration = null,
        ILogger<YouTubeProvider>? logger = null,
        YouTubeRateLimitCircuit? rateLimitCircuit = null,
        PlaybackEmbedCandidateCache? embedCandidateCache = null)
    {
        _cache = cache;
        _embedCandidateCache = embedCandidateCache ?? new PlaybackEmbedCandidateCache(cache);
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
        _rateLimitCircuit = rateLimitCircuit ?? new YouTubeRateLimitCircuit(TimeProvider.System);
        _youtube = new YoutubeClient(CreateClient("YoutubeExplode"));
    }

    private async Task WaitForGateAsync(SemaphoreSlim gate, string gateName, CancellationToken ct)
    {
        var queued = gateName == "media_lookup"
            ? Interlocked.Increment(ref _mediaLookupWaiters)
            : Interlocked.Increment(ref _albumResolutionWaiters);
        var timer = Stopwatch.StartNew();
        try
        {
            await gate.WaitAsync(ct);
            timer.Stop();
            _logger?.LogInformation("Perf.ProviderGate correlation_id={CorrelationId} gate={Gate} wait_ms={WaitMs:F1} queued={Queued} available={Available}",
                PerformanceCorrelation.CurrentId, gateName, timer.Elapsed.TotalMilliseconds, queued, gate.CurrentCount);
        }
        catch (OperationCanceledException)
        {
            timer.Stop();
            _logger?.LogInformation("Perf.ProviderGate correlation_id={CorrelationId} gate={Gate} outcome=cancelled wait_ms={WaitMs:F1} queued={Queued}",
                PerformanceCorrelation.CurrentId, gateName, timer.Elapsed.TotalMilliseconds, queued);
            throw;
        }
        finally
        {
            if (gateName == "media_lookup") Interlocked.Decrement(ref _mediaLookupWaiters);
            else Interlocked.Decrement(ref _albumResolutionWaiters);
        }
    }

    public void Dispose()
    {
    }

    private bool TryGetCacheItem<T>(string key, out T? value)
    {
        if (_cache.TryGetValue(key, out object? boxedValue) && boxedValue is T typedValue)
        {
            _logger?.LogDebug("Perf.Cache correlation_id={CorrelationId} outcome=hit category={Category}",
                PerformanceCorrelation.CurrentId, key.Split(':', 2)[0]);
            value = typedValue;
            return true;
        }

        _logger?.LogDebug("Perf.Cache correlation_id={CorrelationId} outcome=miss category={Category}",
            PerformanceCorrelation.CurrentId, key.Split(':', 2)[0]);
        value = default;
        return false;
    }

    private void SetCacheItem<T>(string key, T value, TimeSpan ttl)
    {
        _cache.Set(key, value, ttl);
    }

    internal async Task<T> RunSingleFlightAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken callerToken,
        TimeSpan? operationTimeout = null)
    {
        callerToken.ThrowIfCancellationRequested();

        SingleFlightEntry entry;
        while (true)
        {
            var candidate = new SingleFlightEntry(operationTimeout);
            candidate.TaskLazy = new Lazy<Task<object?>>(async () =>
            {
                try
                {
                    object? boxed = await factory(candidate.GetToken());
                    return boxed;
                }
                finally
                {
                    _sharedFlights.TryRemove(new KeyValuePair<string, SingleFlightEntry>(key, candidate));
                    candidate.MarkTaskCompleted();
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication);

            entry = _sharedFlights.GetOrAdd(key, candidate);
            var isJoin = !ReferenceEquals(candidate, entry);
            if (isJoin)
            {
                candidate.Dispose();
            }

            if (!entry.TryEnterWaiter(out var waitersAfterJoin))
            {
                _sharedFlights.TryRemove(new KeyValuePair<string, SingleFlightEntry>(key, entry));
                callerToken.ThrowIfCancellationRequested();
                continue;
            }

            if (isJoin && waitersAfterJoin > 1)
            {
                var isArtistFlight = key.StartsWith("yt:artist-profile:", StringComparison.Ordinal)
                    || key.StartsWith("yt:artist-albums:", StringComparison.Ordinal);
                if (isArtistFlight)
                {
                    var category = string.Join(':', key.Split(':').Take(3));
                    _logger?.LogInformation("Perf.SingleFlight correlation_id={CorrelationId} category={Category} outcome=joined",
                        PerformanceCorrelation.CurrentId, category);
                }
            }

            break;
        }

        var sharedTask = entry.TaskLazy.Value;
        try
        {
            object? completed = await sharedTask.WaitAsync(callerToken);
            return (T)completed!;
        }
        finally
        {
            entry.ReleaseWaiter(key, _sharedFlights);
        }
    }

    private HttpClient CreateClient(string name)
    {
        if (_httpClientFactory is null)
            return string.Equals(name, "YoutubeExplode", StringComparison.Ordinal)
                ? CreateFallbackYouTubeClient()
                : FallbackHttp;

        try
        {
            var client = _httpClientFactory.CreateClient(name);
            if (client.Timeout == TimeSpan.Zero)
                client.Timeout = TimeSpan.FromSeconds(5);
            return client;
        }
        catch
        {
            return string.Equals(name, "YoutubeExplode", StringComparison.Ordinal)
                ? CreateFallbackYouTubeClient()
                : FallbackHttp;
        }
    }

    private HttpClient CreateFallbackYouTubeClient()
    {
        var handler = new YouTubeRateLimitCircuitHandler(_rateLimitCircuit)
        {
            InnerHandler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 24
            }
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }

    private static string NormalizeCacheKey(string? value) =>
        MultiSpaceRegex().Replace((value ?? string.Empty).Trim().ToLowerInvariant(), " ");

    public async Task<TrackLyricsResponse> GetLyricsAsync(
        string? title,
        string? artist,
        int? durationSeconds,
        CancellationToken ct = default)
    {
        var rawTitle = (title ?? string.Empty).Trim();
        var rawArtist = CleanArtist((artist ?? string.Empty).Trim());

        if (string.IsNullOrWhiteSpace(rawTitle))
            return new TrackLyricsResponse(false, false, []);

        var (splitArtist, splitTitle) = SplitArtistAndTitle(
            StripVariantSuffixes(CleanTitle(rawTitle)),
            rawArtist);

        var cleanTitle = CleanTitleForLyrics(
            string.IsNullOrWhiteSpace(splitTitle) ? rawTitle : splitTitle);
        var cleanArtist = CleanArtistForLyrics(
            string.IsNullOrWhiteSpace(splitArtist) ? rawArtist : splitArtist);

        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = rawTitle;

        var cacheKey = $"yt:lyrics:v2:{NormalizeCacheKey(cleanArtist)}::{NormalizeCacheKey(cleanTitle)}::{durationSeconds ?? 0}";
        if (TryGetCacheItem<TrackLyricsResponse>(cacheKey, out var cached) && cached is not null)
            return cached;

        return await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<TrackLyricsResponse>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            try
            {
                using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                lookupCts.CancelAfter(TimeSpan.FromSeconds(6));
                var token = lookupCts.Token;

                var client = CreateClient("MediaLookup");

                var queryParams = new List<string> { $"track_name={Uri.EscapeDataString(cleanTitle)}" };
                if (!string.IsNullOrWhiteSpace(cleanArtist))
                    queryParams.Add($"artist_name={Uri.EscapeDataString(cleanArtist)}");
                if (durationSeconds is > 0)
                    queryParams.Add($"duration={durationSeconds.Value}");

                LrclibResult? song = null;

                try
                {
                    using var directRes = await client.GetAsync(
                        $"https://lrclib.net/api/get?{string.Join("&", queryParams)}",
                        token);

                    if (directRes.IsSuccessStatusCode)
                    {
                        song = await directRes.Content.ReadFromJsonAsync<LrclibResult>(token);
                    }
                }
                catch
                {
                }

                if (song is null || (string.IsNullOrWhiteSpace(song.SyncedLyrics) && string.IsNullOrWhiteSpace(song.PlainLyrics)))
                {
                    try
                    {
                        var searchTerm = string.IsNullOrWhiteSpace(cleanArtist)
                            ? cleanTitle
                            : $"{cleanArtist} {cleanTitle}";

                        var candidates = await client.GetFromJsonAsync<List<LrclibResult>>(
                            $"https://lrclib.net/api/search?q={Uri.EscapeDataString(searchTerm)}",
                            token);

                        song = candidates?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.SyncedLyrics))
                            ?? candidates?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.PlainLyrics));
                    }
                    catch
                    {
                    }
                }

                if (song is not null && !string.IsNullOrWhiteSpace(song.SyncedLyrics))
                {
                    var syncedLines = ParseSyncedLyrics(song.SyncedLyrics);
                    if (syncedLines.Count > 0)
                    {
                        var res = new TrackLyricsResponse(true, true, syncedLines);
                        SetCacheItem(cacheKey, res, TimeSpan.FromHours(12));
                        return res;
                    }
                }

                if (song is not null && !string.IsNullOrWhiteSpace(song.PlainLyrics))
                {
                    var plainLines = ParsePlainLyrics(song.PlainLyrics);
                    if (plainLines.Count > 0)
                    {
                        var res = new TrackLyricsResponse(true, false, plainLines);
                        SetCacheItem(cacheKey, res, TimeSpan.FromHours(12));
                        return res;
                    }
                }

                if (!string.IsNullOrWhiteSpace(cleanArtist) && !string.IsNullOrWhiteSpace(cleanTitle))
                {
                    try
                    {
                        var ovhData = await client.GetFromJsonAsync<LyricsOvhResult>(
                            $"https://api.lyrics.ovh/v1/{Uri.EscapeDataString(cleanArtist)}/{Uri.EscapeDataString(cleanTitle)}",
                            token);

                        if (!string.IsNullOrWhiteSpace(ovhData?.Lyrics))
                        {
                            var ovhLines = ParsePlainLyrics(ovhData.Lyrics);
                            if (ovhLines.Count > 0)
                            {
                                var res = new TrackLyricsResponse(true, false, ovhLines);
                                SetCacheItem(cacheKey, res, TimeSpan.FromHours(12));
                                return res;
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                var empty = new TrackLyricsResponse(false, false, []);
                SetCacheItem(cacheKey, empty, TimeSpan.FromMinutes(5));
                return empty;
            }
            catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
            {
                return new TrackLyricsResponse(false, false, []);
            }
            catch
            {
                return new TrackLyricsResponse(false, false, []);
            }
        }, ct);
    }

    private static string CleanTitleForLyrics(string title)
    {
        var cleaned = FeatSuffixRegex().Replace(title, string.Empty);
        cleaned = FeatExtractRegex().Replace(cleaned, string.Empty);
        cleaned = VariantSuffixRegex().Replace(cleaned, string.Empty);
        cleaned = EmptyBracketsRegex().Replace(cleaned, string.Empty);
        return MultiSpaceRegex().Replace(cleaned, " ").Trim(' ', '-', '–', '—', '|');
    }

    private static string CleanArtistForLyrics(string artist)
    {
        var cleaned = CleanArtist(artist);
        var commaIdx = cleaned.IndexOf(',');
        if (commaIdx > 0)
            cleaned = cleaned[..commaIdx];
        cleaned = FeatExtractRegex().Replace(cleaned, string.Empty);
        return MultiSpaceRegex().Replace(cleaned, " ").Trim(' ', '-', '–', '—', '|');
    }

    private static List<LyricLineDto> ParseSyncedLyrics(string lrc)
    {
        var lines = new List<LyricLineDto>();
        foreach (var rawLine in lrc.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var match = LrcTimestampRegex().Match(rawLine);
            if (!match.Success) continue;

            var text = match.Groups[4].Value.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            var minutes = int.Parse(match.Groups[1].Value);
            var seconds = int.Parse(match.Groups[2].Value);
            var fracRaw = match.Groups[3].Value;

            double fraction = 0;
            if (!string.IsNullOrEmpty(fracRaw))
            {
                var normalizedFrac = fracRaw.PadRight(3, '0')[..3];
                fraction = int.Parse(normalizedFrac) / 1000.0;
            }

            var totalSeconds = Math.Round(minutes * 60 + seconds + fraction, 2);
            lines.Add(new LyricLineDto(totalSeconds, text));
        }
        return lines;
    }

    private static List<LyricLineDto> ParsePlainLyrics(string plain) =>
        plain
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => new LyricLineDto(null, line))
            .ToList();

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
        string query,
        string baseUrl,
        int limit = 25,
        bool officialOnly = true,
        CancellationToken ct = default)
    {
        try
        {
            var detailed = await SearchDetailedAsync(query, baseUrl, limit, officialOnly, ct);
            return detailed.Select(d => d.Track).ToList();
        }
        catch (YoutubeExplode.Exceptions.RequestLimitExceededException ex)
        {
            RecordRateLimitWithoutHeader();
            TimeSpan? retryAfter = _rateLimitCircuit.TryGetRemaining(out var remaining) ? remaining : null;
            throw new YouTubeTemporarilyUnavailableException("YouTube rate limit was exceeded during candidate search.", ex, retryAfter);
        }
        catch (YouTubeRateLimitCircuitOpenException ex)
        {
            throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited during candidate search.", ex, ex.RetryAfter);
        }
        catch (Exception ex) when (ex.GetBaseException() is YouTubeRateLimitCircuitOpenException)
        {
            var circuitError = (YouTubeRateLimitCircuitOpenException)ex.GetBaseException();
            throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited during candidate search.", ex, circuitError.RetryAfter);
        }
        catch (Exception ex) when (ex.GetBaseException() is YoutubeExplode.Exceptions.RequestLimitExceededException)
        {
            RecordRateLimitWithoutHeader();
            throw CreateTemporaryUnavailable("YouTube rate limit was exceeded during candidate search.", ex);
        }
    }

    internal static string BuildVideoMetadataCacheKey(string videoId) =>
        $"yt:video-metadata:v2:{(videoId ?? string.Empty).Trim()}";

    internal static YouTubeCatalogTrack RebindTrackStreamUrl(
        YouTubeCatalogTrack track,
        string baseUrl) =>
        track with
        {
            StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                baseUrl, track.Provider, track.ExternalId)
        };

    public async Task<YouTubeCatalogTrack?> GetTrackByIdAsync(
        string videoId,
        string baseUrl,
        CancellationToken ct = default)
    {
        var parsedId = VideoId.TryParse(videoId);
        if (parsedId is null) return null;
        var cacheKey = BuildVideoMetadataCacheKey(parsedId.Value.Value);
        if (TryGetCacheItem<YouTubeCatalogTrack>(cacheKey, out var cached) && cached is not null)
            return RebindTrackStreamUrl(cached, baseUrl);

        try
        {
            var sharedTrack = await RunSingleFlightAsync(cacheKey, async sharedCt =>
            {
                if (TryGetCacheItem<YouTubeCatalogTrack>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                    return doubleChecked;

                try
                {
                    var video = await _youtube.Videos.GetAsync(parsedId.Value, sharedCt);
                    var rawCleanTitle = StripVariantSuffixes(CleanTitle(video.Title));
                    var rawCleanArtist = CleanArtist(video.Author.ChannelTitle);
                    var (artist, title) = SplitArtistAndTitle(rawCleanTitle, rawCleanArtist);
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
                        throw new YouTubeMetadataResolutionException("YouTube returned incomplete seed metadata.");
                    var thumbnail = PickBestThumbnailUrl(video.Thumbnails, video.Id.Value, preferSquare: true)
                        ?? $"https://i.ytimg.com/vi/{video.Id.Value}/sddefault.jpg";
                    var track = new YouTubeCatalogTrack(
                        "youtube",
                        video.Id.Value,
                        title,
                        artist,
                        string.Empty,
                        (int)(video.Duration?.TotalSeconds ?? 0),
                        thumbnail,
                        string.Empty);
                    SetCacheItem(cacheKey, track, TimeSpan.FromHours(6));
                    return track;
                }
                catch (YoutubeExplode.Exceptions.RequestLimitExceededException ex)
                {
                    RecordRateLimitWithoutHeader();
                    TimeSpan? retryAfter = _rateLimitCircuit.TryGetRemaining(out var remaining) ? remaining : null;
                    throw new YouTubeTemporarilyUnavailableException("YouTube rate limit was exceeded while resolving seed metadata.", ex, retryAfter);
                }
                catch (YouTubeRateLimitCircuitOpenException ex)
                {
                    throw new YouTubeTemporarilyUnavailableException("YouTube remains temporarily rate limited.", ex, ex.RetryAfter);
                }
                catch (YoutubeExplode.Exceptions.VideoUnavailableException ex)
                {
                    throw new YouTubeVideoUnavailableException("The requested YouTube video was not found or is unavailable.", ex);
                }
                catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var baseException = ex.GetBaseException();
                    if (baseException is YouTubeRateLimitCircuitOpenException circuitOpen)
                        throw new YouTubeTemporarilyUnavailableException("YouTube remains temporarily rate limited.", ex, circuitOpen.RetryAfter);
                    if (baseException is YoutubeExplode.Exceptions.RequestLimitExceededException)
                    {
                        RecordRateLimitWithoutHeader();
                        throw CreateTemporaryUnavailable("YouTube rate limit was exceeded while resolving seed metadata.", ex);
                    }
                    throw new YouTubeMetadataResolutionException("YouTube seed metadata could not be resolved.", ex);
                }
            }, ct);

            return RebindTrackStreamUrl(sharedTrack, baseUrl);
        }
        catch (YouTubeTemporarilyUnavailableException)
        {
            throw;
        }
    }

    public async Task<IReadOnlyList<YouTubeSearchCandidate>> SearchDetailedAsync(
        string query,
        string baseUrl,
        int limit = 25,
        bool officialOnly = true,
        CancellationToken ct = default)
    {
        return (await SearchDetailedResultAsync(query, baseUrl, limit, officialOnly, ct)).Candidates;
    }

    internal async Task<IReadOnlyList<YouTubeSearchCandidate>> SearchEmbedAlternativesAsync(
        string query,
        string? expectedArtist,
        string baseUrl,
        int limit = 18,
        CancellationToken ct = default)
    {
        var result = await SearchDetailedResultAsync(
            query,
            baseUrl,
            limit,
            officialOnly: true,
            ct,
            expectedArtist: expectedArtist,
            operation: "youtube_embed_alternative_search");
        return result.AllFilteredCandidates ?? result.Candidates;
    }

    public async Task<IReadOnlyList<YouTubeSearchCandidate>> SearchTrackMetadataAsync(
        string query,
        int limit = 18,
        CancellationToken ct = default)
    {
        var cleanQuery = (query ?? string.Empty).Trim();
        if (cleanQuery.Length < 2 || limit <= 0)
            return [];

        var cacheKey = $"yt:dz-tracks:v1:{NormalizeCacheKey(cleanQuery)}:{limit}";
        if (TryGetCacheItem<IReadOnlyList<YouTubeSearchCandidate>>(cacheKey, out var cached) && cached is not null)
            return cached;

        return await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<IReadOnlyList<YouTubeSearchCandidate>>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            var results = new List<YouTubeSearchCandidate>();
            try
            {
                await WaitForGateAsync(MediaLookupSemaphore, "media_lookup", sharedCt);
                try
                {
                    using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                    lookupCts.CancelAfter(TimeSpan.FromSeconds(4));
                    var client = CreateClient("Deezer");
                    var url = $"https://api.deezer.com/search?q={Uri.EscapeDataString(cleanQuery)}&limit={Math.Clamp(limit, 1, 25)}";
                    var json = await client.GetStringAsync(url, lookupCts.Token);

                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            var trackId = item.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var parsedId)
                                ? parsedId
                                : 0L;
                            var title = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? string.Empty : string.Empty;
                            var duration = item.TryGetProperty("duration", out var durProp) && durProp.TryGetInt32(out var parsedDur)
                                ? parsedDur
                                : 0;
                            var artistName = item.TryGetProperty("artist", out var artistObj)
                                && artistObj.TryGetProperty("name", out var artistNameProp)
                                ? artistNameProp.GetString() ?? string.Empty
                                : string.Empty;
                            var albumTitle = item.TryGetProperty("album", out var albumObj)
                                && albumObj.TryGetProperty("title", out var albumTitleProp)
                                ? albumTitleProp.GetString() ?? string.Empty
                                : string.Empty;
                            var cover = item.TryGetProperty("album", out var albumArtObj)
                                ? (albumArtObj.TryGetProperty("cover_xl", out var xlProp) ? xlProp.GetString()
                                    : albumArtObj.TryGetProperty("cover_big", out var bigProp) ? bigProp.GetString()
                                    : albumArtObj.TryGetProperty("cover_medium", out var medProp) ? medProp.GetString()
                                    : string.Empty)
                                : string.Empty;

                            if (trackId <= 0 || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artistName))
                                continue;

                            var track = new YouTubeCatalogTrack(
                                "deezer",
                                trackId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                title.Trim(),
                                artistName.Trim(),
                                albumTitle.Trim(),
                                duration,
                                cover ?? string.Empty,
                                string.Empty);

                            results.Add(new YouTubeSearchCandidate(
                                Track: track,
                                ChannelId: string.Empty,
                                ChannelTitle: artistName.Trim(),
                                Description: string.Empty,
                                ViewCount: 0));

                            if (results.Count >= limit)
                                break;
                        }
                    }
                }
                finally
                {
                    MediaLookupSemaphore.Release();
                }
            }
            catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Perf.SearchTracks source=deezer outcome=failed error={ErrorType}", ex.GetType().Name);
            }

            IReadOnlyList<YouTubeSearchCandidate> finalResults = results;
            if (finalResults.Count > 0)
                SetCacheItem(cacheKey, finalResults, TimeSpan.FromMinutes(15));
            return finalResults;
        }, ct);
    }

    public async Task<IReadOnlyList<ArtistCardDto>> SearchArtistMetadataAsync(
        string query,
        int limit = 8,
        CancellationToken ct = default)
    {
        var cleanQuery = ArtistNameNormalizer.NormalizeWhitespace(query);
        var canonicalQuery = ArtistNameNormalizer.NormalizeKey(cleanQuery);
        if (cleanQuery.Length < 2 || canonicalQuery.Length < 2 || limit <= 0)
            return [];

        var effectiveLimit = Math.Clamp(limit, 1, 25);
        var cacheKey = $"yt:dz-artists:v2:{canonicalQuery}:{effectiveLimit}";
        if (TryGetCacheItem<IReadOnlyList<ArtistCardDto>>(cacheKey, out var cached) && cached is not null)
            return cached;

        return await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<IReadOnlyList<ArtistCardDto>>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            var results = new List<ArtistCardDto>();
            try
            {
                await WaitForGateAsync(MediaLookupSemaphore, "media_lookup", sharedCt);
                try
                {
                    using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                    lookupCts.CancelAfter(TimeSpan.FromSeconds(4));
                    var client = CreateClient("Deezer");
                    var url = $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(cleanQuery)}&limit={effectiveLimit}";
                    var json = await client.GetStringAsync(url, lookupCts.Token);

                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            var artistId = item.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var parsedId)
                                ? parsedId
                                : 0L;
                            var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? string.Empty : string.Empty;
                            var picture = item.TryGetProperty("picture_xl", out var xlProp) ? xlProp.GetString()
                                : item.TryGetProperty("picture_big", out var bigProp) ? bigProp.GetString()
                                : item.TryGetProperty("picture_medium", out var medProp) ? medProp.GetString()
                                : string.Empty;

                            if (artistId <= 0 || string.IsNullOrWhiteSpace(name))
                                continue;

                            results.Add(new ArtistCardDto(
                                $"deezer-artist-{artistId}",
                                name.Trim(),
                                "Artista",
                                picture ?? string.Empty));

                            if (results.Count >= effectiveLimit)
                                break;
                        }
                    }
                }
                finally
                {
                    MediaLookupSemaphore.Release();
                }
            }
            catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Perf.SearchArtists source=deezer outcome=failed error={ErrorType}", ex.GetType().Name);
            }

            IReadOnlyList<ArtistCardDto> finalResults = results;
            if (finalResults.Count > 0)
                SetCacheItem(cacheKey, finalResults, TimeSpan.FromMinutes(15));
            return finalResults;
        }, ct);
    }

    private async Task<DetailedCandidateSearchResult> SearchDetailedResultAsync(
        string query,
        string baseUrl,
        int limit,
        bool officialOnly,
        CancellationToken ct,
        string? expectedArtist = null,
        string operation = "youtube_video_search")
    {
        try
        {
            return await SearchDetailedCoreAsync(query, baseUrl, limit, officialOnly, ct, expectedArtist, operation);
        }
        catch (YouTubeTemporarilyUnavailableException)
        {
            throw;
        }
        catch (YouTubeRateLimitCircuitOpenException ex)
        {
            throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited during candidate search.", ex, ex.RetryAfter);
        }
        catch (YoutubeExplode.Exceptions.RequestLimitExceededException ex)
        {
            RecordRateLimitWithoutHeader();
            throw CreateTemporaryUnavailable("YouTube rate limit was exceeded during candidate search.", ex);
        }
        catch (Exception ex) when (ex.GetBaseException() is YouTubeRateLimitCircuitOpenException)
        {
            var circuitError = (YouTubeRateLimitCircuitOpenException)ex.GetBaseException();
            throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited during candidate search.", ex, circuitError.RetryAfter);
        }
        catch (Exception ex) when (ex.GetBaseException() is YoutubeExplode.Exceptions.RequestLimitExceededException)
        {
            RecordRateLimitWithoutHeader();
            throw CreateTemporaryUnavailable("YouTube rate limit was exceeded during candidate search.", ex);
        }
    }

    internal static readonly TimeSpan InteractiveSearchTimeout = TimeSpan.FromSeconds(10);

    internal static async Task<T> RunWithInteractiveTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan timeout,
        CancellationToken sharedCt)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await operation(timeoutCts.Token).WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !sharedCt.IsCancellationRequested)
        {
            throw new TimeoutException($"A busca interativa no YouTube excedeu o limite de {timeout.TotalSeconds:0.#}s.", ex);
        }
    }

    internal static string BuildCandidatesCacheKey(
        string? normalizedQuery,
        int limit,
        bool officialOnly,
        string? expectedArtist) =>
        $"yt:candidates:v38:{NormalizeCacheKey(normalizedQuery)}:{limit}:{officialOnly}:{NormalizeCacheKey(expectedArtist)}";

    internal static DetailedCandidateSearchResult RebindCandidateStreamUrls(
        DetailedCandidateSearchResult result,
        string baseUrl)
    {
        if (result.Candidates.Count == 0)
            return result;

        var rebound = result.Candidates
            .Select(candidate => candidate with
            {
                Track = candidate.Track with
                {
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                        baseUrl, candidate.Track.Provider, candidate.Track.ExternalId)
                }
            })
            .ToList();

        return result with { Candidates = rebound };
    }

    private async Task<DetailedCandidateSearchResult> SearchDetailedCoreAsync(
        string query,
        string baseUrl,
        int limit,
        bool officialOnly,
        CancellationToken ct,
        string? expectedArtist,
        string operation)
    {
        var normalizedQuery = query.Trim();
        var cacheKey = BuildCandidatesCacheKey(normalizedQuery, limit, officialOnly, expectedArtist);

        if (TryGetCacheItem<DetailedCandidateSearchResult>(cacheKey, out var cached) && cached is not null)
            return RebindCandidateStreamUrls(cached, baseUrl);

        var baseResult = await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<DetailedCandidateSearchResult>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            var effectiveQuery = string.IsNullOrWhiteSpace(normalizedQuery)
                ? "top hits brasil oficial topic"
                : normalizedQuery;

            var rawResultCount = 0;
            var filteredCandidates = new List<(YouTubeSearchCandidate Candidate, int Score)>();
            var fetchTarget = Math.Clamp(limit * 3, 24, 60);

            SearchBatchConsumption consumption;
            using (ExternalRequestOperation.Begin(operation))
            {
                consumption = await RunWithInteractiveTimeoutAsync(async searchCt =>
                {
                    var batches = ReadVideoSearchBatchesAsync(effectiveQuery, searchCt);
                    return await ConsumeSearchBatchesAsync(batches, fetchTarget, video =>
                    {
                        rawResultCount++;
                        if (string.IsNullOrWhiteSpace(video.Id.Value) || string.IsNullOrWhiteSpace(video.Title))
                            return;

                        var score = ScoreVideo(video, normalizedQuery, officialOnly);
                        if (score <= int.MinValue) return;

                        var durationSeconds = (int)(video.Duration?.TotalSeconds ?? 0);
                        var track = MapSearchVideoToTrack(video, durationSeconds, string.Empty, string.Empty, expectedArtist);
                        var channelId = video.Author?.ChannelId.Value ?? track.Artist;
                        var channelTitle = video.Author?.ChannelTitle ?? track.Artist;
                        filteredCandidates.Add((new YouTubeSearchCandidate(
                            Track: track,
                            ChannelId: channelId,
                            ChannelTitle: channelTitle,
                            Description: string.Empty,
                            ViewCount: 0), score));
                    }, searchCt);
                }, InteractiveSearchTimeout, sharedCt);
            }

            var seenCanonicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var filtered = filteredCandidates
                .OrderByDescending(candidate => candidate.Score)
                .Select(candidate => candidate.Candidate)
                .ToList();
            if (filtered.Count > 1)
            {
                _embedCandidateCache.StoreCandidates(filtered);
            }
            var distinctCandidates = filtered
                .Where(c => seenCanonicalKeys.Add(BuildCanonicalTrackKey(c.Track.Artist, c.Track.Title)))
                .ToList();
            var candidates = TakeRankedCandidates(distinctCandidates, limit);
            var detailed = new DetailedCandidateSearchResult(candidates, rawResultCount, filtered.Count,
                Math.Max(0, filtered.Count - distinctCandidates.Count), consumption.IsPartial, consumption.IsRateLimited, consumption.IsTerminalFailure,
                AllFilteredCandidates: filtered);

            if (consumption.IsPartial)
            {
                _logger?.LogWarning("Perf.YouTubeSearch correlation_id={CorrelationId} operation={Operation} outcome=partial raw_results={RawResults} filtered_candidates={FilteredCandidates} rate_limited={RateLimited} terminal_failure={TerminalFailure}",
                    PerformanceCorrelation.CurrentId, operation, rawResultCount, filtered.Count, consumption.IsRateLimited, consumption.IsTerminalFailure);
            }
            else
            {
                var ttl = candidates.Count > 0 ? TimeSpan.FromMinutes(20) : TimeSpan.FromMinutes(2);
                if (!detailed.IsPartial) SetCacheItem(cacheKey, detailed, ttl);
            }
            return detailed;
        }, ct);

        return RebindCandidateStreamUrls(baseResult, baseUrl);
    }

    private async IAsyncEnumerable<IReadOnlyList<VideoSearchResult>> ReadVideoSearchBatchesAsync(
        string query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var batch in _youtube.Search
            .GetResultBatchesAsync(query, SearchFilter.Video, ct)
            .WithCancellation(ct))
        {
            yield return batch.Items.OfType<VideoSearchResult>().ToArray();
        }
    }

    private async IAsyncEnumerable<IReadOnlyList<YoutubeExplode.Playlists.PlaylistVideo>> ReadPlaylistVideoBatchesAsync(
        YoutubeExplode.Playlists.PlaylistId playlist,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var batch in _youtube.Playlists.GetVideoBatchesAsync(playlist, ct).WithCancellation(ct))
            yield return batch.Items;
    }

    private async IAsyncEnumerable<IReadOnlyList<PlaylistSearchResult>> ReadPlaylistSearchBatchesAsync(
        string query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var batch in _youtube.Search
            .GetResultBatchesAsync(query, SearchFilter.Playlist, ct)
            .WithCancellation(ct))
        {
            yield return batch.Items.OfType<PlaylistSearchResult>().ToArray();
        }
    }

    internal static async Task<SearchBatchConsumption> ConsumeSearchBatchesAsync<T>(
        IAsyncEnumerable<IReadOnlyList<T>> batches,
        int maximumItems,
        Action<T> processItem,
        CancellationToken ct,
        Func<bool>? stopAfterItem = null)
    {
        var consumed = 0;
        await using var enumerator = batches.GetAsyncEnumerator(ct);
        while (true)
        {
            IReadOnlyList<T> batch;
            try
            {
                if (!await enumerator.MoveNextAsync())
                    break;
                batch = enumerator.Current;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (consumed == 0)
                    throw;

                var baseException = ex.GetBaseException();
                var isRateLimited = baseException is YouTubeRateLimitCircuitOpenException
                    or YouTubeTemporarilyUnavailableException
                    or YoutubeExplode.Exceptions.RequestLimitExceededException;
                var isTerminalFailure = isRateLimited
                    || baseException is HttpRequestException { StatusCode: HttpStatusCode.Forbidden };
                return new SearchBatchConsumption(consumed, true, isRateLimited, isTerminalFailure);
            }

            ct.ThrowIfCancellationRequested();
            foreach (var item in batch)
            {
                if (consumed >= maximumItems)
                    return new SearchBatchConsumption(consumed, false, false);

                processItem(item);
                consumed++;
                if (stopAfterItem?.Invoke() == true)
                    return new SearchBatchConsumption(consumed, false, false);
            }

            if (consumed >= maximumItems)
                break;
        }

        return new SearchBatchConsumption(consumed, false, false);
    }

    private void LogPartialBatchFetch(string operation, SearchBatchConsumption consumption)
    {
        if (!consumption.IsPartial) return;
        _logger?.LogWarning("Perf.YouTubeBatchFetch correlation_id={CorrelationId} operation={Operation} outcome=partial items={Items} rate_limited={RateLimited} terminal_failure={TerminalFailure}",
            PerformanceCorrelation.CurrentId, operation, consumption.ItemsConsumed,
            consumption.IsRateLimited, consumption.IsTerminalFailure);
    }

    internal static IReadOnlyList<YouTubeSearchCandidate> TakeRankedCandidates(
        IReadOnlyList<YouTubeSearchCandidate> rankedCandidates,
        int limit) => rankedCandidates.Take(Math.Max(0, limit)).ToList();

    public async Task<YouTubeAlbumSearchResult?> FindAlbumAsync(
        string artist,
        string? albumHint,
        string baseUrl,
        int maxTracks = 50,
        CancellationToken ct = default)
    {
        var queryTerm = string.IsNullOrWhiteSpace(albumHint)
            ? $"{artist} album"
            : $"{artist} {albumHint}";

        var albums = await SearchAlbumsAsync(
            queryTerm,
            artist,
            baseUrl,
            limit: 8,
            maxTracksPerAlbum: maxTracks,
            ct);

        if (albums.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(albumHint))
        {
            var normHint = BuildAlbumDeduplicationKey(artist, albumHint);
            var exactOrClose = albums.FirstOrDefault(a =>
            {
                var normTitle = BuildAlbumDeduplicationKey(a.Artist, a.AlbumTitle);
                return normTitle.Equals(normHint, StringComparison.OrdinalIgnoreCase)
                    || normTitle.Contains(normHint, StringComparison.OrdinalIgnoreCase)
                    || normHint.Contains(normTitle, StringComparison.OrdinalIgnoreCase);
            });

            if (exactOrClose is not null)
                return exactOrClose;
        }

        return albums.OrderByDescending(a => a.Tracks.Count).First();
    }

    private async Task<OfficialArtistChannels> ResolveOfficialArtistChannelsAsync(
        string artistName,
        CancellationToken ct)
    {
        var clean = CleanArtist(artistName).Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return new OfficialArtistChannels(null, null, null);

        var cacheKey = $"yt:official-channels:v3:{NormalizeCacheKey(clean)}";
        if (TryGetCacheItem<OfficialArtistChannels>(cacheKey, out var cached) && cached is not null)
            return cached;

        return await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<OfficialArtistChannels>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            var normTarget = NormalizeForComparison(clean);
            string? mainChannelId = null;
            string? mainChannelTitle = null;
            string? topicChannelId = null;
            var lookupCompleted = true;

            try
            {
                var scanned = 0;
                await foreach (var ch in _youtube.Search.GetChannelsAsync(clean).WithCancellation(sharedCt))
                {
                    scanned++;
                    var rawTitle = (ch.Title ?? string.Empty).Trim();
                    var isTopic = rawTitle.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase);
                    var normTitle = NormalizeForComparison(CleanArtist(rawTitle));

                    if (!normTitle.Equals(normTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        if (scanned >= 8) break;
                        continue;
                    }

                    if (isTopic)
                    {
                        topicChannelId ??= ch.Id.Value;
                    }
                    else if (mainChannelId is null && IsPlausibleArtistName(rawTitle))
                    {
                        mainChannelId = ch.Id.Value;
                        mainChannelTitle = rawTitle;
                    }

                    if (mainChannelId is not null && topicChannelId is not null)
                        break;

                    if (scanned >= 8)
                        break;
                }
            }
            catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lookupCompleted = false;
                _logger?.LogWarning("Perf.ArtistChannels outcome=failed artist={Artist} error={ErrorType}", clean, ex.GetType().Name);
            }

            var result = new OfficialArtistChannels(mainChannelId, topicChannelId, mainChannelTitle);
            if (lookupCompleted)
                SetCacheItem(cacheKey, result, TimeSpan.FromHours(6));
            return result;
        }, ct);
    }

    private async Task<IReadOnlyList<DeezerAlbumInfo>> FetchOfficialDiscographyFromDeezerAsync(
        string artistName,
        CancellationToken ct)
    {
        var clean = CleanArtist(artistName).Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return [];

        var cacheKey = $"dz:discography:v1:{NormalizeCacheKey(clean)}";
        if (TryGetCacheItem<IReadOnlyList<DeezerAlbumInfo>>(cacheKey, out var cached) && cached is not null)
            return cached;

        var sharedOperation = RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<IReadOnlyList<DeezerAlbumInfo>>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            using var operationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = operationDeadline.Token;
            var gateAcquired = false;
            try
            {
                await WaitForGateAsync(MediaLookupSemaphore, "media_lookup", token);
                gateAcquired = true;
                if (TryGetCacheItem<IReadOnlyList<DeezerAlbumInfo>>(cacheKey, out var innerCached) && innerCached is not null)
                    return innerCached;

                var client = CreateClient("Deezer");
                var searchJson = await client.GetStringAsync(
                    $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(clean)}&limit=8",
                    token);

                var normTarget = NormalizeForComparison(clean);
                string? bestArtistId = null;

                using (var searchDoc = JsonDocument.Parse(searchJson))
                {
                    if (searchDoc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            var idStr = item.TryGetProperty("id", out var idProp) ? idProp.ToString() : null;
                            var nameStr = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                            if (string.IsNullOrWhiteSpace(idStr) || string.IsNullOrWhiteSpace(nameStr))
                                continue;

                            var normCandidate = NormalizeForComparison(nameStr);
                            if (normCandidate.Equals(normTarget, StringComparison.OrdinalIgnoreCase))
                            {
                                bestArtistId = idStr;
                                break;
                            }
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(bestArtistId))
                    return [];

                var albumsJson = await client.GetStringAsync(
                    $"https://api.deezer.com/artist/{bestArtistId}/albums?limit=100",
                    token);

                var rawList = new List<(DeezerAlbumInfo Album, int Priority, int Order)>();
                var orderIndex = 0;
                using (var albumsDoc = JsonDocument.Parse(albumsJson))
                {
                    if (albumsDoc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            var albumId = item.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var parsedId)
                                ? parsedId
                                : 0L;
                            var title = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? string.Empty : string.Empty;
                            var recordType = item.TryGetProperty("record_type", out var typeProp) ? typeProp.GetString() ?? string.Empty : string.Empty;
                            var releaseDate = item.TryGetProperty("release_date", out var dateProp) ? dateProp.GetString() ?? string.Empty : string.Empty;
                            var trackCount = item.TryGetProperty("nb_tracks", out var countProp) && countProp.TryGetInt32(out var parsedCount)
                                ? parsedCount
                                : 0;
                            var cover = item.TryGetProperty("cover_xl", out var xlProp) ? xlProp.GetString()
                                : item.TryGetProperty("cover_big", out var bigProp) ? bigProp.GetString()
                                : string.Empty;

                            if (albumId <= 0 || string.IsNullOrWhiteSpace(title))
                                continue;

                            var (normalizedType, priority) = ClassifyAlbumRecordType(recordType);
                            rawList.Add((new DeezerAlbumInfo(
                                albumId,
                                title.Trim(),
                                cover ?? string.Empty,
                                normalizedType,
                                releaseDate,
                                trackCount
                            ), priority, orderIndex++));
                        }
                    }
                }

                var deduplicated = new List<(DeezerAlbumInfo Album, int Priority, int Order)>();
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var orderedCandidates = rawList
                    .OrderBy(x => HasEditionOrLiveNoise(x.Album.Title) ? 1 : 0)
                    .ThenBy(x => x.Album.Title.Length)
                    .ThenByDescending(x => x.Album.ReleaseDate, StringComparer.OrdinalIgnoreCase);

                foreach (var candidate in orderedCandidates)
                {
                    var album = candidate.Album;
                    var dedupKey = BuildAlbumDeduplicationKey(clean, album.Title);
                    if (string.IsNullOrWhiteSpace(dedupKey))
                        continue;

                    if (seenKeys.Add($"{dedupKey}::{album.RecordType}"))
                    {
                        deduplicated.Add((album with
                        {
                            Title = StripAlbumEditionSuffixes(album.Title)
                        }, candidate.Priority, candidate.Order));
                    }
                }

                IReadOnlyList<DeezerAlbumInfo> finalDiscography = deduplicated
                    .OrderBy(x => x.Priority)
                    .ThenBy(x => x.Order)
                    .Select(x => x.Album)
                    .ToList();

                if (finalDiscography.Count > 0)
                    SetCacheItem(cacheKey, finalDiscography, TimeSpan.FromHours(6));

                return finalDiscography;
            }
            catch (OperationCanceledException) when (operationDeadline.IsCancellationRequested)
            {
                throw new TimeoutException("A consulta da discografia Deezer excedeu o limite de tempo, incluindo a espera pela concorrência.");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Perf.ArtistDiscography source=deezer outcome=failed error={ErrorType}", ex.GetType().Name);
                throw;
            }
            finally
            {
                if (gateAcquired) MediaLookupSemaphore.Release();
            }
        }, ct);
        return await sharedOperation;
    }

    internal static string BuildDeezerAlbumTracksCacheKey(long albumId, string artistName) =>
        $"yt:dz-album-tracks:v3:{albumId}:{NormalizeCacheKey(artistName)}";

    internal static IReadOnlyList<YouTubeCatalogTrack> RebindDeezerAlbumTracksStreamUrls(
        IReadOnlyList<YouTubeCatalogTrack> tracks,
        string baseUrl) =>
        tracks.Count == 0
            ? tracks
            : tracks.Select(track => track with
            {
                StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                    baseUrl, track.Provider, track.ExternalId)
            }).ToList();

    internal async Task<IReadOnlyList<YouTubeCatalogTrack>> FetchAlbumTracksFromDeezerAndYouTubeAsync(
        DeezerAlbumInfo album,
        string artistName,
        OfficialArtistChannels officialChannels,
        string baseUrl,
        int maxTracks,
        CancellationToken ct)
    {
        var cacheKey = BuildDeezerAlbumTracksCacheKey(album.Id, artistName);
        if (TryGetCacheItem<IReadOnlyList<YouTubeCatalogTrack>>(cacheKey, out var cached) && cached is not null)
            return RebindDeezerAlbumTracksStreamUrls(cached, baseUrl);

        var sharedResult = await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<IReadOnlyList<YouTubeCatalogTrack>>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            var ytOfficialAlbums = await SearchYouTubeOfficialPlaylistsForAlbumAsync(
                artistName,
                album.Title,
                officialChannels,
                string.Empty,
                maxTracks,
                sharedCt);

            if (ytOfficialAlbums is not null && ytOfficialAlbums.Tracks.Count >= 3)
            {
                var enriched = !string.IsNullOrWhiteSpace(album.CoverUrl)
                    ? ytOfficialAlbums.Tracks.Select(t => t with { ArtworkUrl = album.CoverUrl }).ToList()
                    : ytOfficialAlbums.Tracks.ToList();

                IReadOnlyList<YouTubeCatalogTrack> storedEnriched = RebindDeezerAlbumTracksStreamUrls(enriched, string.Empty);
                SetCacheItem(cacheKey, storedEnriched, TimeSpan.FromHours(6));
                return storedEnriched;
            }

            var deezerTrackTitles = new List<(string Title, int Duration)>();
            try
            {
                using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                lookupCts.CancelAfter(TimeSpan.FromSeconds(4));
                var client = CreateClient("Deezer");
                var json = await client.GetStringAsync(
                    $"https://api.deezer.com/album/{album.Id}/tracks?limit={Math.Clamp(maxTracks, 10, 50)}",
                    lookupCts.Token);

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tr in dataArr.EnumerateArray())
                    {
                        var tTitle = tr.TryGetProperty("title", out var tp) ? tp.GetString() : null;
                        var tDur = tr.TryGetProperty("duration", out var dp) && dp.TryGetInt32(out var dVal) ? dVal : 0;
                        if (!string.IsNullOrWhiteSpace(tTitle))
                            deezerTrackTitles.Add((tTitle.Trim(), tDur));
                    }
                }
            }
            catch
            {
            }

            if (deezerTrackTitles.Count == 0)
                return [];

            var resolvedTracks = new List<YouTubeCatalogTrack>();
            var seenTrackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var chunk in deezerTrackTitles.Take(maxTracks).Chunk(4))
            {
                if (sharedCt.IsCancellationRequested) break;

                var batch = await Task.WhenAll(
                    chunk.Select(async item =>
                    {
                        try
                        {
                            var candidates = await SearchDetailedAsync(
                                $"{artistName} {item.Title} topic",
                                string.Empty,
                                limit: 5,
                                officialOnly: true,
                                sharedCt);

                            var best = SelectMatchingAlbumTrack(candidates, artistName, item.Title, item.Duration);

                            if (best is null)
                                return null;

                            return best with
                            {
                                Album = album.Title,
                                ArtworkUrl = !string.IsNullOrWhiteSpace(album.CoverUrl) ? album.CoverUrl : best.ArtworkUrl
                            };
                        }
                        catch
                        {
                            return null;
                        }
                    }));

                foreach (var track in batch)
                {
                    if (track is null) continue;
                    if (seenTrackKeys.Add(BuildCanonicalTrackKey(track.Artist, track.Title)))
                        resolvedTracks.Add(track);
                }
            }

            IReadOnlyList<YouTubeCatalogTrack> storedResolved = RebindDeezerAlbumTracksStreamUrls(resolvedTracks, string.Empty);
            if (storedResolved.Count > 0)
                SetCacheItem(cacheKey, storedResolved, TimeSpan.FromHours(6));

            return storedResolved;
        }, ct);

        return RebindDeezerAlbumTracksStreamUrls(sharedResult, baseUrl);
    }

    private async Task<YouTubeAlbumSearchResult?> SearchYouTubeOfficialPlaylistsForAlbumAsync(
        string artistName,
        string albumTitle,
        OfficialArtistChannels officialChannels,
        string baseUrl,
        int maxTracksPerAlbum,
        CancellationToken ct)
    {
        var cleanArtist = CleanArtist(artistName).Trim();
        var normTargetAlbum = BuildAlbumDeduplicationKey(cleanArtist, albumTitle);
        if (string.IsNullOrWhiteSpace(normTargetAlbum))
            return null;

        try
        {
            var playlists = new List<PlaylistSearchResult>();
            using (ExternalRequestOperation.Begin("youtube_playlist_search"))
            {
                var consumption = await ConsumeSearchBatchesAsync(
                    ReadPlaylistSearchBatchesAsync($"{cleanArtist} {albumTitle} album", ct), 10,
                    playlists.Add, ct);
                LogPartialBatchFetch("youtube_playlist_search", consumption);
            }

            var matching = playlists
                .Where(pl => IsOfficialChannelMatch(
                    pl.Author?.ChannelId.Value,
                    pl.Author?.ChannelTitle,
                    cleanArtist,
                    officialChannels))
                .Where(pl =>
                {
                    var key = BuildAlbumDeduplicationKey(cleanArtist, pl.Title ?? string.Empty);
                    return key.Equals(normTargetAlbum, StringComparison.OrdinalIgnoreCase)
                        || key.Contains(normTargetAlbum, StringComparison.OrdinalIgnoreCase)
                        || normTargetAlbum.Contains(key, StringComparison.OrdinalIgnoreCase);
                })
                .OrderByDescending(pl => pl.Id.Value.StartsWith("OLAK5uy_", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .FirstOrDefault();

            if (matching is null)
                return null;

            return await ResolveSingleAlbumCandidateAsync(
                matching,
                cleanArtist,
                officialChannels,
                baseUrl,
                maxTracksPerAlbum,
                ct);
        }
        catch
        {
            return null;
        }
    }

    internal static string BuildAlbumsCacheKey(
        string query,
        string? requiredArtist,
        int limit,
        int maxTracksPerAlbum) =>
        $"yt:albums:v36:{NormalizeCacheKey(query)}:{NormalizeCacheKey(requiredArtist)}:{limit}:{maxTracksPerAlbum}";

    internal static IReadOnlyList<YouTubeAlbumSearchResult> RebindAlbumsStreamUrls(
        IReadOnlyList<YouTubeAlbumSearchResult> albums,
        string baseUrl)
    {
        if (albums.Count == 0)
            return albums;

        var hasAnyTracks = false;
        foreach (var album in albums)
        {
            if (album.Tracks.Count > 0)
            {
                hasAnyTracks = true;
                break;
            }
        }

        if (!hasAnyTracks)
            return albums;

        return albums.Select(album => album.Tracks.Count == 0
            ? album
            : album with
            {
                Tracks = album.Tracks.Select(track => track with
                {
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                        baseUrl, track.Provider, track.ExternalId)
                }).ToList()
            }).ToList();
    }

    public async Task<IReadOnlyList<YouTubeAlbumSearchResult>> SearchAlbumsAsync(
        string query,
        string? requiredArtist,
        string baseUrl,
        int limit = 24,
        int maxTracksPerAlbum = 50,
        CancellationToken ct = default)
    {
        var cleanQuery = query.Trim();
        if (string.IsNullOrWhiteSpace(cleanQuery))
            return [];

        var cacheKey = BuildAlbumsCacheKey(cleanQuery, requiredArtist, limit, maxTracksPerAlbum);

        if (TryGetCacheItem<IReadOnlyList<YouTubeAlbumSearchResult>>(cacheKey, out var cached) && cached is not null)
            return RebindAlbumsStreamUrls(cached, baseUrl);

        var sharedResults = await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<IReadOnlyList<YouTubeAlbumSearchResult>>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            OfficialArtistChannels? officialChannels = null;
            if (!string.IsNullOrWhiteSpace(requiredArtist))
                officialChannels = await ResolveOfficialArtistChannelsAsync(requiredArtist, sharedCt);

            var effectiveQuery = cleanQuery.Contains("album", StringComparison.OrdinalIgnoreCase)
                ? cleanQuery
                : $"{cleanQuery} album";

            var rawPlaylists = new List<PlaylistSearchResult>();
            var hasPartialPlaylistSearch = false;
            var maxPlaylistScan = Math.Clamp(limit * 3, 18, 48);

            using (ExternalRequestOperation.Begin("youtube_playlist_search"))
            {
                var consumption = await ConsumeSearchBatchesAsync(
                    ReadPlaylistSearchBatchesAsync(effectiveQuery, sharedCt), maxPlaylistScan,
                    rawPlaylists.Add, sharedCt);
                hasPartialPlaylistSearch = consumption.IsPartial;
                LogPartialBatchFetch("youtube_playlist_search", consumption);
            }

            var rankedPlaylists = rawPlaylists
                .Select(pl => new
                {
                    Playlist = pl,
                    Score = ScorePlaylist(pl, requiredArtist ?? string.Empty, cleanQuery, officialChannels)
                })
                .Where(x => x.Score > int.MinValue)
                .OrderByDescending(x => x.Score)
                .Take(Math.Min(rawPlaylists.Count, limit + 8))
                .ToList();

            var results = new List<YouTubeAlbumSearchResult>();
            var seenAlbumKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Preserve rank order while avoiding work on lower-ranked playlists after enough
            // usable albums have already been resolved.
            foreach (var batch in rankedPlaylists.Chunk(AlbumResolutionConcurrency))
            {
                var resolvedBatch = await Task.WhenAll(batch.Select(async item =>
                {
                    var timer = Stopwatch.StartNew();
                    await WaitForGateAsync(AlbumResolutionSemaphore, "album_resolution", sharedCt);
                    try
                    {
                        var album = await ResolveSingleAlbumCandidateAsync(
                            item.Playlist, requiredArtist, officialChannels, string.Empty, maxTracksPerAlbum, sharedCt);
                        timer.Stop();
                        _logger?.LogInformation(
                            "Perf.AlbumResolution correlation_id={CorrelationId} source=youtube_playlist outcome={Outcome} duration_ms={DurationMs:F1} tracks={TrackCount}",
                            PerformanceCorrelation.CurrentId, album is null ? "discarded" : "success",
                            timer.Elapsed.TotalMilliseconds, album?.Tracks.Count ?? 0);
                        return album;
                    }
                    catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        timer.Stop();
                        _logger?.LogWarning(
                            "Perf.AlbumResolution correlation_id={CorrelationId} source=youtube_playlist outcome=failed duration_ms={DurationMs:F1} error={ErrorType}",
                            PerformanceCorrelation.CurrentId, timer.Elapsed.TotalMilliseconds, ex.GetType().Name);
                        return null;
                    }
                    finally
                    {
                        AlbumResolutionSemaphore.Release();
                    }
                }));

                foreach (var album in resolvedBatch)
                {
                    if (album is null) continue;
                    var dedupKey = BuildAlbumDeduplicationKey(album.Artist, album.AlbumTitle);
                    if (!string.IsNullOrWhiteSpace(dedupKey) && seenAlbumKeys.Add(dedupKey))
                        results.Add(album);
                    if (results.Count >= limit) break;
                }

                if (results.Count >= limit) break;
            }

            IReadOnlyList<YouTubeAlbumSearchResult> finalResults = RebindAlbumsStreamUrls(results, string.Empty);
            var ttl = finalResults.Count > 0 ? TimeSpan.FromMinutes(25) : TimeSpan.FromMinutes(2);
            SetCacheItem(cacheKey, finalResults, ttl);
            return finalResults;
        }, ct);

        return RebindAlbumsStreamUrls(sharedResults, baseUrl);
    }

    private async Task<YouTubeAlbumSearchResult?> ResolveSingleAlbumCandidateAsync(
        PlaylistSearchResult pl,
        string? requiredArtist,
        OfficialArtistChannels? officialChannels,
        string baseUrl,
        int maxTracksPerAlbum,
        CancellationToken ct)
    {
        var rawPlaylistAuthor = pl.Author?.ChannelTitle ?? string.Empty;
        var authorChannelId = pl.Author?.ChannelId.Value ?? string.Empty;
        var cleanPlaylistAuthor = CleanArtist(rawPlaylistAuthor);
        var playlistTitle = pl.Title ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(requiredArtist)
            && !IsOfficialChannelMatch(authorChannelId, rawPlaylistAuthor, requiredArtist, officialChannels))
        {
            return null;
        }

        var resolvedArtist = !string.IsNullOrWhiteSpace(requiredArtist)
            ? CleanArtist(requiredArtist)
            : cleanPlaylistAuthor;

        if (string.IsNullOrWhiteSpace(resolvedArtist))
            resolvedArtist = "Artista";

        var resolvedAlbumTitle = CleanAlbumTitle(playlistTitle, resolvedArtist);
        if (string.IsNullOrWhiteSpace(resolvedAlbumTitle))
            return null;

        var titleLower = playlistTitle.ToLowerInvariant();
        if (titleLower.Contains("megamix")
            || titleLower.Contains("compilation")
            || titleLower.Contains("karaoke")
            || titleLower.Contains("reaction")
            || titleLower.Contains("cover"))
        {
            return null;
        }

        var seenTrackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracks = new List<YouTubeCatalogTrack>();
        var officialTrackCount = 0;
        var playlistThumbUrl = PickBestThumbnailUrl(pl.Thumbnails, pl.Id.Value, preferSquare: true);
        var scannedCount = 0;
        var maxScan = Math.Max(maxTracksPerAlbum * 2, 60);

        try
        {
            using var plCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            plCts.CancelAfter(TimeSpan.FromSeconds(6));

            using (ExternalRequestOperation.Begin("youtube_playlist_videos"))
            {
                var consumption = await ConsumeSearchBatchesAsync(
                    ReadPlaylistVideoBatchesAsync(pl.Id, plCts.Token), maxScan, vid =>
                    {
                        scannedCount++;
                        var seconds = (int)(vid.Duration?.TotalSeconds ?? 0);
                        var channelTitle = vid.Author?.ChannelTitle ?? string.Empty;
                        var videoChannelId = vid.Author?.ChannelId.Value ?? string.Empty;

                        if (string.IsNullOrWhiteSpace(vid.Id.Value)
                            || string.IsNullOrWhiteSpace(vid.Title)
                            || IsHardNoise(vid.Title, channelTitle, seconds, resolvedAlbumTitle))
                            return;

                        var rawArtist = CleanArtist(channelTitle);
                        var rawTitle = StripVariantSuffixes(CleanTitle(vid.Title));
                        var (parsedArtist, parsedTitle) = SplitArtistAndTitle(rawTitle, rawArtist);

                        if (!string.IsNullOrWhiteSpace(requiredArtist))
                        {
                            if (!IsOfficialChannelMatch(videoChannelId, channelTitle, requiredArtist, officialChannels))
                                return;
                            officialTrackCount++;
                        }

                        if (string.IsNullOrWhiteSpace(parsedArtist))
                            parsedArtist = resolvedArtist;

                        if (seenTrackKeys.Add(BuildCanonicalTrackKey(parsedArtist, parsedTitle)))
                        {
                            var art = PickBestThumbnailUrl(vid.Thumbnails, vid.Id.Value, preferSquare: true)
                                ?? playlistThumbUrl
                                ?? string.Empty;

                            tracks.Add(new YouTubeCatalogTrack(
                                "youtube",
                                vid.Id.Value,
                                parsedTitle,
                                parsedArtist,
                                resolvedAlbumTitle,
                                seconds,
                                art,
                                CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, "youtube", vid.Id.Value)
                            ));
                        }
                    }, plCts.Token, () => tracks.Count >= maxTracksPerAlbum);
                if (consumption.IsPartial)
                    _logger?.LogWarning("Perf.YouTubeBatchFetch correlation_id={CorrelationId} operation=youtube_playlist_videos outcome=partial items={Items} rate_limited={RateLimited} terminal_failure={TerminalFailure}",
                        PerformanceCorrelation.CurrentId, consumption.ItemsConsumed, consumption.IsRateLimited, consumption.IsTerminalFailure);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (scannedCount > 0)
                _logger?.LogWarning("Perf.YouTubeBatchFetch correlation_id={CorrelationId} operation=youtube_playlist_videos outcome=partial items={Items} reason=timeout",
                    PerformanceCorrelation.CurrentId, scannedCount);
        }

        if (tracks.Count < 2)
            return null;

        if (!string.IsNullOrWhiteSpace(requiredArtist) && officialTrackCount < 2)
            return null;

        var fallbackYtArt = PickHigherResArtwork(playlistThumbUrl, tracks[0].ArtworkUrl);
        var officialCover = await ResolveOfficialAlbumCoverAsync(resolvedArtist, resolvedAlbumTitle, ct);
        var finalAlbumArt = !string.IsNullOrWhiteSpace(officialCover) ? officialCover : fallbackYtArt;

        if (!string.IsNullOrWhiteSpace(officialCover))
        {
            tracks = tracks
                .Select(t => t with { ArtworkUrl = officialCover })
                .ToList();
        }

        return new YouTubeAlbumSearchResult(
            resolvedAlbumTitle,
            resolvedArtist,
            finalAlbumArt,
            tracks,
            "youtube-playlist",
            pl.Id.Value
        );
    }

    private static bool IsOfficialChannelMatch(
        string? channelId,
        string? rawChannelTitle,
        string requiredArtist,
        OfficialArtistChannels? officialChannels)
    {
        if (!string.IsNullOrWhiteSpace(channelId) && officialChannels is not null)
        {
            if (channelId.Equals(officialChannels.MainChannelId, StringComparison.OrdinalIgnoreCase)
                || channelId.Equals(officialChannels.TopicChannelId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var trimmedAuthor = (rawChannelTitle ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedAuthor))
            return false;

        var normTarget = NormalizeForComparison(CleanArtist(requiredArtist));
        if (string.IsNullOrWhiteSpace(normTarget))
            return false;

        if (trimmedAuthor.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
        {
            var topicArtist = NormalizeForComparison(CleanArtist(trimmedAuthor));
            return topicArtist.Equals(normTarget, StringComparison.OrdinalIgnoreCase);
        }

        if (!IsPlausibleArtistName(trimmedAuthor))
            return false;

        var normAuthor = NormalizeForComparison(CleanArtist(trimmedAuthor));
        return normAuthor.Equals(normTarget, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasEditionOrLiveNoise(string title)
    {
        var lower = title.ToLowerInvariant();
        return AlbumEditionSuffixRegex().IsMatch(lower)
            || lower.Contains("live")
            || lower.Contains("ao vivo")
            || lower.Contains("remix")
            || lower.Contains("commentary")
            || lower.Contains("instrumental");
    }

    private static string StripAlbumEditionSuffixes(string title)
    {
        var cleaned = BracketedEditionRegex().Replace(title, string.Empty);
        cleaned = AlbumEditionSuffixRegex().Replace(cleaned, string.Empty);
        cleaned = EmptyBracketsRegex().Replace(cleaned, string.Empty);
        return MultiSpaceRegex().Replace(cleaned, " ").Trim(' ', '-', '–', '—', ':', '|');
    }

    private static string BuildAlbumDeduplicationKey(string artist, string albumTitle)
    {
        var normArtist = NormalizeForComparison(CleanArtist(artist));
        var baseAlbum = StripAlbumEditionSuffixes(CleanAlbumTitle(albumTitle, artist));
        var normAlbum = NormalizeForComparison(baseAlbum);

        if (string.IsNullOrWhiteSpace(normAlbum))
            return string.Empty;

        return string.IsNullOrWhiteSpace(normArtist)
            ? normAlbum
            : $"{normArtist}::{normAlbum}";
    }

    private static (string NormalizedType, int Priority) ClassifyAlbumRecordType(string? recordType) =>
        (recordType ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "album" => ("album", 0),
            "ep" => ("ep", 1),
            "compile" or "compilation" => ("compilation", 2),
            "single" => ("single", 3),
            _ => ("unknown", 4)
        };

    public static IReadOnlyList<RecommendedAlbumResponse> MapSearchAlbums(
        IReadOnlyList<YouTubeAlbumSearchResult> rawAlbums) =>
        rawAlbums
            .Select((a, idx) => new RecommendedAlbumResponse(
                $"search-album-{idx}-{NormalizeForComparison(a.AlbumTitle).Replace(' ', '-')}",
                a.AlbumTitle,
                a.Artist,
                a.ArtworkUrl,
                a.Tracks.Count,
                a.Tracks,
                a.SourceProvider,
                a.SourceAlbumId,
                TracksLoaded: true
            ))
            .ToList();

    public async Task<IReadOnlyList<ArtistCardDto>> BuildArtistCardsFromTracksAsync(
        string query,
        IReadOnlyList<YouTubeCatalogTrack> tracks,
        CancellationToken ct = default)
    {
        var trimmed = query.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || tracks.Count == 0)
            return [];

        var normalizedQuery = NormalizeForComparison(trimmed);
        var queryTokens = normalizedQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var artistCandidates = new Dictionary<string, (ArtistCardDto Card, int Relevance)>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in tracks)
        {
            var artistName = CleanArtist(t.Artist).Trim();
            if (!IsPlausibleArtistName(artistName))
                continue;

            var normArtist = NormalizeForComparison(artistName);
            var relevance = ComputeArtistQueryRelevance(normArtist, normalizedQuery, queryTokens);

            if (relevance <= 0)
                continue;

            var card = new ArtistCardDto(
                $"artist-{normArtist.Replace(' ', '-')}",
                artistName,
                "Artista",
                t.ArtworkUrl
            );

            if (!artistCandidates.TryGetValue(artistName, out var existing) || relevance > existing.Relevance)
            {
                artistCandidates[artistName] = (card, relevance);
            }
        }

        var orderedArtists = artistCandidates.Values
            .OrderByDescending(x => x.Relevance)
            .ThenBy(x => x.Card.Name.Length)
            .Take(4)
            .Select(x => x.Card)
            .ToList();

        return await Task.WhenAll(
            orderedArtists.Select(async a =>
            {
                var media = await ResolveArtistMediaAsync(a.Name, ct);
                return !string.IsNullOrWhiteSpace(media.AvatarUrl)
                    ? a with { AvatarUrl = media.AvatarUrl }
                    : a;
            }));
    }

    internal static string BuildSearchAlbumsCacheKey(string query, int limit) =>
        $"yt:search-albums:v2:{NormalizeCacheKey(query)}:{limit}";

    internal static IReadOnlyList<RecommendedAlbumResponse> RebindSearchAlbumsStreamUrls(
        IReadOnlyList<RecommendedAlbumResponse> albums,
        string baseUrl) =>
        RebindArtistAlbumsStreamUrls(albums, baseUrl);

    public async Task<IReadOnlyList<RecommendedAlbumResponse>> SearchAlbumMetadataAsync(
        string query,
        string baseUrl,
        int limit = 12,
        CancellationToken ct = default)
    {
        var cleanQuery = (query ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanQuery))
            return [];

        var cacheKey = BuildSearchAlbumsCacheKey(cleanQuery, limit);
        if (TryGetCacheItem<IReadOnlyList<RecommendedAlbumResponse>>(cacheKey, out var cached) && cached is not null)
            return RebindSearchAlbumsStreamUrls(cached, baseUrl);

        var sharedResult = await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<IReadOnlyList<RecommendedAlbumResponse>>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            var results = new List<RecommendedAlbumResponse>();
            var seenAlbumKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDeezerAlbumKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasPartialPlaylistSearch = false;

            // 1. Primary fast metadata lookup via Deezer album search
            try
            {
                using var dzCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                dzCts.CancelAfter(TimeSpan.FromSeconds(4));
                var gateAcquired = false;
                try
                {
                    await WaitForGateAsync(MediaLookupSemaphore, "media_lookup", dzCts.Token);
                    gateAcquired = true;
                    var client = CreateClient("Deezer");
                    var dzLimit = Math.Clamp(limit * 2, 12, 24);
                    var json = await client.GetStringAsync(
                        $"https://api.deezer.com/search/album?q={Uri.EscapeDataString(cleanQuery)}&limit={dzLimit}",
                        dzCts.Token);

                    using var doc = JsonDocument.Parse(json);
                    var deezerRanked = new List<(RecommendedAlbumResponse Album, int Priority, int Order)>();
                    var orderIndex = 0;
                    if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            var albumId = item.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var parsedId)
                                ? parsedId
                                : 0L;
                            var rawTitle = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? string.Empty : string.Empty;
                            var recordType = item.TryGetProperty("record_type", out var typeProp) ? typeProp.GetString() ?? string.Empty : string.Empty;
                            var trackCount = item.TryGetProperty("nb_tracks", out var countProp) && countProp.TryGetInt32(out var parsedCount)
                                ? parsedCount
                                : 0;
                            var cover = item.TryGetProperty("cover_xl", out var xlProp) ? xlProp.GetString()
                                : item.TryGetProperty("cover_big", out var bigProp) ? bigProp.GetString()
                                : string.Empty;
                            var artistName = item.TryGetProperty("artist", out var artistObj)
                                && artistObj.TryGetProperty("name", out var artistNameProp)
                                ? artistNameProp.GetString() ?? string.Empty
                                : string.Empty;

                            if (albumId <= 0 || string.IsNullOrWhiteSpace(rawTitle) || string.IsNullOrWhiteSpace(artistName))
                                continue;

                            var (normalizedType, priority) = ClassifyAlbumRecordType(recordType);
                            var cleanTitle = StripAlbumEditionSuffixes(rawTitle.Trim());
                            if (string.IsNullOrWhiteSpace(cleanTitle))
                                cleanTitle = rawTitle.Trim();

                            var dedupKey = BuildAlbumDeduplicationKey(artistName, cleanTitle);
                            if (string.IsNullOrWhiteSpace(dedupKey)
                                || !seenDeezerAlbumKeys.Add($"{dedupKey}::{normalizedType}"))
                                continue;
                            seenAlbumKeys.Add(dedupKey);

                            deezerRanked.Add((new RecommendedAlbumResponse(
                                $"search-album-deezer-{albumId}",
                                cleanTitle,
                                artistName.Trim(),
                                cover ?? string.Empty,
                                trackCount,
                                [],
                                "deezer",
                                albumId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                TracksLoaded: false), priority, orderIndex++));
                        }
                    }

                    results.AddRange(deezerRanked
                        .OrderBy(x => x.Priority)
                        .ThenBy(x => x.Order)
                        .Take(limit)
                        .Select(x => x.Album));
                }
                finally
                {
                    if (gateAcquired) MediaLookupSemaphore.Release();
                }
            }
            catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Perf.SearchAlbums source=deezer outcome=failed error={ErrorType}", ex.GetType().Name);
            }

            // 2. Supplement/fallback with YouTube playlist metadata (without resolving 50 tracks upfront)
            if (results.Count < Math.Min(limit, 6))
            {
                try
                {
                    using var ytCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                    ytCts.CancelAfter(TimeSpan.FromSeconds(4));
                    var effectiveQuery = cleanQuery.Contains("album", StringComparison.OrdinalIgnoreCase)
                        ? cleanQuery
                        : $"{cleanQuery} album";

                    var rawPlaylists = new List<PlaylistSearchResult>();
                    using (ExternalRequestOperation.Begin("youtube_playlist_search"))
                    {
                        var consumption = await ConsumeSearchBatchesAsync(
                            ReadPlaylistSearchBatchesAsync(effectiveQuery, ytCts.Token), 20,
                            rawPlaylists.Add, ytCts.Token);
                        hasPartialPlaylistSearch |= consumption.IsPartial;
                        LogPartialBatchFetch("youtube_playlist_search", consumption);
                    }

                    var rankedPlaylists = rawPlaylists
                        .Select(pl => new
                        {
                            Playlist = pl,
                            Score = ScorePlaylist(pl, string.Empty, cleanQuery, null)
                        })
                        .Where(x => x.Score > int.MinValue)
                        .OrderByDescending(x => x.Score);

                    foreach (var item in rankedPlaylists)
                    {
                        if (results.Count >= limit) break;
                        var pl = item.Playlist;
                        var cleanAuthor = CleanArtist(pl.Author?.ChannelTitle ?? string.Empty);
                        if (string.IsNullOrWhiteSpace(cleanAuthor))
                            cleanAuthor = "Artista";
                        var cleanTitle = CleanAlbumTitle(pl.Title ?? string.Empty, cleanAuthor);
                        if (string.IsNullOrWhiteSpace(cleanTitle))
                            continue;

                        var dedupKey = BuildAlbumDeduplicationKey(cleanAuthor, cleanTitle);
                        if (string.IsNullOrWhiteSpace(dedupKey) || !seenAlbumKeys.Add(dedupKey))
                            continue;

                        results.Add(new RecommendedAlbumResponse(
                            $"search-album-youtube-{pl.Id.Value}",
                            cleanTitle,
                            cleanAuthor,
                            PickBestThumbnailUrl(pl.Thumbnails, pl.Id.Value, preferSquare: true) ?? string.Empty,
                            0,
                            [],
                            "youtube-playlist",
                            pl.Id.Value,
                            TracksLoaded: false));
                    }
                }
                catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("Perf.SearchAlbums source=youtube_playlist outcome=failed error={ErrorType}", ex.GetType().Name);
                }
            }

            IReadOnlyList<RecommendedAlbumResponse> finalResults = RebindSearchAlbumsStreamUrls(results, string.Empty);
            if (!hasPartialPlaylistSearch)
                SetCacheItem(cacheKey, finalResults, TimeSpan.FromMinutes(finalResults.Count > 0 ? 15 : 1));
            return finalResults;
        }, ct);

        return RebindSearchAlbumsStreamUrls(sharedResult, baseUrl);
    }

    public async Task<CatalogSearchOverviewResponse> SearchOverviewAsync(
        string query,
        string baseUrl,
        CancellationToken ct = default)
    {
        var trimmed = query.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return new CatalogSearchOverviewResponse(trimmed, [], [], []);

        return await SearchOverviewAsync(trimmed, baseUrl,
            () => SearchAsync(trimmed, baseUrl, limit: 18, officialOnly: true, ct), ct);
    }

    public async Task<CatalogSearchOverviewResponse> SearchOverviewAsync(
        string query,
        string baseUrl,
        Func<Task<IReadOnlyList<YouTubeCatalogTrack>>> tracksFactory,
        CancellationToken ct = default)
    {
        var trimmed = query.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return new CatalogSearchOverviewResponse(trimmed, [], [], []);

        var tracksTask = tracksFactory();
        var albumsTask = SearchAlbumMetadataAsync(trimmed, baseUrl, limit: 12, ct);

        await Task.WhenAll(tracksTask, albumsTask);

        var tracks = await tracksTask;
        var albums = await albumsTask;
        var resolvedArtists = await BuildArtistCardsFromTracksAsync(trimmed, tracks, ct);

        return new CatalogSearchOverviewResponse(
            trimmed,
            resolvedArtists,
            albums,
            tracks
        );
    }

    internal static string BuildArtistAlbumsCacheKey(string cleanName) =>
        $"yt:artist-albums:v3:{NormalizeCacheKey(cleanName)}";

    internal static IReadOnlyList<RecommendedAlbumResponse> RebindArtistAlbumsStreamUrls(
        IReadOnlyList<RecommendedAlbumResponse> albums,
        string baseUrl)
    {
        if (albums.Count == 0)
            return albums;

        var hasAnyTracks = false;
        foreach (var album in albums)
        {
            if (album.Tracks.Count > 0)
            {
                hasAnyTracks = true;
                break;
            }
        }

        if (!hasAnyTracks)
            return albums;

        return albums.Select(album => album.Tracks.Count == 0
            ? album
            : album with
            {
                Tracks = album.Tracks.Select(track => track with
                {
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                        baseUrl, track.Provider, track.ExternalId)
                }).ToList()
            }).ToList();
    }

    public async Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(
        string artistName,
        string baseUrl,
        CancellationToken ct = default)
    {
        var cleanName = CleanArtist(artistName).Trim();
        if (string.IsNullOrWhiteSpace(cleanName)) return [];

        var cacheKey = BuildArtistAlbumsCacheKey(cleanName);
        if (TryGetCacheItem<IReadOnlyList<RecommendedAlbumResponse>>(cacheKey, out var cached) && cached is not null)
            return RebindArtistAlbumsStreamUrls(cached, baseUrl);

        var sharedOperation = RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<IReadOnlyList<RecommendedAlbumResponse>>(cacheKey, out var doubleChecked)
                && doubleChecked is not null) return doubleChecked;

            var totalTimer = Stopwatch.StartNew();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            IReadOnlyList<DeezerAlbumInfo> deezerAlbums;
            var deezerFailed = false;
            try
            {
                deezerAlbums = await FetchOfficialDiscographyFromDeezerAsync(cleanName, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException("A consulta de metadados da discografia excedeu o limite de tempo.");
            }
            catch (Exception ex)
            {
                deezerFailed = true;
                deezerAlbums = [];
                _logger?.LogWarning("Perf.artist_discography_metadata correlation_id={CorrelationId} source=deezer outcome=failed error={ErrorType}",
                    PerformanceCorrelation.CurrentId, ex.GetType().Name);
            }

            var albums = deezerAlbums.Select(album => new RecommendedAlbumResponse(
                $"artist-album-deezer-{album.Id}",
                album.Title,
                cleanName,
                album.CoverUrl,
                album.TrackCount,
                [],
                "deezer",
                album.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TracksLoaded: false)).ToList();
            var isPartialResult = false;

            if (albums.Count == 0)
            {
                try
                {
                    var channels = await ResolveOfficialArtistChannelsAsync(cleanName, deadline.Token);
                    var youtubeResult = await SearchOfficialAlbumMetadataAsync(cleanName, channels, deadline.Token);
                    albums = youtubeResult.Albums;
                    isPartialResult = youtubeResult.IsPartial;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("A busca de metadados de álbuns no YouTube excedeu o limite de tempo.");
                }
                catch
                {
                    if (deezerFailed) throw new HttpRequestException("Deezer e YouTube não conseguiram fornecer os metadados da discografia.");
                    throw;
                }
            }

            if (albums.Count == 0 && deezerFailed)
                throw new HttpRequestException("Não foi possível consultar a discografia nos provedores disponíveis.");

            totalTimer.Stop();
            _logger?.LogInformation(
                "Perf.artist_discography_metadata correlation_id={CorrelationId} duration_ms={DurationMs:F1} albums={AlbumCount} source={Source}",
                PerformanceCorrelation.CurrentId, totalTimer.Elapsed.TotalMilliseconds, albums.Count,
                deezerAlbums.Count > 0 ? "deezer" : "youtube_playlist");
            IReadOnlyList<RecommendedAlbumResponse> result = RebindArtistAlbumsStreamUrls(albums, string.Empty);
            if (!isPartialResult)
                SetCacheItem(cacheKey, result, TimeSpan.FromMinutes(result.Count == 0 ? 1 : 25));
            return result;
        }, ct);
        return RebindArtistAlbumsStreamUrls(await sharedOperation, baseUrl);
    }

    private async Task<(List<RecommendedAlbumResponse> Albums, bool IsPartial)> SearchOfficialAlbumMetadataAsync(
        string artistName,
        OfficialArtistChannels channels,
        CancellationToken ct)
    {
        var albums = new List<RecommendedAlbumResponse>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isPartial = false;
        using (ExternalRequestOperation.Begin("youtube_playlist_search"))
        {
            var consumption = await ConsumeSearchBatchesAsync(
                ReadPlaylistSearchBatchesAsync($"{artistName} album", ct), 50, playlist =>
                {
                    if (IsOfficialChannelMatch(playlist.Author?.ChannelId.Value, playlist.Author?.ChannelTitle,
                            artistName, channels))
                    {
                        var title = CleanAlbumTitle(playlist.Title ?? string.Empty, artistName);
                        var key = BuildAlbumDeduplicationKey(artistName, title);
                        if (!string.IsNullOrWhiteSpace(key) && seen.Add(key))
                        {
                            albums.Add(new RecommendedAlbumResponse(
                                $"artist-album-youtube-{playlist.Id.Value}",
                                title,
                                artistName,
                                PickBestThumbnailUrl(playlist.Thumbnails, playlist.Id.Value, preferSquare: true) ?? string.Empty,
                                0,
                                [],
                                "youtube-playlist",
                                playlist.Id.Value,
                                TracksLoaded: false));
                        }
                    }
                }, ct, () => albums.Count >= 24);
            isPartial = consumption.IsPartial;
            LogPartialBatchFetch("youtube_playlist_search", consumption);
        }
        return (albums, isPartial);
    }

    internal static string BuildAlbumTracklistCacheKey(string provider, string id) =>
        $"yt:album-tracklist:v3:{(provider ?? string.Empty).Trim().ToLowerInvariant()}:{(id ?? string.Empty).Trim()}";

    internal static AlbumTracklistResponse RebindAlbumTracklistStreamUrls(
        AlbumTracklistResponse response,
        string baseUrl) =>
        response.Tracks.Count == 0
            ? response
            : response with
            {
                Tracks = response.Tracks.Select(track => track with
                {
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                        baseUrl, track.Provider, track.ExternalId)
                }).ToList()
            };

    public async Task<AlbumTracklistResponse> GetAlbumTracksAsync(
        string sourceProvider,
        string sourceAlbumId,
        string artistName,
        string albumTitle,
        string baseUrl,
        CancellationToken ct = default)
    {
        var provider = sourceProvider.Trim().ToLowerInvariant();
        var id = sourceAlbumId.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(artistName) || string.IsNullOrWhiteSpace(albumTitle))
            throw new ArgumentException("Identificador, artista e título do álbum são obrigatórios.");
        if (provider is not ("deezer" or "youtube-playlist"))
            throw new ArgumentException("Provedor de álbum não suportado.");
        if (provider == "deezer" && !long.TryParse(id, out _))
            throw new ArgumentException("Identificador Deezer inválido.");
        if (provider == "youtube-playlist" && !System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{10,80}$"))
            throw new ArgumentException("Identificador de playlist inválido.");

        var cacheKey = BuildAlbumTracklistCacheKey(provider, id);
        if (TryGetCacheItem<AlbumTracklistResponse>(cacheKey, out var cached) && cached is not null)
            return RebindAlbumTracklistStreamUrls(cached, baseUrl);

        var candidate = new Lazy<Task<AlbumTracklistResponse>>(async () =>
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var timer = Stopwatch.StartNew();
                var gateAcquired = false;
                try
                {
                    await WaitForGateAsync(AlbumResolutionSemaphore, "album_resolution", deadline.Token);
                    gateAcquired = true;
                    var playlistResolution = provider == "youtube-playlist"
                        ? await ResolveYouTubePlaylistTracklistAsync(id, artistName, albumTitle, string.Empty, deadline.Token)
                        : null;
                    var result = playlistResolution?.Response
                        ?? await ResolveDeezerAlbumTracklistAsync(long.Parse(id, System.Globalization.CultureInfo.InvariantCulture), artistName, albumTitle, string.Empty, deadline.Token);
                    result = RebindAlbumTracklistStreamUrls(result, string.Empty);
                    timer.Stop();
                    if (playlistResolution?.IsPartial != true)
                    {
                        if (result.Status == "loaded" || result.Status == "empty")
                            SetCacheItem(cacheKey, result, result.Status == "empty" ? TimeSpan.FromMinutes(2) : TimeSpan.FromHours(6));
                    }
                    _logger?.LogInformation("Perf.AlbumTracklist correlation_id={CorrelationId} provider={Provider} outcome={Outcome} tracks={TrackCount} expected={ExpectedTracks} duration_ms={DurationMs:F1}",
                        PerformanceCorrelation.CurrentId, provider, result.Status, result.Tracks.Count, result.ExpectedTracks, timer.Elapsed.TotalMilliseconds);
                    return result;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("A resolução da tracklist excedeu o limite de tempo, incluindo a espera por concorrência.");
                }
                finally
                {
                    if (gateAcquired) AlbumResolutionSemaphore.Release();
                }
            }
            finally
            {
                _albumTracklistFlights.TryRemove(cacheKey, out _);
            }
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        var flight = _albumTracklistFlights.GetOrAdd(cacheKey, candidate);
        return RebindAlbumTracklistStreamUrls(await flight.Value.WaitAsync(ct), baseUrl);
    }

    private async Task<PlaylistTracklistResolution> ResolveYouTubePlaylistTracklistAsync(
        string playlistId,
        string artistName,
        string albumTitle,
        string baseUrl,
        CancellationToken ct)
    {
        const int maxPlaylistTracks = 50;
        const int maxScannedVideos = 120;
        var tracks = new List<YouTubeCatalogTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var playlist = new YoutubeExplode.Playlists.PlaylistId(playlistId);
        var isPartial = false;
        using (ExternalRequestOperation.Begin("youtube_playlist_videos"))
        {
            var consumption = await ConsumeSearchBatchesAsync(
                ReadPlaylistVideoBatchesAsync(playlist, ct), maxScannedVideos, video =>
                {
                    if (string.IsNullOrWhiteSpace(video.Id.Value) || string.IsNullOrWhiteSpace(video.Title)) return;
                    var duration = (int)(video.Duration?.TotalSeconds ?? 0);
                    if (IsHardNoise(video.Title, video.Author?.ChannelTitle ?? string.Empty, duration, albumTitle)) return;
                    var title = StripVariantSuffixes(CleanTitle(video.Title));
                    var key = BuildCanonicalTrackKey(artistName, title);
                    if (seen.Add(key))
                    {
                        tracks.Add(new YouTubeCatalogTrack(
                            "youtube", video.Id.Value, title, artistName, albumTitle, duration,
                            PickBestThumbnailUrl(video.Thumbnails, video.Id.Value, preferSquare: true) ?? string.Empty,
                            CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, "youtube", video.Id.Value)));
                    }
                }, ct, () => tracks.Count >= maxPlaylistTracks);
            isPartial = consumption.IsPartial;
            if (consumption.IsPartial)
                _logger?.LogWarning("Perf.YouTubeBatchFetch correlation_id={CorrelationId} operation=youtube_playlist_videos outcome=partial items={Items} rate_limited={RateLimited} terminal_failure={TerminalFailure}",
                    PerformanceCorrelation.CurrentId, consumption.ItemsConsumed, consumption.IsRateLimited, consumption.IsTerminalFailure);
        }
        var response = tracks.Count == 0
            ? new AlbumTracklistResponse("empty", 0, [])
            : new AlbumTracklistResponse("loaded", tracks.Count, tracks);
        return new PlaylistTracklistResolution(response, isPartial);
    }

    private async Task<AlbumTracklistResponse> ResolveDeezerAlbumTracklistAsync(
        long albumId,
        string artistName,
        string albumTitle,
        string baseUrl,
        CancellationToken ct)
    {
        const int maxTracksToResolve = 50;
        var client = CreateClient("Deezer");
        var metadata = new List<DeezerAlbumTrack>();
        var seenMetadataIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? albumCoverUrl = null;
        var expectedTotalTracks = 0;
        var metadataOffset = 0;

        void AddDeezerTracks(JsonElement tracks)
        {
            foreach (var item in tracks.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(title)) continue;
                var externalId = item.TryGetProperty("id", out var idProp)
                    ? idProp.ValueKind == JsonValueKind.String ? idProp.GetString() ?? string.Empty
                        : idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var numericId)
                            ? numericId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            : string.Empty
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(externalId) && !seenMetadataIds.Add(externalId)) continue;
                var duration = item.TryGetProperty("duration", out var durationProp) && durationProp.TryGetInt32(out var seconds)
                    ? seconds
                    : 0;
                var trackNumber = item.TryGetProperty("track_position", out var positionProp)
                    && positionProp.TryGetInt32(out var position) && position > 0
                    ? position
                    : (int?)null;
                var trackArtist = item.TryGetProperty("artist", out var artistObj)
                    && artistObj.ValueKind == JsonValueKind.Object
                    && artistObj.TryGetProperty("name", out var artistNameProp)
                    ? artistNameProp.GetString()?.Trim()
                    : null;
                metadata.Add(new DeezerAlbumTrack(
                    externalId,
                    title,
                    string.IsNullOrWhiteSpace(trackArtist) ? artistName : trackArtist,
                    duration,
                    trackNumber));
            }
        }

        try
        {
            using var albumInfoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            albumInfoCts.CancelAfter(TimeSpan.FromSeconds(5));
            var albumJson = await client.GetStringAsync(
                $"https://api.deezer.com/album/{albumId}", albumInfoCts.Token);
            using var albumDoc = JsonDocument.Parse(albumJson);
            var root = albumDoc.RootElement;
            albumCoverUrl = root.TryGetProperty("cover_xl", out var xlProp) ? xlProp.GetString()
                : root.TryGetProperty("cover_big", out var bigProp) ? bigProp.GetString()
                : null;
            if (root.TryGetProperty("nb_tracks", out var nbProp) && nbProp.TryGetInt32(out var nbVal))
                expectedTotalTracks = nbVal;

            if (root.TryGetProperty("tracks", out var tracksObj)
                && tracksObj.TryGetProperty("data", out var embeddedTracks)
                && embeddedTracks.ValueKind == JsonValueKind.Array)
            {
                metadataOffset = embeddedTracks.GetArrayLength();
                AddDeezerTracks(embeddedTracks);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fallback to /tracks pagination below if album root lookup fails.
        }

        if (metadata.Count == 0 || (expectedTotalTracks > metadata.Count && metadata.Count < maxTracksToResolve))
        {
            var index = metadataOffset;
            while (metadata.Count < maxTracksToResolve)
            {
                var json = await client.GetStringAsync(
                    $"https://api.deezer.com/album/{albumId}/tracks?limit=100&index={index}", ct);
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("A resposta Deezer não contém uma lista de faixas válida.");
                var pageCount = data.GetArrayLength();
                AddDeezerTracks(data);
                if (metadata.Count >= maxTracksToResolve) break;
                if (pageCount < 100) break;
                index += pageCount;
            }
        }

        var expectedTracks = Math.Max(expectedTotalTracks, metadata.Count);
        if (metadata.Count == 0) return new AlbumTracklistResponse("empty", 0, []);

        if (_rateLimitCircuit.TryGetRemaining(out var rateLimitRemaining))
        {
            LogAlbumTracklistResolutionUnavailable(0, metadata.Count, expectedTracks, "rate_limited", rateLimitRemaining);
            return CreateDeezerBackedTracklist(metadata, new YouTubeCatalogTrack?[metadata.Count], albumTitle, albumCoverUrl, expectedTracks);
        }

        try
        {
            using var officialPlaylistCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            officialPlaylistCts.CancelAfter(TimeSpan.FromSeconds(6));
            var officialChannels = await ResolveOfficialArtistChannelsAsync(artistName, officialPlaylistCts.Token);
            var ytOfficialAlbum = await SearchYouTubeOfficialPlaylistsForAlbumAsync(
                artistName,
                albumTitle,
                officialChannels,
                baseUrl,
                maxTracksToResolve,
                officialPlaylistCts.Token);

            var minRequiredOfficialTracks = Math.Max(3, (int)Math.Ceiling(metadata.Count * 0.6));
            if (ytOfficialAlbum is not null && ytOfficialAlbum.Tracks.Count >= Math.Min(metadata.Count, minRequiredOfficialTracks))
            {
                var officialCandidates = ytOfficialAlbum.Tracks
                    .Select(track => new YouTubeSearchCandidate(track, string.Empty, string.Empty, string.Empty, 0))
                    .ToArray();
                var officialMatches = new YouTubeCatalogTrack?[metadata.Count];
                var usedOfficialVideoIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var index = 0; index < metadata.Count; index++)
                {
                    var source = SelectMatchingAlbumTrack(officialCandidates, metadata[index].Artist,
                        metadata[index].Title, metadata[index].DurationSeconds);
                    if (source is not null && usedOfficialVideoIds.Add(source.ExternalId))
                        officialMatches[index] = source;
                }

                if (officialMatches.Count(track => track is not null) >= Math.Min(metadata.Count, minRequiredOfficialTracks))
                {
                    var response = CreateDeezerBackedTracklist(metadata, officialMatches, albumTitle, albumCoverUrl, expectedTracks);
                    _logger?.LogInformation("Perf.AlbumTrackResolution correlation_id={CorrelationId} provider=deezer outcome={Outcome} tracks={TrackCount} expected={ExpectedTracks} reason=official_playlist_matched_with_catalog_metadata",
                        PerformanceCorrelation.CurrentId, response.Status, response.Tracks.Count, response.ExpectedTracks);
                    return response;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fallback to per-track resolution below when official playlist lookup is unavailable or times out.
        }

        if (_rateLimitCircuit.TryGetRemaining(out rateLimitRemaining))
        {
            LogAlbumTracklistResolutionUnavailable(0, metadata.Count, expectedTracks, "rate_limited", rateLimitRemaining);
            return CreateDeezerBackedTracklist(metadata, new YouTubeCatalogTrack?[metadata.Count], albumTitle, albumCoverUrl, expectedTracks);
        }

        var matchedTracks = new YouTubeCatalogTrack?[metadata.Count];
        var albumDiagnostics = AlbumTrackResolutionDiagnostics.Empty;
        var trackResults = new List<(YouTubeCatalogTrack? Track, AlbumTrackResolutionDiagnostics Diagnostics, bool RateLimited)>(metadata.Count);
        var tracksToResolve = metadata.Take(maxTracksToResolve).ToArray();
        for (var batchStart = 0; batchStart < tracksToResolve.Length; batchStart += AlbumTrackResolutionBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            if (_rateLimitCircuit.TryGetRemaining(out rateLimitRemaining))
            {
                var remainingTracks = tracksToResolve.Length - batchStart;
                LogAlbumTracklistResolutionUnavailable(batchStart, remainingTracks, expectedTracks, "rate_limited", rateLimitRemaining);
                for (var index = batchStart; index < tracksToResolve.Length; index++)
                    trackResults.Add((null, AlbumTrackResolutionDiagnostics.Empty, true));
                break;
            }

            var batch = tracksToResolve.Skip(batchStart).Take(AlbumTrackResolutionBatchSize).ToArray();
            var batchResults = await ResolveInBatchesAsync(batch, AlbumTrackResolutionBatchSize, async item =>
            {
                if (_rateLimitCircuit.TryGetRemaining(out _))
                    return (Track: (YouTubeCatalogTrack?)null, Diagnostics: AlbumTrackResolutionDiagnostics.Empty, RateLimited: true);
                try
                {
                    var resolution = await ResolveAlbumTrackCandidatesAsync(item.Artist, item.Title, item.DurationSeconds,
                        (query, limit, token) => SearchDetailedResultAsync(query, baseUrl, limit, officialOnly: true, token,
                            expectedArtist: item.Artist, operation: "youtube_track_search"), ct);
                    return (Track: resolution.Track, resolution.Diagnostics,
                        RateLimited: _rateLimitCircuit.TryGetRemaining(out _));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch
                {
                    return (Track: (YouTubeCatalogTrack?)null, Diagnostics: AlbumTrackResolutionDiagnostics.Empty,
                        RateLimited: _rateLimitCircuit.TryGetRemaining(out _));
                }
            }, ct);
            trackResults.AddRange(batchResults);
            if (batchResults.Any(result => result.RateLimited))
            {
                var firstRateLimited = 0;
                while (firstRateLimited < batchResults.Count && !batchResults[firstRateLimited].RateLimited)
                    firstRateLimited++;
                var firstUnresolvedIndex = batchStart + firstRateLimited;
                LogAlbumTracklistResolutionUnavailable(firstUnresolvedIndex, tracksToResolve.Length - firstUnresolvedIndex,
                    expectedTracks, "rate_limited", _rateLimitCircuit.TryGetRemaining(out var remaining) ? remaining : TimeSpan.Zero);
                for (var index = batchStart + batchResults.Count; index < tracksToResolve.Length; index++)
                    trackResults.Add((null, AlbumTrackResolutionDiagnostics.Empty, true));
                break;
            }
        }

        for (var index = 0; index < trackResults.Count; index++)
        {
            var item = trackResults[index];
            albumDiagnostics += item.Diagnostics;
            var track = item.Track;
            if (track is not null && !matchedTracks.Any(existing => existing?.ExternalId.Equals(track.ExternalId, StringComparison.OrdinalIgnoreCase) == true))
                matchedTracks[index] = track;
            if (item.RateLimited) continue;
            _logger?.LogInformation("Perf.AlbumTrackCandidateResolution correlation_id={CorrelationId} provider=deezer track_index={TrackIndex} outcome={Outcome} queries={Queries} raw_results={RawResults} filtered_candidates={FilteredCandidates} evaluated_candidates={EvaluatedCandidates} rejected_title={TitleRejections} rejected_artist={ArtistRejections} rejected_duration={DurationRejections} rejected_variant={VariantRejections} searches_without_results={NoResultSearches} search_exceptions={SearchExceptions} deduplicated={Deduplicated}",
                PerformanceCorrelation.CurrentId, index + 1, track is not null ? "matched" : item.RateLimited ? "unresolved_rate_limited" : "unmatched",
                item.Diagnostics.QueriesAttempted, item.Diagnostics.RawResults, item.Diagnostics.CandidatesAfterFilters,
                item.Diagnostics.CandidatesEvaluated, item.Diagnostics.TitleRejections, item.Diagnostics.ArtistRejections,
                item.Diagnostics.DurationRejections, item.Diagnostics.VariantRejections, item.Diagnostics.SearchesWithoutResults,
                item.Diagnostics.SearchExceptions, item.Diagnostics.DeduplicatedCandidates);
        }

        var responseResult = CreateDeezerBackedTracklist(metadata, matchedTracks, albumTitle, albumCoverUrl, expectedTracks);

        _logger?.LogInformation("Perf.AlbumTrackResolution correlation_id={CorrelationId} provider=deezer outcome={Outcome} tracks={TrackCount} expected={ExpectedTracks} queries={Queries} raw_results={RawResults} filtered_candidates={FilteredCandidates} evaluated_candidates={EvaluatedCandidates} rejected_title={TitleRejections} rejected_artist={ArtistRejections} rejected_duration={DurationRejections} rejected_variant={VariantRejections} searches_without_results={NoResultSearches} search_exceptions={SearchExceptions} deduplicated={Deduplicated} rate_limited_tracks={RateLimitedTracks}",
            PerformanceCorrelation.CurrentId, responseResult.Status,
            responseResult.Tracks.Count, expectedTracks, albumDiagnostics.QueriesAttempted, albumDiagnostics.RawResults, albumDiagnostics.CandidatesAfterFilters,
            albumDiagnostics.CandidatesEvaluated, albumDiagnostics.TitleRejections, albumDiagnostics.ArtistRejections,
            albumDiagnostics.DurationRejections, albumDiagnostics.VariantRejections, albumDiagnostics.SearchesWithoutResults,
            albumDiagnostics.SearchExceptions, albumDiagnostics.DeduplicatedCandidates, trackResults.Count(result => result.RateLimited));

        return responseResult;
    }

    private static AlbumTracklistResponse CreateDeezerBackedTracklist(
        IReadOnlyList<DeezerAlbumTrack> metadata,
        IReadOnlyList<YouTubeCatalogTrack?> matchedTracks,
        string albumTitle,
        string? albumArtworkUrl,
        int expectedTracks)
    {
        var tracks = new List<YouTubeCatalogTrack>(metadata.Count);
        for (var index = 0; index < metadata.Count; index++)
        {
            var source = index < matchedTracks.Count ? matchedTracks[index] : null;
            if (source is not null)
            {
                tracks.Add(source with
                {
                    Album = albumTitle,
                    ArtworkUrl = !string.IsNullOrWhiteSpace(albumArtworkUrl) ? albumArtworkUrl : source.ArtworkUrl,
                    TrackNumber = metadata[index].TrackNumber
                });
                continue;
            }

            var item = metadata[index];
            tracks.Add(new YouTubeCatalogTrack(
                "deezer",
                item.ExternalId,
                item.Title,
                item.Artist,
                albumTitle,
                item.DurationSeconds,
                albumArtworkUrl ?? string.Empty,
                string.Empty,
                item.TrackNumber));
        }

        var complete = tracks.Count >= expectedTracks
            && tracks.All(track => string.Equals(track.Provider, "youtube", StringComparison.OrdinalIgnoreCase));
        return new AlbumTracklistResponse(complete ? "loaded" : "partial", expectedTracks, tracks);
    }

    private void LogAlbumTracklistResolutionUnavailable(int firstTrackIndex, int trackCount, int expectedTracks, string reason, TimeSpan retryAfter)
    {
        for (var index = 0; index < trackCount; index++)
        {
            _logger?.LogInformation("Perf.AlbumTrackCandidateResolution correlation_id={CorrelationId} provider=deezer track_index={TrackIndex} outcome=unresolved_rate_limited queries=0 raw_results=0 filtered_candidates=0 evaluated_candidates=0 rejected_title=0 rejected_artist=0 rejected_duration=0 rejected_variant=0 searches_without_results=0 search_exceptions=0 deduplicated=0",
                PerformanceCorrelation.CurrentId, firstTrackIndex + index + 1);
        }
        _logger?.LogInformation("Perf.AlbumTrackResolution correlation_id={CorrelationId} provider=deezer outcome=partial reason={Reason} tracks={TrackCount} expected={ExpectedTracks} queries=0 raw_results=0 filtered_candidates=0 evaluated_candidates=0 searches_without_results=0 search_exceptions=0 rate_limited_tracks={RateLimitedTracks} retry_after_seconds={RetryAfterSeconds:F0}",
            PerformanceCorrelation.CurrentId, reason, trackCount, expectedTracks, trackCount, retryAfter.TotalSeconds);
    }

    internal static async Task<IReadOnlyList<TOutput>> ResolveInBatchesAsync<TInput, TOutput>(
        IReadOnlyList<TInput> inputs,
        int batchSize,
        Func<TInput, Task<TOutput>> resolve,
        CancellationToken ct)
    {
        var output = new List<TOutput>(inputs.Count);
        foreach (var batch in inputs.Chunk(batchSize))
        {
            ct.ThrowIfCancellationRequested();
            output.AddRange(await Task.WhenAll(batch.Select(resolve)));
        }
        return output;
    }
    internal static string BuildArtistProfileCacheKey(string cleanName) =>
        $"yt:artist-profile:v37:{NormalizeCacheKey(cleanName)}";

    internal static ArtistProfileResponse RebindArtistProfileStreamUrls(
        ArtistProfileResponse profile,
        string baseUrl,
        IReadOnlyList<YouTubeCatalogTrack>? libraryTracks = null)
    {
        static IReadOnlyList<YouTubeCatalogTrack> RebindTracks(IReadOnlyList<YouTubeCatalogTrack> tracks, string origin) =>
            tracks.Count == 0
                ? tracks
                : tracks.Select(track => track with
                {
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                        origin, track.Provider, track.ExternalId)
                }).ToList();

        var albums = profile.Albums.Count == 0
            ? profile.Albums
            : profile.Albums.Select(album => album.Tracks.Count == 0
                ? album
                : album with { Tracks = RebindTracks(album.Tracks, baseUrl) }).ToList();

        return profile with
        {
            TopTracks = RebindTracks(profile.TopTracks, baseUrl),
            Singles = RebindTracks(profile.Singles, baseUrl),
            Albums = albums,
            LibraryTracks = libraryTracks ?? profile.LibraryTracks
        };
    }

    public async Task<ArtistProfileResponse> GetArtistProfileAsync(
        string artistName,
        IReadOnlyList<YouTubeCatalogTrack> libraryTracks,
        string baseUrl,
        CancellationToken ct = default,
        IReadOnlyList<YouTubeCatalogTrack>? seedTracks = null)
    {
        var profileTimer = Stopwatch.StartNew();
        var cleanName = CleanArtist(artistName).Trim();
        var cacheKey = BuildArtistProfileCacheKey(cleanName);

        if (TryGetCacheItem<ArtistProfileResponse>(cacheKey, out var cached) && cached is not null)
        {
            _logger?.LogInformation("Perf.ArtistProfile correlation_id={CorrelationId} outcome=cache_hit artist={Artist} tracks={TrackCount} singles={SingleCount} albums={AlbumCount}",
                PerformanceCorrelation.CurrentId, cleanName, cached.TopTracks.Count, cached.Singles.Count, cached.Albums.Count);
            return RebindArtistProfileStreamUrls(cached, baseUrl, libraryTracks);
        }

        var baseProfile = await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<ArtistProfileResponse>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            var trustedSeeds = (seedTracks ?? [])
                .Where(track => !string.IsNullOrWhiteSpace(track.ExternalId)
                    && IsSameArtist(track.Artist, cleanName)
                    && string.Equals(track.Provider, "youtube", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(track.Title)
                    && System.Text.RegularExpressions.Regex.IsMatch(track.ExternalId, "^[A-Za-z0-9_-]{11}$"))
                .DistinctBy(track => track.ExternalId, StringComparer.OrdinalIgnoreCase)
                .Take(24)
                .ToList();
            Task<IReadOnlyList<YouTubeCatalogTrack>> artistSearchTask = trustedSeeds.Count >= 18
                ? Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>(trustedSeeds)
                : RunArtistProfileStageAsync(
                    cleanName,
                    "track_search",
                    token => SearchAsync(cleanName, string.Empty, limit: 35, officialOnly: true, token),
                    (IReadOnlyList<YouTubeCatalogTrack>)[],
                    TimeSpan.FromSeconds(15),
                    sharedCt,
                    failOnError: true);
            // The profile response must not wait for album track resolution. The client
            // loads albums independently through /artist/{name}/albums.
            var discographyTask = RunArtistProfileStageAsync(
                cleanName, "album_metadata", token => FetchOfficialDiscographyFromDeezerAsync(cleanName, token),
                (IReadOnlyList<DeezerAlbumInfo>)[], TimeSpan.FromSeconds(6), sharedCt);
            var mediaTask = RunArtistProfileStageAsync(
                cleanName, "artist_media", token => ResolveArtistMediaAsync(cleanName, token),
                new ArtistVisualMedia(null, null), TimeSpan.FromSeconds(6), sharedCt);
            var popularityTask = RunArtistProfileStageAsync(
                cleanName, "popularity", token => ResolveDeezerTopTracksPopularityAsync(cleanName, token),
                new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase), TimeSpan.FromSeconds(6), sharedCt);

            await Task.WhenAll(artistSearchTask, discographyTask, mediaTask, popularityTask);

            var generalQueryTracks = await artistSearchTask;
            var albumMetadata = await discographyTask;
            IReadOnlyList<RecommendedAlbumResponse> albums = [];
            var media = await mediaTask;
            var popularityMap = await popularityTask;

            var trackBuildTimer = Stopwatch.StartNew();
            var mergedOwnTracks = MergeAndDeduplicateTracks(
                generalQueryTracks.Where(t => IsSameArtist(t.Artist, cleanName)));

            var orderedTopTracks = OrderByProviderPopularity(mergedOwnTracks, popularityMap)
                .Take(10)
                .ToList();

            var albumTitles = albumMetadata
                .Select(a => NormalizeForComparison(a.Title))
                .Where(title => !string.IsNullOrWhiteSpace(title))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var albumTrackKeys = mergedOwnTracks
                .Where(track => !string.IsNullOrWhiteSpace(track.Album)
                    && albumTitles.Contains(NormalizeForComparison(track.Album)))
                .Select(track => BuildCanonicalTrackKey(track.Artist, track.Title))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var topTrackKeys = orderedTopTracks
                .Select(track => BuildCanonicalTrackKey(track.Artist, track.Title))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var singles = OrderByProviderPopularity(
                    mergedOwnTracks.Where(t =>
                    {
                        var key = BuildCanonicalTrackKey(t.Artist, t.Title);
                        return !albumTrackKeys.Contains(key) && !topTrackKeys.Contains(key);
                    }),
                    popularityMap)
                .Take(8)
                .ToList();
            trackBuildTimer.Stop();
            _logger?.LogInformation(
                "Perf.ArtistProfileTracks correlation_id={CorrelationId} artist={Artist} search_tracks={SearchTrackCount} matched_tracks={MatchedTrackCount} top_tracks={TopTrackCount} singles={SingleCount} album_metadata={AlbumMetadataCount} filter_ms={FilterDurationMs:F1}",
                PerformanceCorrelation.CurrentId, cleanName, generalQueryTracks.Count, mergedOwnTracks.Count,
                orderedTopTracks.Count, singles.Count, albumMetadata.Count, trackBuildTimer.Elapsed.TotalMilliseconds);

            var resolvedRelated = await RunArtistProfileStageAsync(
                cleanName, "related_artists", token => ResolveRelatedArtistsAsync(cleanName, mergedOwnTracks, token),
                (IReadOnlyList<ArtistCardDto>)[], TimeSpan.FromSeconds(6), sharedCt);

            var avatarFallback = orderedTopTracks.FirstOrDefault()?.ArtworkUrl
                ?? albums.FirstOrDefault()?.ArtworkUrl
                ?? string.Empty;

            var heroAvatar = !string.IsNullOrWhiteSpace(media.AvatarUrl) ? media.AvatarUrl : avatarFallback;
            var bannerArt = media.BannerUrl ?? string.Empty;

            var builtProfile = new ArtistProfileResponse(
                cleanName,
                "Artista",
                bannerArt,
                heroAvatar,
                orderedTopTracks,
                albums,
                singles,
                [],
                resolvedRelated
            );

            var storedProfile = RebindArtistProfileStreamUrls(builtProfile, string.Empty, []);
            SetCacheItem(cacheKey, storedProfile, TimeSpan.FromMinutes(orderedTopTracks.Count == 0 ? 2 : 25));
            return storedProfile;
        }, ct);

        profileTimer.Stop();
        _logger?.LogInformation("Perf.ArtistProfile correlation_id={CorrelationId} outcome=completed artist={Artist} tracks={TrackCount} singles={SingleCount} albums={AlbumCount} duration_ms={DurationMs:F1}",
            PerformanceCorrelation.CurrentId, cleanName, baseProfile.TopTracks.Count, baseProfile.Singles.Count,
            baseProfile.Albums.Count, profileTimer.Elapsed.TotalMilliseconds);
        return RebindArtistProfileStreamUrls(baseProfile, baseUrl, libraryTracks);
    }

    private async Task<T> RunArtistProfileStageAsync<T>(
        string artistName,
        string stage,
        Func<CancellationToken, Task<T>> operation,
        T fallback,
        TimeSpan timeout,
        CancellationToken requestToken,
        bool failOnError = false)
    {
        using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        stageCts.CancelAfter(timeout);
        var timer = Stopwatch.StartNew();
        try
        {
            var result = await operation(stageCts.Token).WaitAsync(stageCts.Token);
            timer.Stop();
            _logger?.LogInformation(
                "Perf.ArtistProfileStage correlation_id={CorrelationId} artist={Artist} stage={Stage} outcome=completed duration_ms={DurationMs:F1}",
                PerformanceCorrelation.CurrentId, artistName, stage, timer.Elapsed.TotalMilliseconds);
            return result;
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
        {
            timer.Stop();
            _logger?.LogInformation(
                "Perf.ArtistProfileStage correlation_id={CorrelationId} artist={Artist} stage={Stage} outcome=request_cancelled duration_ms={DurationMs:F1}",
                PerformanceCorrelation.CurrentId, artistName, stage, timer.Elapsed.TotalMilliseconds);
            throw;
        }
        catch (OperationCanceledException ex)
        {
            timer.Stop();
            _logger?.LogWarning(
                "Perf.ArtistProfileStage correlation_id={CorrelationId} artist={Artist} stage={Stage} outcome=timeout duration_ms={DurationMs:F1} error={ErrorType}",
                PerformanceCorrelation.CurrentId, artistName, stage, timer.Elapsed.TotalMilliseconds, ex.GetType().Name);
            if (failOnError) throw new TimeoutException($"Artist profile stage '{stage}' timed out.", ex);
            return fallback;
        }
        catch (Exception ex)
        {
            timer.Stop();
            _logger?.LogWarning(
                "Perf.ArtistProfileStage correlation_id={CorrelationId} artist={Artist} stage={Stage} outcome=failed duration_ms={DurationMs:F1} error={ErrorType}",
                PerformanceCorrelation.CurrentId, artistName, stage, timer.Elapsed.TotalMilliseconds, ex.GetType().Name);
            if (failOnError) throw;
            return fallback;
        }
    }

    private async Task<Dictionary<string, long>> ResolveDeezerTopTracksPopularityAsync(
        string artistName,
        CancellationToken ct)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var cacheKey = $"dz:artist-top:v1:{NormalizeCacheKey(artistName)}";

        if (TryGetCacheItem<Dictionary<string, long>>(cacheKey, out var cached) && cached is not null)
            return cached;

        return await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<Dictionary<string, long>>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            await WaitForGateAsync(MediaLookupSemaphore, "media_lookup", sharedCt);
            try
            {
                if (TryGetCacheItem<Dictionary<string, long>>(cacheKey, out var innerCached) && innerCached is not null)
                    return innerCached;

                using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                lookupCts.CancelAfter(TimeSpan.FromSeconds(4));
                var token = lookupCts.Token;

                var client = CreateClient("Deezer");
                var searchJson = await client.GetStringAsync(
                    $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(artistName)}&limit=5",
                    token);

                var normTarget = NormalizeForComparison(artistName);
                string? bestArtistId = null;

                foreach (Match m in DeezerArtistCandidateRegex().Matches(searchJson))
                {
                    var id = m.Groups[1].Value;
                    var candidateName = NormalizeForComparison(WebUtility.HtmlDecode(m.Groups[2].Value));
                    if (candidateName.Equals(normTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        bestArtistId = id;
                        break;
                    }
                    bestArtistId ??= id;
                }

                if (string.IsNullOrWhiteSpace(bestArtistId))
                    return result;

                var topJson = await client.GetStringAsync(
                    $"https://api.deezer.com/artist/{bestArtistId}/top?limit=25",
                    token);

                var position = 0;
                foreach (Match tm in DeezerTopTrackRegex().Matches(topJson))
                {
                    position++;
                    var trackTitle = WebUtility.HtmlDecode(tm.Groups[1].Value);
                    var rankValue = long.TryParse(tm.Groups[2].Value, out var parsedRank)
                        ? parsedRank
                        : Math.Max(1, 1000 - position);

                    var normTitle = NormalizeForComparison(
                        FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(trackTitle)), string.Empty));

                    if (!string.IsNullOrWhiteSpace(normTitle))
                    {
                        var effectiveScore = (rankValue * 1000L) + Math.Max(0, 500 - position);
                        if (!result.TryGetValue(normTitle, out var existing) || effectiveScore > existing)
                            result[normTitle] = effectiveScore;
                    }
                }

                if (result.Count > 0)
                    SetCacheItem(cacheKey, result, TimeSpan.FromHours(6));

                return result;
            }
            catch (OperationCanceledException) when (sharedCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Perf.ArtistPopularity outcome=failed error={ErrorType}", ex.GetType().Name);
                return result;
            }
            finally
            {
                MediaLookupSemaphore.Release();
            }
        }, ct);
    }

    private static List<YouTubeCatalogTrack> OrderByProviderPopularity(
        IEnumerable<YouTubeCatalogTrack> tracks,
        IReadOnlyDictionary<string, long> popularityMap)
    {
        var list = tracks.ToList();
        var indexLookup = list
            .Select((t, idx) => new { t.ExternalId, idx })
            .ToDictionary(x => x.ExternalId, x => x.idx, StringComparer.OrdinalIgnoreCase);

        return list
            .OrderByDescending(t =>
            {
                var normTitle = NormalizeForComparison(
                    FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(t.Title)), string.Empty));
                return popularityMap.TryGetValue(normTitle, out var score) ? score : -1L;
            })
            .ThenBy(t => indexLookup.TryGetValue(t.ExternalId, out var idx) ? idx : int.MaxValue)
            .ToList();
    }

    private static List<YouTubeCatalogTrack> MergeAndDeduplicateTracks(IEnumerable<YouTubeCatalogTrack> tracks)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<YouTubeCatalogTrack>();

        foreach (var track in tracks)
        {
            if (string.IsNullOrWhiteSpace(track.ExternalId) || string.IsNullOrWhiteSpace(track.Title))
                continue;

            var key = BuildCanonicalTrackKey(track.Artist, track.Title);
            if (seen.Add(key))
                unique.Add(track);
        }

        return unique;
    }

    private string? BuildFallbackStreamUrl(string videoId)
    {
        var template = _configuration?["Stream:FallbackUrlTemplate"];
        if (string.IsNullOrWhiteSpace(template))
            return null;

        var candidate = template.Replace("{videoId}", Uri.EscapeDataString(videoId), StringComparison.OrdinalIgnoreCase);
        return Uri.IsWellFormedUriString(candidate, UriKind.Absolute) ? candidate : null;
    }

    // Fallback quando o YoutubeExplode não resolve a URL (ex.: bloqueio 403 em
    // datacenter). Retorna null de forma segura quando o binário yt-dlp não
    // existe no ambiente (ex.: desenvolvimento local no Windows).
    internal async Task<string?> TryExtractStreamUrlViaYtDlpAsync(string videoId, CancellationToken ct)
    {
        var attempts = ResolvePlayerClientAttempts(_configuration?["YtDlp:PlayerClient"]);
        var totalTimeout = TimeSpan.FromSeconds(20);
        var stopwatch = Stopwatch.StartNew();
        var lastStderr = string.Empty;

        for (var i = 0; i < attempts.Count; i++)
        {
            var remaining = totalTimeout - stopwatch.Elapsed;
            if (remaining < TimeSpan.FromSeconds(5))
            {
                Console.Error.WriteLine($"[YtDlpStreamTimeout:{videoId}]");
                return null;
            }

            var psi = new ProcessStartInfo
            {
                FileName = ResolveYtDlpBinaryPath(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--retries");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("--extractor-retries");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("bestaudio[ext=m4a]/bestaudio[ext=webm]/bestaudio");
            psi.ArgumentList.Add("-g");
            AddPlayerClientArg(psi, attempts[i]);
            psi.ArgumentList.Add($"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}");

            YtDlpRunResult run;
            try
            {
                run = await _rateLimitCircuit.StartOrThrow("yt-dlp-stream", () => RunYtDlpProcessAsync(psi, remaining, ct));
            }
            catch (YouTubeRateLimitCircuitOpenException ex)
            {
                throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited before stream resolution.", ex, ex.RetryAfter);
            }
            if (IsRateLimitFailure(run.Stderr))
            {
                RecordRateLimitWithoutHeader();
                throw CreateTemporaryUnavailable("YouTube rate limit was reported by yt-dlp.");
            }
            if (run.Cancelled)
            {
                Console.Error.WriteLine($"[YtDlpStreamCancelled:{videoId}]");
                return null;
            }
            if (run.Unavailable)
            {
                Console.Error.WriteLine($"[YtDlpUnavailable:{videoId}] {run.ErrorMessage}");
                return null;
            }
            if (run.TimedOut)
            {
                Console.Error.WriteLine($"[YtDlpStreamTimeout:{videoId}]");
                return null;
            }
            if (run.ErrorMessage is not null)
            {
                Console.Error.WriteLine($"[YtDlpStreamError:{videoId}] {run.ErrorMessage}");
                return null;
            }

            if (run.ExitCode == 0 && !string.IsNullOrWhiteSpace(run.Stdout))
            {
                var firstUrl = run.Stdout
                    .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault(u =>
                        Uri.TryCreate(u, UriKind.Absolute, out var uri)
                        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));

                if (!string.IsNullOrWhiteSpace(firstUrl))
                    return firstUrl;
            }

            lastStderr = run.Stderr;
            var isLastAttempt = i == attempts.Count - 1;
            if (!isLastAttempt && IsPlayerResponseFailure(run.Stderr))
            {
                Console.Error.WriteLine($"[YtDlpPlayerClientRetry:{videoId}] client={attempts[i] ?? "default"} next={attempts[i + 1] ?? "default"}");
                continue;
            }

            break;
        }

        if (!string.IsNullOrWhiteSpace(lastStderr))
        {
            Console.Error.WriteLine($"[YtDlpStreamError:{videoId}] {lastStderr}");
        }

        return null;
    }

    private static readonly Regex PlayerClientPattern = new("^[A-Za-z0-9_,-]+$", RegexOptions.Compiled);

    private static void KillProcessQuietly(Process? proc)
    {
        try
        {
            if (proc is { HasExited: false })
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Processo já encerrado ou sem permissão: nada a fazer.
        }
    }

    // Aceita apenas clientes conhecidos (letras, dígitos, '_' ',' '-'), sem
    // espaços ou caracteres de shell. Valor inválido é ignorado (retorna null).
    internal static string? SanitizePlayerClient(string? raw)
    {
        var trimmed = raw?.Trim();
        return !string.IsNullOrWhiteSpace(trimmed) && PlayerClientPattern.IsMatch(trimmed)
            ? trimmed
            : null;
    }

    // Sequência de tentativas de player_client para o yt-dlp. Sem configuração,
    // a primeira tentativa é o comportamento padrão atual do yt-dlp (null = sem
    // --extractor-args); clientes alternativos só entram quando a tentativa
    // anterior falha com erro de player response (ver IsPlayerResponseFailure).
    // Com configuração explícita ("android,web"), ela lidera a sequência e os
    // fallbacks android/ios são acrescentados sem duplicar.
    internal static IReadOnlyList<string?> ResolvePlayerClientAttempts(string? configured)
    {
        var attempts = new List<string?>();
        var tokens = (configured ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => SanitizePlayerClient(token))
            .Where(token => token is not null)
            .Select(token => token!);

        foreach (var token in tokens)
        {
            if (!attempts.Contains(token))
                attempts.Add(token);
        }

        if (attempts.Count == 0)
            attempts.Add(null);

        foreach (var fallback in new string?[] { "android", "ios" })
        {
            if (!attempts.Contains(fallback))
                attempts.Add(fallback);
        }

        return attempts;
    }

    // Erros de extração em que trocar o player_client pode ajudar: o YouTube
    // não devolveu player response utilizável ou exigiu login (bot-check),
    // comum em IPs de datacenter com o cliente web padrão.
    internal static bool IsPlayerResponseFailure(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return false;

        return stderr.Contains("Failed to extract any player response", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddPlayerClientArg(ProcessStartInfo psi, string? playerClient)
    {
        if (string.IsNullOrWhiteSpace(playerClient))
            return;

        psi.ArgumentList.Add("--extractor-args");
        psi.ArgumentList.Add($"youtube:player_client={playerClient}");
    }

    private sealed record YtDlpRunResult(
        int? ExitCode,
        string Stdout,
        string Stderr,
        bool TimedOut,
        bool Cancelled,
        bool Unavailable,
        string? ErrorMessage);

    // Executa o yt-dlp drenando stdout/stderr concorrentemente (sem deadlock de
    // pipe), com timeout próprio e kill da árvore em timeout/cancelamento.
    private static async Task<YtDlpRunResult> RunYtDlpProcessAsync(
        ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct)
    {
        Process? proc = null;
        try
        {
            using var procCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            procCts.CancelAfter(timeout);

            proc = Process.Start(psi);
            if (proc is null)
                return new YtDlpRunResult(null, string.Empty, string.Empty, false, false, false, "Process.Start retornou null.");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(procCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(procCts.Token);

            await proc.WaitForExitAsync(procCts.Token);
            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();

            return new YtDlpRunResult(proc.ExitCode, stdout, stderr, false, false, false, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            KillProcessQuietly(proc);
            return new YtDlpRunResult(null, string.Empty, string.Empty, true, false, false, null);
        }
        catch (OperationCanceledException)
        {
            KillProcessQuietly(proc);
            return new YtDlpRunResult(null, string.Empty, string.Empty, false, true, false, null);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return new YtDlpRunResult(null, string.Empty, string.Empty, false, false, true, ex.Message);
        }
        catch (Exception ex)
        {
            KillProcessQuietly(proc);
            return new YtDlpRunResult(null, string.Empty, string.Empty, false, false, false, ex.Message);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    // MP3 válido começa com tag ID3 ou frame sync MPEG (0xFF seguido de 3 bits 1).
    // Qualquer outra coisa (HTML, JSON de erro, página de bloqueio) é rejeitada.
    internal static bool IsMp3Header(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 3 && header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3')
            return true;

        return header.Length >= 2 && header[0] == 0xFF && (header[1] & 0xE0) == 0xE0;
    }

    private static async Task<bool> IsValidMp3FileAsync(string path, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024)
                return false;

            var buffer = new byte[3];
            await using var stream = File.OpenRead(path);
            var read = await stream.ReadAsync(buffer.AsMemory(0, 3), ct);
            return IsMp3Header(buffer.AsSpan(0, read));
        }
        catch
        {
            return false;
        }
    }

    private static string? SanitizeFileStem(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var chars = value.Trim().Where(c =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-').ToArray();
        return chars.Length == 0 ? null : new string(chars);
    }

    private string ResolveYtDlpBinaryPath()
    {
        var configured = _configuration?["YtDlp:BinaryPath"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var fromEnv = Environment.GetEnvironmentVariable("YTDLP_BINARY");
        return !string.IsNullOrWhiteSpace(fromEnv) ? fromEnv : "yt-dlp";
    }

    private string? ResolveYtDlpCookiesFilePath()
    {
        var configured = _configuration?["YtDlp:CookiesFilePath"];
        if (string.IsNullOrWhiteSpace(configured))
            configured = Environment.GetEnvironmentVariable("YTDLP_COOKIES_FILE");

        if (string.IsNullOrWhiteSpace(configured))
            return null;

        // Cookies só são usados se o arquivo existir no ambiente (segredo nunca
        // versionado); caminho configurado mas ausente apenas desabilita o recurso.
        if (!File.Exists(configured))
        {
            Console.Error.WriteLine("[YtDlpCookiesMissing] Arquivo de cookies configurado não encontrado; seguindo sem cookies.");
            return null;
        }

        return configured;
    }

    private int ResolveYtDlpDownloadTimeoutSeconds()
    {
        if (int.TryParse(_configuration?["YtDlp:DownloadTimeoutSeconds"], out var parsed))
            return Math.Clamp(parsed, 10, 600);

        return 90;
    }

    // Extrai o áudio (bestaudio/best) e converte para MP3 192 kbps via FFmpeg
    // (yt-dlp -x), para downloads offline. O arquivo fica em cache em disco por
    // videoId no diretório de trabalho. Retorna null quando o binário não existe
    // ou a conversão falha — o chamador faz fallback para o proxy de stream.
    //
    // Configuração opcional (sem segredos no código):
    //   YtDlp:BinaryPath           (default: env YTDLP_BINARY ou "yt-dlp")
    //   YtDlp:CookiesFilePath      (default: env YTDLP_COOKIES_FILE)
    //   YtDlp:PlayerClient         (ex.: "android,web"; em falha de player
    //                                response a sequência android/ios é tentada)
    //   YtDlp:DownloadTimeoutSeconds (default 90)
    //   YtDlp:WorkDirectory        (default: <temp>/listen-audio)
    public async Task<string?> TryExtractConvertedMp3Async(string videoId, CancellationToken ct)
    {
        var cleanId = SanitizeFileStem(videoId);
        if (string.IsNullOrWhiteSpace(cleanId))
            return null;

        var workDir = _configuration?["YtDlp:WorkDirectory"];
        if (string.IsNullOrWhiteSpace(workDir))
            workDir = Path.Combine(Path.GetTempPath(), "listen-audio");
        Directory.CreateDirectory(workDir);

        var targetPath = Path.Combine(workDir, $"{cleanId}.mp3");
        if (await IsValidMp3FileAsync(targetPath, ct))
            return targetPath;

        return await RunSingleFlightAsync<string?>($"yt:mp3:{cleanId}", async sharedCt =>
        {
            if (await IsValidMp3FileAsync(targetPath, sharedCt))
                return targetPath;

            var cookiesPath = ResolveYtDlpCookiesFilePath();
            var attempts = ResolvePlayerClientAttempts(_configuration?["YtDlp:PlayerClient"]);
            var totalTimeout = TimeSpan.FromSeconds(ResolveYtDlpDownloadTimeoutSeconds());
            var stopwatch = Stopwatch.StartNew();
            string? lastStderr = null;
            int? lastExitCode = null;
            string? lastErrorMessage = null;

            for (var i = 0; i < attempts.Count; i++)
            {
                var remaining = totalTimeout - stopwatch.Elapsed;
                if (remaining < TimeSpan.FromSeconds(5))
                {
                    Console.Error.WriteLine($"[YtDlpMp3Timeout:{cleanId}]");
                    break;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = ResolveYtDlpBinaryPath(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--no-warnings");
                psi.ArgumentList.Add("--no-playlist");
                psi.ArgumentList.Add("--no-progress");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("bestaudio/best");
                psi.ArgumentList.Add("-x");
                psi.ArgumentList.Add("--audio-format");
                psi.ArgumentList.Add("mp3");
                psi.ArgumentList.Add("--audio-quality");
                psi.ArgumentList.Add("192K");
                psi.ArgumentList.Add("--retries");
                // yt-dlp must not retry upstream requests during provider rate limiting.
                psi.ArgumentList.Add("0");
                psi.ArgumentList.Add("--extractor-retries");
                psi.ArgumentList.Add("0");
                psi.ArgumentList.Add("--fragment-retries");
                psi.ArgumentList.Add("0");
                psi.ArgumentList.Add("--socket-timeout");
                psi.ArgumentList.Add("15");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(Path.Combine(workDir, $"{cleanId}.%(ext)s"));

                if (!string.IsNullOrWhiteSpace(cookiesPath))
                {
                    psi.ArgumentList.Add("--cookies");
                    psi.ArgumentList.Add(cookiesPath);
                }

                AddPlayerClientArg(psi, attempts[i]);
                psi.ArgumentList.Add($"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}");

                YtDlpRunResult run;
                try
                {
                    run = await _rateLimitCircuit.StartOrThrow("yt-dlp-mp3", () => RunYtDlpProcessAsync(psi, remaining, sharedCt));
                }
                catch (YouTubeRateLimitCircuitOpenException ex)
                {
                    throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited before MP3 conversion.", ex, ex.RetryAfter);
                }
                if (IsRateLimitFailure(run.Stderr))
                {
                    RecordRateLimitWithoutHeader();
                    throw CreateTemporaryUnavailable("YouTube rate limit was reported by yt-dlp.");
                }
                if (run.Cancelled)
                {
                    Console.Error.WriteLine($"[YtDlpMp3Cancelled:{cleanId}]");
                    break;
                }
                if (run.Unavailable)
                {
                    Console.Error.WriteLine($"[YtDlpUnavailable:{cleanId}] {run.ErrorMessage}");
                    break;
                }
                if (run.TimedOut)
                {
                    Console.Error.WriteLine($"[YtDlpMp3Timeout:{cleanId}]");
                    break;
                }
                if (run.ErrorMessage is not null)
                {
                    lastErrorMessage = run.ErrorMessage;
                    break;
                }

                if (run.ExitCode == 0 && await IsValidMp3FileAsync(targetPath, sharedCt))
                {
                    _logger?.LogInformation("YtDlpMp3Converted video_id={VideoId} bytes={Bytes}", cleanId, new FileInfo(targetPath).Length);
                    return targetPath;
                }

                lastStderr = run.Stderr;
                lastExitCode = run.ExitCode;
                var isLastAttempt = i == attempts.Count - 1;
                if (!isLastAttempt && IsPlayerResponseFailure(run.Stderr))
                {
                    Console.Error.WriteLine($"[YtDlpPlayerClientRetry:{cleanId}] client={attempts[i] ?? "default"} next={attempts[i + 1] ?? "default"}");
                    continue;
                }

                break;
            }

            if (lastErrorMessage is not null)
            {
                Console.Error.WriteLine($"[YtDlpMp3Error:{cleanId}] {lastErrorMessage}");
            }
            else if (lastExitCode is not null || !string.IsNullOrWhiteSpace(lastStderr))
            {
                var stderrExcerpt = lastStderr is { Length: > 2000 } ? lastStderr[..2000] : lastStderr ?? string.Empty;
                Console.Error.WriteLine($"[YtDlpMp3Error:{cleanId}] exit={lastExitCode} {stderrExcerpt}");
            }

            // Não deixar arquivo parcial/inválido no cache em disco.
            try
            {
                if (File.Exists(targetPath) && !await IsValidMp3FileAsync(targetPath, CancellationToken.None))
                    File.Delete(targetPath);
            }
            catch
            {
                // Limpeza best-effort.
            }

            return null;
        }, ct);
    }

    public async Task<string?> GetAudioStreamUrlAsync(string videoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return null;

        var cacheKey = $"yt:stream:v4:{videoId}";
        if (TryGetCacheItem<string>(cacheKey, out var cached) && !string.IsNullOrWhiteSpace(cached))
            return cached;

        return await RunSingleFlightAsync<string?>(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<string>(cacheKey, out var doubleChecked) && !string.IsNullOrWhiteSpace(doubleChecked))
                return doubleChecked;

            string? resolvedUrl = null;

            try
            {
                var manifest = await _youtube.Videos.Streams.GetManifestAsync(videoId, sharedCt);
                var audioStream = manifest
                    .GetAudioOnlyStreams()
                    .OrderByDescending(s => s.Container.Name.Equals("mp4", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenByDescending(s => s.Bitrate)
                    .FirstOrDefault();

                resolvedUrl = audioStream?.Url;
            }
            catch (YoutubeExplode.Exceptions.RequestLimitExceededException ex)
            {
                RecordRateLimitWithoutHeader();
                throw CreateTemporaryUnavailable("YouTube rate limit was exceeded while resolving the audio manifest.", ex);
            }
            catch (YouTubeRateLimitCircuitOpenException ex)
            {
                throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited while resolving the audio manifest.", ex, ex.RetryAfter);
            }
            catch (Exception ex) when (ex.GetBaseException() is YouTubeRateLimitCircuitOpenException)
            {
                var circuitError = (YouTubeRateLimitCircuitOpenException)ex.GetBaseException();
                throw new YouTubeTemporarilyUnavailableException("YouTube is temporarily rate limited while resolving the audio manifest.", ex, circuitError.RetryAfter);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[YouTubeStreamError:{videoId}] {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(resolvedUrl))
            {
                resolvedUrl = await TryExtractStreamUrlViaYtDlpAsync(videoId, sharedCt);
            }

            if (string.IsNullOrWhiteSpace(resolvedUrl))
            {
                resolvedUrl = BuildFallbackStreamUrl(videoId);
            }

            if (!string.IsNullOrWhiteSpace(resolvedUrl))
                SetCacheItem(cacheKey, resolvedUrl, TimeSpan.FromMinutes(20));

            return resolvedUrl;
        }, ct);
    }

    private void RecordRateLimitWithoutHeader()
    {
        if (_rateLimitCircuit.TryGetRemaining(out _))
            return;

        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        _rateLimitCircuit.Record(response);
    }

    private YouTubeTemporarilyUnavailableException CreateTemporaryUnavailable(string message, Exception? inner = null)
    {
        TimeSpan? retryAfter = _rateLimitCircuit.TryGetRemaining(out var remaining) ? remaining : null;
        return new YouTubeTemporarilyUnavailableException(message, inner, retryAfter);
    }

    private static bool IsRateLimitFailure(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return false;

        return error.Contains("HTTP Error 429", StringComparison.OrdinalIgnoreCase)
            || error.Contains("429 Too Many Requests", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Too Many Requests (HTTP 429)", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildCanonicalTrackKey(string artist, string title)
    {
        var cleanArtist = TrackIdentityNormalizer.Normalize(CleanArtist(artist));
        var baseTitle = FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(title)), string.Empty);
        var cleanTitle = TrackIdentityNormalizer.Normalize(baseTitle);
        return $"{cleanArtist}::{cleanTitle}";
    }

    internal static string BuildLegacyCanonicalTrackKey(string artist, string title)
    {
        var cleanArtist = TrackIdentityNormalizer.NormalizeLegacy(CleanArtist(artist));
        var baseTitle = FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(title)), string.Empty);
        var cleanTitle = TrackIdentityNormalizer.NormalizeLegacy(baseTitle);
        return $"{cleanArtist}::{cleanTitle}";
    }

    internal static bool MatchesCanonicalTrackKey(string artist, string title, string expectedCanonicalKey) =>
        string.Equals(BuildCanonicalTrackKey(artist, title), expectedCanonicalKey, StringComparison.Ordinal);

    public static bool IsOfficialOrVariantNoise(string title, string channelTitle, int durationSeconds, string rawQuery) =>
        IsHardNoise(title, channelTitle, durationSeconds, rawQuery)
        || ContainsParallelVersion(title, rawQuery.ToLowerInvariant());

    private async Task<string?> ResolveOfficialAlbumCoverAsync(
        string artist,
        string albumTitle,
        CancellationToken ct = default)
    {
        var cleanArtist = CleanArtist(artist).Trim();
        var cleanAlbum = CleanAlbumTitle(albumTitle, cleanArtist).Trim();
        if (string.IsNullOrWhiteSpace(cleanAlbum))
            return null;

        var cacheKey = $"dz:album-cover:v2:{NormalizeCacheKey(cleanArtist)}:{NormalizeCacheKey(cleanAlbum)}";
        if (TryGetCacheItem<string>(cacheKey, out var cached))
            return cached;

        return await RunSingleFlightAsync<string?>(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<string>(cacheKey, out var doubleChecked))
                return doubleChecked;

            await WaitForGateAsync(MediaLookupSemaphore, "media_lookup", sharedCt);
            try
            {
                if (TryGetCacheItem<string>(cacheKey, out var innerCached))
                    return innerCached;

                using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                lookupCts.CancelAfter(TimeSpan.FromSeconds(3));
                var token = lookupCts.Token;

                var queryTerm = string.IsNullOrWhiteSpace(cleanArtist) || cleanArtist.Equals("Artista", StringComparison.OrdinalIgnoreCase)
                    ? cleanAlbum
                    : $"{cleanArtist} {cleanAlbum}";

                var client = CreateClient("Deezer");
                var json = await client.GetStringAsync(
                    $"https://api.deezer.com/search/album?q={Uri.EscapeDataString(queryTerm)}&limit=3",
                    token);

                string? coverUrl = null;
                var coverMatch = DeezerAlbumCoverRegex().Match(json);
                if (coverMatch.Success)
                {
                    coverUrl = coverMatch.Groups[1].Value.Replace(@"\/", "/");
                }

                if (!string.IsNullOrWhiteSpace(coverUrl))
                    SetCacheItem(cacheKey, coverUrl, TimeSpan.FromHours(12));
                else
                    SetCacheItem<string?>(cacheKey, null, TimeSpan.FromMinutes(15));

                return coverUrl;
            }
            catch
            {
                return null;
            }
            finally
            {
                MediaLookupSemaphore.Release();
            }
        }, ct);
    }

    private async Task<IReadOnlyList<ArtistCardDto>> ResolveRelatedArtistsAsync(
        string artistName,
        IEnumerable<YouTubeCatalogTrack> seedTracks,
        CancellationToken ct = default)
    {
        var results = new List<ArtistCardDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            NormalizeForComparison(artistName)
        };

        try
        {
            using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookupCts.CancelAfter(TimeSpan.FromSeconds(4));
            var token = lookupCts.Token;

            var client = CreateClient("Deezer");
            var searchJson = await client.GetStringAsync(
                $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(artistName)}&limit=3",
                token);

            var idMatch = DeezerArtistIdRegex().Match(searchJson);
            if (idMatch.Success)
            {
                var artistId = idMatch.Groups[1].Value;
                var relatedJson = await client.GetStringAsync(
                    $"https://api.deezer.com/artist/{artistId}/related?limit=8",
                    token);

                foreach (Match item in DeezerRelatedArtistRegex().Matches(relatedJson))
                {
                    var name = WebUtility.HtmlDecode(item.Groups[1].Value).Trim();
                    var pic = item.Groups[2].Value.Replace(@"\/", "/");
                    var norm = NormalizeForComparison(name);

                    if (IsPlausibleArtistName(name) && seen.Add(norm))
                    {
                        results.Add(new ArtistCardDto(
                            $"related-{norm.Replace(' ', '-')}",
                            name,
                            "Artista",
                            pic
                        ));

                        if (results.Count >= 6)
                            return results;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Perf.ArtistRelated outcome=failed error={ErrorType}", ex.GetType().Name);
        }

        var collabCandidates = new List<(string Name, string Norm, string FallbackArt)>();
        foreach (var track in seedTracks)
        {
            var featMatch = FeatExtractRegex().Match(track.Title);
            if (!featMatch.Success)
                continue;

            var collabRaw = featMatch.Groups[1].Value
                .Split([',', '&', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var collab in collabRaw)
            {
                var cleanCollab = CleanArtist(collab).Trim();
                var norm = NormalizeForComparison(cleanCollab);

                if (IsPlausibleArtistName(cleanCollab) && seen.Add(norm))
                {
                    collabCandidates.Add((cleanCollab, norm, track.ArtworkUrl));
                    if (results.Count + collabCandidates.Count >= 6)
                        break;
                }
            }

            if (results.Count + collabCandidates.Count >= 6)
                break;
        }

        if (collabCandidates.Count > 0)
        {
            var enriched = await Task.WhenAll(
                collabCandidates.Select(async c =>
                {
                    var media = await ResolveArtistMediaAsync(c.Name, ct);
                    return new ArtistCardDto(
                        $"related-{c.Norm.Replace(' ', '-')}",
                        c.Name,
                        "Artista",
                        media.AvatarUrl ?? c.FallbackArt
                    );
                }));
            results.AddRange(enriched);
        }

        return results;
    }

    internal static bool IsPlausibleArtistName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        if (trimmed.Length is < 2 or > 48)
            return false;

        if (trimmed.Contains('[') || trimmed.Contains(']')
            || trimmed.Contains('?') || trimmed.Contains('!')
            || trimmed.Contains('|') || trimmed.Contains('/'))
            return false;

        var wordCount = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount > 5)
            return false;

        var lower = trimmed.ToLowerInvariant();
        if (lower.StartsWith("prod.") || (lower.StartsWith("dj ") && wordCount > 3))
            return false;

        return !NonArtistChannelKeywords.Any(k => ContainsWordOrPhrase(lower, k));
    }

    private static bool IsHardNoise(string title, string channelTitle, int durationSeconds, string rawQuery)
    {
        if (durationSeconds <= 45)
            return true;

        var titleLower = title.ToLowerInvariant();
        var authorLower = channelTitle.ToLowerInvariant();
        var queryLower = rawQuery.ToLowerInvariant();

        if (authorLower.StartsWith("prod.") || authorLower.Contains("karaoke"))
            return true;

        foreach (var hard in HardNoiseKeywords)
        {
            if (!queryLower.Contains(hard, StringComparison.OrdinalIgnoreCase)
                && (titleLower.Contains(hard, StringComparison.OrdinalIgnoreCase)
                    || authorLower.Contains(hard, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsParallelVersion(string title, string queryLower = "")
    {
        var lower = title.ToLowerInvariant();
        return ParallelVersionKeywords.Any(k =>
            !queryLower.Contains(k, StringComparison.OrdinalIgnoreCase)
            && ContainsWordOrPhrase(lower, k));
    }

    private static bool ContainsWordOrPhrase(string haystack, string needle)
    {
        if (needle.Contains(' '))
            return haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

        return Regex.IsMatch(haystack, $@"\b{Regex.Escape(needle)}\b", RegexOptions.IgnoreCase);
    }

    private static int ComputeArtistQueryRelevance(string normArtist, string normalizedQuery, string[] queryTokens)
    {
        if (string.IsNullOrWhiteSpace(normArtist) || string.IsNullOrWhiteSpace(normalizedQuery))
            return 0;

        if (normArtist.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase))
            return 100;

        if (normArtist.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase)
            || normalizedQuery.Contains(normArtist, StringComparison.OrdinalIgnoreCase))
            return 75;

        if (queryTokens.Length > 0 && queryTokens.All(tok => tok.Length >= 3 && ContainsWordOrPhrase(normArtist, tok)))
            return 55;

        if (queryTokens.Length > 0 && queryTokens.Any(tok => tok.Length >= 4 && ContainsWordOrPhrase(normArtist, tok)))
            return 30;

        return 0;
    }

    private static bool IsSameArtist(string candidateArtist, string targetArtist)
    {
        var a = NormalizeForComparison(CleanArtist(candidateArtist));
        var b = NormalizeForComparison(CleanArtist(targetArtist));
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;

        return a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    internal static YouTubeCatalogTrack? SelectMatchingAlbumTrack(
        IReadOnlyList<YouTubeSearchCandidate> candidates,
        string targetArtist,
        string targetTitle,
        int targetDurationSeconds)
    {
        return candidates
            .Select(candidate => candidate.Track)
            .Where(track => IsReliableAlbumTrackMatch(track, targetArtist, targetTitle, targetDurationSeconds))
            .OrderByDescending(track => AlbumTitleSimilarity(track.Title, targetTitle))
            .ThenBy(track => Math.Abs(track.DurationSeconds - targetDurationSeconds))
            .FirstOrDefault();
    }

    internal static async Task<AlbumTrackCandidateResolution> ResolveAlbumTrackCandidatesAsync(
        string artist,
        string title,
        int durationSeconds,
        Func<string, int, CancellationToken, Task<DetailedCandidateSearchResult>> search,
        CancellationToken ct)
    {
        var diagnostics = AlbumTrackResolutionDiagnostics.Empty;
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        YouTubeCatalogTrack? match = null;
        var queries = new[] { $"{artist} {title} topic", $"{artist} {title}" };
        for (var queryIndex = 0; queryIndex < Math.Min(AlbumTrackMaximumSearchesPerTrack, queries.Length); queryIndex++)
        {
            ct.ThrowIfCancellationRequested();
            DetailedCandidateSearchResult result;
            try
            {
                diagnostics += new AlbumTrackResolutionDiagnostics(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
                result = await search(queries[queryIndex], AlbumTrackCandidatesPerSearch, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                diagnostics += new AlbumTrackResolutionDiagnostics(0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0);
                if (ex is YouTubeTemporarilyUnavailableException or YouTubeRateLimitCircuitOpenException)
                    break;
                continue;
            }

            diagnostics += new AlbumTrackResolutionDiagnostics(0, result.RawResults, result.CandidatesAfterFilters, 0,
                0, 0, 0, 0, result.Candidates.Count == 0 ? 1 : 0, result.IsPartial ? 1 : 0, result.DeduplicatedCandidates);
            var novel = new List<YouTubeSearchCandidate>();
            foreach (var candidate in result.Candidates)
            {
                var id = candidate.Track.ExternalId;
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                {
                    diagnostics += new AlbumTrackResolutionDiagnostics(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
                    continue;
                }
                novel.Add(candidate);
            }

            foreach (var candidate in novel)
            {
                var rejection = GetAlbumTrackMatchRejections(candidate.Track, artist, title, durationSeconds);
                diagnostics += new AlbumTrackResolutionDiagnostics(0, 0, 0, 1,
                    rejection.HasFlag(AlbumTrackMatchRejection.Title) ? 1 : 0,
                    rejection.HasFlag(AlbumTrackMatchRejection.Artist) ? 1 : 0,
                    rejection.HasFlag(AlbumTrackMatchRejection.Duration) ? 1 : 0,
                    rejection.HasFlag(AlbumTrackMatchRejection.Variant) ? 1 : 0, 0, 0, 0);
                if (rejection == AlbumTrackMatchRejection.None && (match is null
                    || AlbumTitleSimilarity(candidate.Track.Title, title) > AlbumTitleSimilarity(match.Title, title)))
                    match = candidate.Track;
            }
            if (match is not null) break;
            if (result.IsTerminalFailure) break;
        }
        return new AlbumTrackCandidateResolution(match, diagnostics);
    }

    internal static AlbumTrackMatchRejection GetAlbumTrackMatchRejections(
        YouTubeCatalogTrack source, string targetArtist, string targetTitle, int targetDurationSeconds)
    {
        var result = AlbumTrackMatchRejection.None;
        if (string.IsNullOrWhiteSpace(source.ExternalId)) result |= AlbumTrackMatchRejection.MissingVideoId;
        if (string.IsNullOrWhiteSpace(targetTitle) || !TitlesMatchForAlbum(source.Title, targetTitle)) result |= AlbumTrackMatchRejection.Title;
        if (string.IsNullOrWhiteSpace(targetArtist) || !ArtistsMatchForAlbum(source.Artist, targetArtist)) result |= AlbumTrackMatchRejection.Artist;
        if (targetDurationSeconds > 0)
        {
            var tolerance = Math.Max(15, (int)Math.Ceiling(targetDurationSeconds * 0.08));
            if (source.DurationSeconds <= 0 || Math.Abs(source.DurationSeconds - targetDurationSeconds) > tolerance)
                result |= AlbumTrackMatchRejection.Duration;
        }
        if (!VersionsMatchForAlbum(source.Title, targetTitle)) result |= AlbumTrackMatchRejection.Variant;
        return result;
    }

    internal static bool IsReliableAlbumTrackMatch(
        YouTubeCatalogTrack source,
        string targetArtist,
        string targetTitle,
        int targetDurationSeconds)
    {
        return GetAlbumTrackMatchRejections(source, targetArtist, targetTitle, targetDurationSeconds) == AlbumTrackMatchRejection.None;
    }

    private static bool ArtistsMatchForAlbum(string candidateArtist, string targetArtist)
    {
        var candidate = NormalizeForComparison(CleanArtist(candidateArtist));
        var target = NormalizeForComparison(CleanArtist(targetArtist));
        if (candidate.Length == 0 || target.Length == 0) return false;
        if (candidate == target || candidate.Contains(target, StringComparison.Ordinal) || target.Contains(candidate, StringComparison.Ordinal))
            return true;

        // Deezer and YouTube frequently differ on featured artists; compare the billed lead artist.
        var candidateLead = Regex.Split(candidate, @"\s+(?:feat|featuring|with)\s+")[0].Trim();
        var targetLead = Regex.Split(target, @"\s+(?:feat|featuring|with)\s+")[0].Trim();
        return candidateLead.Length > 0 && targetLead.Length > 0
            && (candidateLead == targetLead || candidateLead.Contains(targetLead, StringComparison.Ordinal)
                || targetLead.Contains(candidateLead, StringComparison.Ordinal));
    }

    private static bool TitlesMatchForAlbum(string candidateTitle, string targetTitle)
    {
        var candidate = NormalizeForComparison(FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(candidateTitle)), string.Empty));
        var target = NormalizeForComparison(FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(targetTitle)), string.Empty));
        if (candidate.Length == 0 || target.Length == 0) return false;
        if (candidate == target) return true;
        var a = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var b = target.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (a.Count == 0 || b.Count == 0) return false;
        var overlap = a.Intersect(b).Count();
        var similarity = (double)overlap / Math.Max(a.Count, b.Count);
        return similarity >= 0.8 && overlap >= Math.Min(2, Math.Min(a.Count, b.Count));
    }

    private static double AlbumTitleSimilarity(string candidateTitle, string targetTitle)
    {
        var a = NormalizeForComparison(FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(candidateTitle)), string.Empty)).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var b = NormalizeForComparison(FeatSuffixRegex().Replace(StripVariantSuffixes(CleanTitle(targetTitle)), string.Empty)).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return a.Count == 0 || b.Count == 0 ? 0 : (double)a.Intersect(b).Count() / Math.Max(a.Count, b.Count);
    }

    internal static bool VersionsMatchForAlbum(string candidateTitle, string targetTitle)
    {
        var candidate = NormalizeForComparison(candidateTitle);
        var target = NormalizeForComparison(targetTitle);
        string[][] variants =
        {
            ["live", "ao vivo", "en vivo"],
            ["remaster", "remastered"],
            ["instrumental"],
            ["acoustic", "acústico", "acustico"],
            ["remix"],
            ["demo"],
            ["radio edit", "edit"],
            ["extended"],
            ["cover"],
            ["unplugged"],
            ["session", "sessions"],
            ["slowed"],
            ["sped up", "speed up"],
            ["nightcore"]
        };
        foreach (var variant in variants)
        {
            var inCandidate = variant.Any(marker => ContainsWordOrPhrase(candidate, NormalizeForComparison(marker)));
            var inTarget = variant.Any(marker => ContainsWordOrPhrase(target, NormalizeForComparison(marker)));
            if (inCandidate != inTarget)
                return false;
        }
        return true;
    }

    private static string SanitizeGoogleImageUrl(string? url, int? fallbackSquareSize = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        var trimmed = url.Trim().Replace(@"\u0026", "&");
        if (!Uri.IsWellFormedUriString(trimmed, UriKind.Absolute))
            return string.Empty;

        if (trimmed.Contains("googleusercontent.com", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("ggpht.com", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Contains("-c-k-", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("fcrop64=", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            if (fallbackSquareSize is not null && SimpleSizeSuffixRegex().IsMatch(trimmed))
            {
                return SimpleSizeSuffixRegex().Replace(trimmed, $"=s{fallbackSquareSize}");
            }
        }

        return trimmed;
    }

    private async Task<string?> ResolveFallbackWideBannerAsync(string artistName, CancellationToken ct)
    {
        try
        {
            var client = CreateClient("MediaLookup");
            var json = await client.GetStringAsync(
                $"https://www.theaudiodb.com/api/v1/json/2/search.php?s={Uri.EscapeDataString(artistName)}",
                ct);

            foreach (var regex in new[]
            {
                AudioDbWideThumbRegex(),
                AudioDbBannerRegex(),
                AudioDbFanartRegex()
            })
            {
                var match = regex.Match(json);
                if (match.Success)
                {
                    var candidate = match.Groups[1].Value.Replace(@"\/", "/").Trim();
                    if (!string.IsNullOrWhiteSpace(candidate) && Uri.IsWellFormedUriString(candidate, UriKind.Absolute))
                        return candidate;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private async Task<ArtistVisualMedia> ResolveArtistMediaAsync(
        string artistName,
        CancellationToken ct = default)
    {
        var clean = CleanArtist(artistName).Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return new ArtistVisualMedia(null, null);

        var cacheKey = $"yt:artist-media:v35:{NormalizeCacheKey(clean)}";
        if (TryGetCacheItem<ArtistVisualMedia>(cacheKey, out var cached) && cached is not null)
            return cached;

        return await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (TryGetCacheItem<ArtistVisualMedia>(cacheKey, out var doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            await WaitForGateAsync(MediaLookupSemaphore, "media_lookup", sharedCt);
            try
            {
                if (TryGetCacheItem<ArtistVisualMedia>(cacheKey, out var innerCached) && innerCached is not null)
                    return innerCached;

                var token = sharedCt;

                ChannelSearchResult? bestChannel = null;
                var scannedChannels = 0;

                await foreach (var ch in _youtube.Search.GetChannelsAsync(clean).WithCancellation(token))
                {
                    scannedChannels++;
                    var title = ch.Title ?? string.Empty;
                    if (title.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
                    {
                        if (scannedChannels >= 6) break;
                        continue;
                    }

                    var normalizedTitle = NormalizeForComparison(title);
                    var normalizedArtist = NormalizeForComparison(clean);

                    if (normalizedTitle.Equals(normalizedArtist, StringComparison.OrdinalIgnoreCase))
                    {
                        bestChannel = ch;
                        break;
                    }

                    if (bestChannel is null && normalizedTitle.Contains(normalizedArtist, StringComparison.OrdinalIgnoreCase))
                    {
                        bestChannel = ch;
                    }

                    if (scannedChannels >= 6)
                        break;
                }

                string? avatarUrl = null;
                string? bannerUrl = null;

                if (bestChannel is not null)
                {
                    try
                    {
                        var fullChannel = await _youtube.Channels.GetAsync(bestChannel.Id, token);
                        avatarUrl = fullChannel.Thumbnails
                            .OrderByDescending(t => t.Resolution.Area)
                            .FirstOrDefault()?.Url;
                    }
                    catch
                    {
                        avatarUrl = bestChannel.Thumbnails
                            .OrderByDescending(t => t.Resolution.Area)
                            .FirstOrDefault()?.Url;
                    }

                    try
                    {
                        using var bannerCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                        bannerCts.CancelAfter(TimeSpan.FromSeconds(4));
                        var mediaClient = CreateClient("MediaLookup");
                        var html = await mediaClient.GetStringAsync(
                            $"https://www.youtube.com/channel/{bestChannel.Id.Value}",
                            bannerCts.Token);

                        var bannerMatches = BannerUrlRegex().Matches(html);

                        var wideBanner = bannerMatches
                            .Select(m => m.Value.Replace(@"\u0026", "&"))
                            .Where(u =>
                                (u.Contains("w2560", StringComparison.OrdinalIgnoreCase) ||
                                 u.Contains("w2120", StringComparison.OrdinalIgnoreCase) ||
                                 u.Contains("w1707", StringComparison.OrdinalIgnoreCase) ||
                                 u.Contains("w1060", StringComparison.OrdinalIgnoreCase)))
                            .OrderByDescending(u =>
                                u.Contains("w2560", StringComparison.OrdinalIgnoreCase) ? 4 :
                                u.Contains("w2120", StringComparison.OrdinalIgnoreCase) ? 3 :
                                u.Contains("w1707", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                            .FirstOrDefault();

                        if (!string.IsNullOrWhiteSpace(wideBanner))
                        {
                            bannerUrl = SanitizeGoogleImageUrl(wideBanner);
                        }
                    }
                    catch
                    {
                    }
                }

                if (string.IsNullOrWhiteSpace(bannerUrl))
                {
                    using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(sharedCt);
                    fallbackCts.CancelAfter(TimeSpan.FromSeconds(4));
                    bannerUrl = await ResolveFallbackWideBannerAsync(clean, fallbackCts.Token);
                }

                if (string.IsNullOrWhiteSpace(avatarUrl))
                {
                    try
                    {
                        var deezerClient = CreateClient("Deezer");
                        var deezerJson = await deezerClient.GetStringAsync(
                            $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(clean)}&limit=1",
                            token);

                        var picMatch = DeezerPictureRegex().Match(deezerJson);
                        if (picMatch.Success)
                        {
                            avatarUrl = picMatch.Groups[1].Value.Replace(@"\/", "/");
                        }
                    }
                    catch
                    {
                    }
                }

                avatarUrl = SanitizeGoogleImageUrl(avatarUrl, fallbackSquareSize: 800);
                bannerUrl = SanitizeGoogleImageUrl(bannerUrl);

                var media = new ArtistVisualMedia(
                    string.IsNullOrWhiteSpace(avatarUrl) ? null : avatarUrl,
                    string.IsNullOrWhiteSpace(bannerUrl) ? null : bannerUrl
                );
                var hasBanner = media.BannerUrl is not null;
                SetCacheItem(cacheKey, media, hasBanner ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(20));
                return media;
            }
            catch (OperationCanceledException) when (!sharedCt.IsCancellationRequested)
            {
                _logger?.LogWarning("Perf.ArtistMedia outcome=provider_timeout artist={Artist}", clean);
                var fallback = new ArtistVisualMedia(null, null);
                SetCacheItem(cacheKey, fallback, TimeSpan.FromMinutes(10));
                return fallback;
            }
            finally
            {
                MediaLookupSemaphore.Release();
            }
        }, ct);
    }

    private static int ScorePlaylist(
        PlaylistSearchResult playlist,
        string requiredArtist,
        string cleanQuery,
        OfficialArtistChannels? officialChannels)
    {
        var titleLower = (playlist.Title ?? string.Empty).ToLowerInvariant();
        var rawAuthor = playlist.Author?.ChannelTitle ?? string.Empty;
        var authorLower = rawAuthor.ToLowerInvariant();
        var authorChannelId = playlist.Author?.ChannelId.Value ?? string.Empty;

        if (titleLower.Contains("megamix")
            || titleLower.Contains("compilation")
            || titleLower.Contains("karaoke")
            || titleLower.Contains("reaction")
            || titleLower.Contains("cover"))
        {
            return int.MinValue;
        }

        var score = 0;

        if (!string.IsNullOrWhiteSpace(requiredArtist))
        {
            if (!IsOfficialChannelMatch(authorChannelId, rawAuthor, requiredArtist, officialChannels))
                return int.MinValue;

            score += 120;
        }
        else if (!string.IsNullOrWhiteSpace(cleanQuery))
        {
            var normQuery = NormalizeForComparison(cleanQuery.Replace("album", string.Empty, StringComparison.OrdinalIgnoreCase));
            var queryTokens = normQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var normTitle = NormalizeForComparison(titleLower);
            var normAuthor = NormalizeForComparison(authorLower);

            if (queryTokens.Length > 0 && queryTokens.All(t => normTitle.Contains(t) || normAuthor.Contains(t)))
                score += 70;
            else if (queryTokens.Length > 0 && queryTokens.Any(t => t.Length >= 3 && (normTitle.Contains(t) || normAuthor.Contains(t))))
                score += 40;
            else
                return int.MinValue;
        }

        if (playlist.Id.Value.StartsWith("OLAK5uy_", StringComparison.OrdinalIgnoreCase))
            score += 80;

        if (authorLower.EndsWith(" - topic"))
            score += 55;
        else if (authorLower.Contains("official") || authorLower.Contains("vevo"))
            score += 35;

        if (titleLower.Contains("album") || titleLower.Contains("álbum"))
            score += 20;

        return score;
    }

    private static int ScoreVideo(VideoSearchResult video, string rawQuery, bool officialOnly)
    {
        var seconds = (int)(video.Duration?.TotalSeconds ?? 0);
        if (seconds <= 45)
            return int.MinValue;

        var title = video.Title ?? string.Empty;
        var channelTitle = video.Author?.ChannelTitle ?? string.Empty;

        if (IsHardNoise(title, channelTitle, seconds, rawQuery))
            return int.MinValue;

        var titleLower = title.ToLowerInvariant();
        var authorLower = channelTitle.ToLowerInvariant();
        var queryLower = rawQuery.ToLowerInvariant();

        if (officialOnly && ContainsParallelVersion(titleLower, queryLower))
            return int.MinValue;

        var isTopic = authorLower.EndsWith(" - topic");
        var isVevo = authorLower.Contains("vevo");
        var isOfficialLabel = titleLower.Contains("official audio")
            || titleLower.Contains("áudio oficial")
            || titleLower.Contains("official music video")
            || titleLower.Contains("clipe oficial");

        var hasSquareArt = (video.Thumbnails ?? []).Any(t =>
            t.Resolution.Width > 0 && t.Resolution.Width == t.Resolution.Height);

        var normQuery = NormalizeForComparison(
            queryLower.Replace("\"topic\"", string.Empty).Replace("topic", string.Empty));
        var normTitle = NormalizeForComparison(StripVariantSuffixes(CleanTitle(title)));
        var normAuthor = NormalizeForComparison(CleanArtist(channelTitle));

        var terms = normQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2)
            .ToArray();

        var score = 0;

        if (seconds is >= 90 and <= 420)
            score += 45;
        else
            score += 15;

        if (isTopic) score += 140;
        if (hasSquareArt) score += 55;
        if (isVevo) score += 40;
        if (isOfficialLabel) score += 30;

        if (ContainsParallelVersion(titleLower, queryLower))
            score -= 110;

        if (!string.IsNullOrWhiteSpace(normQuery))
        {
            if (normTitle.Equals(normQuery, StringComparison.OrdinalIgnoreCase)
                || normAuthor.Equals(normQuery, StringComparison.OrdinalIgnoreCase))
                score += 120;
            else if (ContainsWordOrPhrase(normTitle, normQuery) || ContainsWordOrPhrase(normAuthor, normQuery))
                score += 75;

            if (terms.Length > 0)
            {
                var matchedTerms = 0;
                foreach (var term in terms)
                {
                    var inTitle = ContainsWordOrPhrase(normTitle, term);
                    var inAuthor = ContainsWordOrPhrase(normAuthor, term);
                    if (inTitle) score += 30;
                    if (inAuthor) score += 25;
                    if (inTitle || inAuthor) matchedTerms++;
                }

                if (matchedTerms == terms.Length)
                    score += 45;
            }
        }

        return score;
    }

    private static YouTubeCatalogTrack MapSearchVideoToTrack(
        VideoSearchResult video,
        int durationSeconds,
        string album,
        string baseUrl,
        string? expectedArtist = null)
    {
        var rawCleanTitle = CleanTitle(video.Title ?? string.Empty);
        var rawCleanArtist = CleanArtist(video.Author?.ChannelTitle ?? string.Empty);
        var (parsedArtist, parsedTitle) = SplitArtistAndTitle(rawCleanTitle, rawCleanArtist, expectedArtist);
        var thumbnailUrl = PickBestThumbnailUrl(video.Thumbnails, video.Id.Value, preferSquare: true)
            ?? $"https://i.ytimg.com/vi/{video.Id.Value}/sddefault.jpg";

        return new YouTubeCatalogTrack(
            "youtube",
            video.Id.Value,
            parsedTitle,
            parsedArtist,
            album,
            durationSeconds,
            thumbnailUrl,
            CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, "youtube", video.Id.Value)
        );
    }

    private static string? PickBestThumbnailUrl(
        IReadOnlyList<Thumbnail>? thumbnails,
        string? videoOrPlaylistId,
        bool preferSquare)
    {
        var thumbs = thumbnails?.Where(t => !string.IsNullOrWhiteSpace(t.Url)).ToList() ?? [];

        if (preferSquare)
        {
            var squareHighRes = thumbs
                .Where(t => t.Resolution.Width > 0 && t.Resolution.Width == t.Resolution.Height)
                .OrderByDescending(t => t.Resolution.Area)
                .FirstOrDefault();
            if (squareHighRes is not null)
                return squareHighRes.Url;
        }

        var highestArea = thumbs
            .OrderByDescending(t => t.Resolution.Area)
            .FirstOrDefault();
        if (highestArea is not null && highestArea.Resolution.Area > 0)
            return highestArea.Url;

        var maxRes = thumbs.FirstOrDefault(t =>
            (t.Url ?? string.Empty).Contains("maxresdefault.jpg", StringComparison.OrdinalIgnoreCase));
        if (maxRes is not null)
            return maxRes.Url;

        var sdOrHq = thumbs.FirstOrDefault(t =>
            (t.Url ?? string.Empty).Contains("sddefault.jpg", StringComparison.OrdinalIgnoreCase))
            ?? thumbs.FirstOrDefault(t =>
            (t.Url ?? string.Empty).Contains("hqdefault.jpg", StringComparison.OrdinalIgnoreCase));
        if (sdOrHq is not null)
            return sdOrHq.Url;

        return !string.IsNullOrWhiteSpace(videoOrPlaylistId)
            ? $"https://i.ytimg.com/vi/{videoOrPlaylistId}/sddefault.jpg"
            : null;
    }

    private static string PickHigherResArtwork(string? primary, string? secondary)
    {
        if (string.IsNullOrWhiteSpace(primary))
            return secondary ?? string.Empty;
        if (string.IsNullOrWhiteSpace(secondary))
            return primary;

        var primaryRank = ArtworkQualityRank(primary);
        var secondaryRank = ArtworkQualityRank(secondary);
        return secondaryRank > primaryRank ? secondary : primary;
    }

    private static int ArtworkQualityRank(string url)
    {
        if (url.Contains("dzcdn.net", StringComparison.OrdinalIgnoreCase) || url.Contains("1000x1000", StringComparison.OrdinalIgnoreCase) || url.Contains("1200", StringComparison.OrdinalIgnoreCase))
            return 5;
        if (url.Contains("maxresdefault", StringComparison.OrdinalIgnoreCase))
            return 4;
        if (url.Contains("sddefault", StringComparison.OrdinalIgnoreCase) || url.Contains("w1000", StringComparison.OrdinalIgnoreCase))
            return 3;
        if (url.Contains("hqdefault", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 1;
    }

    internal static (string Artist, string Title) SplitArtistAndTitle(
        string title,
        string channelArtist,
        string? expectedArtist = null)
    {
        var artist = CleanArtist(channelArtist);
        var cleanTitle = title;

        var dashSplit = DashSeparatorRegex().Split(cleanTitle);
        if (dashSplit.Length == 2
            && !string.IsNullOrWhiteSpace(dashSplit[0])
            && !string.IsNullOrWhiteSpace(dashSplit[1]))
        {
            var prefixArtist = dashSplit[0].Trim();
            var normalizedPrefix = NormalizeForComparison(CleanArtist(prefixArtist));
            var normalizedChannel = NormalizeForComparison(artist);
            var matchesChannel = !string.IsNullOrWhiteSpace(normalizedChannel)
                && normalizedChannel.Equals(normalizedPrefix, StringComparison.Ordinal);
            var matchesExpectedArtist = !string.IsNullOrWhiteSpace(expectedArtist)
                && normalizedPrefix.Equals(NormalizeForComparison(CleanArtist(expectedArtist)), StringComparison.Ordinal);

            if (matchesChannel || matchesExpectedArtist)
            {
                artist = prefixArtist;
                cleanTitle = dashSplit[1].Trim();
            }
        }

        return (artist, cleanTitle);
    }

    private static string CleanAlbumTitle(string rawPlaylistTitle, string cleanArtist)
    {
        var cleaned = StripVariantSuffixes(CleanTitle(rawPlaylistTitle));
        cleaned = AlbumWordsRegex().Replace(cleaned, string.Empty);
        cleaned = EmptyBracketsRegex().Replace(cleaned, string.Empty);

        if (!string.IsNullOrWhiteSpace(cleanArtist))
        {
            cleaned = Regex.Replace(
                cleaned,
                $@"^\s*{Regex.Escape(cleanArtist)}\s*[-–—:|]?\s*",
                string.Empty,
                RegexOptions.IgnoreCase);
        }

        cleaned = EmptyBracketsRegex().Replace(cleaned, string.Empty);
        return MultiSpaceRegex().Replace(cleaned, " ").Trim(' ', '-', '–', '—', ':', '|');
    }

    private static string CleanTitle(string title)
    {
        var withoutHashtags = HashtagRegex().Replace(title, string.Empty);
        return MultiSpaceRegex().Replace(withoutHashtags, " ").Trim();
    }

    private static string StripVariantSuffixes(string title)
    {
        var cleaned = VariantSuffixRegex().Replace(title, string.Empty);
        cleaned = EmptyBracketsRegex().Replace(cleaned, string.Empty);
        return MultiSpaceRegex().Replace(cleaned, " ").Trim();
    }

    private static string CleanArtist(string channelTitle)
    {
        var cleaned = TopicSuffixRegex().Replace(channelTitle, string.Empty);
        return MultiSpaceRegex().Replace(cleaned, " ").Trim();
    }

    private static string NormalizeForComparison(string text) =>
        ArtistNameNormalizer.NormalizeKey(text);

    [GeneratedRegex(@"\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\]\s*(.*)")]
    private static partial Regex LrcTimestampRegex();

    [GeneratedRegex(@"https://yt3\.(?:googleusercontent|ggpht)\.com/[a-zA-Z0-9_\-]+=(?:w\d+-fcrop64=[^""\\]+|w\d+[^""\\]*)", RegexOptions.IgnoreCase)]
    private static partial Regex BannerUrlRegex();

    [GeneratedRegex(@"=s\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex SimpleSizeSuffixRegex();

    [GeneratedRegex(@"""strArtistWideThumb""\s*:\s*""([^""]+)""")]
    private static partial Regex AudioDbWideThumbRegex();

    [GeneratedRegex(@"""strArtistBanner""\s*:\s*""([^""]+)""")]
    private static partial Regex AudioDbBannerRegex();

    [GeneratedRegex(@"""strArtistFanart""\s*:\s*""([^""]+)""")]
    private static partial Regex AudioDbFanartRegex();

    [GeneratedRegex(@"""id""\s*:\s*(\d+)")]
    private static partial Regex DeezerArtistIdRegex();

    [GeneratedRegex(@"\{[^{}]*?""id""\s*:\s*(\d+)[^{}]*?""name""\s*:\s*""([^""]+)""")]
    private static partial Regex DeezerArtistCandidateRegex();

    [GeneratedRegex(@"\{[^{}]*?""title""\s*:\s*""([^""]+)""[^{}]*?""rank""\s*:\s*(\d+)")]
    private static partial Regex DeezerTopTrackRegex();

    [GeneratedRegex(@"\{[^{}]*?""name""\s*:\s*""([^""]+)""[^{}]*?""picture_xl""\s*:\s*""([^""]+)""")]
    private static partial Regex DeezerRelatedArtistRegex();

    [GeneratedRegex(@"""picture_xl""\s*:\s*""([^""]+)""")]
    private static partial Regex DeezerPictureRegex();

    [GeneratedRegex(@"""cover_xl""\s*:\s*""([^""]+)""")]
    private static partial Regex DeezerAlbumCoverRegex();

    [GeneratedRegex(@"(?:feat\.?|ft\.?|part\.?)\s+([^\)\]\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FeatExtractRegex();

    [GeneratedRegex(@"\s[-–—]\s")]
    private static partial Regex DashSeparatorRegex();

    [GeneratedRegex(@"\b(album|álbum|full\s*album|playlist)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AlbumWordsRegex();

    [GeneratedRegex(@"[\(\[]\s*[^\)\]]*\b(deluxe|edition|edicao|edição|remaster(ed)?|expanded|bonus\s*track(s)?|explicit|clean|collector'?s|anniversary|special|20\d{2}|19\d{2})\b[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex BracketedEditionRegex();

    [GeneratedRegex(@"\b(deluxe|edition|edicao|edição|remaster(ed)?|expanded|bonus\s*track(s)?|explicit|clean|collector'?s|anniversary|special|vol\.?\s*\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AlbumEditionSuffixRegex();

    [GeneratedRegex(@"[\(\[]\s*[\)\]]")]
    private static partial Regex EmptyBracketsRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"#\S+")]
    private static partial Regex HashtagRegex();

    [GeneratedRegex(@"[\(\[]\s*(official\s*(audio|video|music\s*video|lyric\s*video)?|áudio\s*oficial|clipe\s*oficial|hd|4k|hq|full|visualizer|lyric(s)?|letra|remaster(ed)?(\s*\d{4})?|album\s*version)\s*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex VariantSuffixRegex();

    [GeneratedRegex(@"[\(\[]\s*(feat\.?|ft\.?|with|part\.?)\s+[^\)\]]+[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex FeatSuffixRegex();

    [GeneratedRegex(@"\s*-\s*Topic$", RegexOptions.IgnoreCase)]
    private static partial Regex TopicSuffixRegex();

}
