using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Performance;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Infrastructure.ListenBrainz;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Services;

public sealed class RecommendationService(
    ListenDbContext db,
    IYouTubeProvider youtube,
    IMemoryCache cache,
    ILogger<RecommendationService> logger)
{
    private sealed record TrackAffinity(
        string Key,
        YouTubeCatalogTrack Track,
        double Score,
        DateTime LastInteractedUtc,
        bool IsLiked,
        bool MostlySkippedEarly
    );

    private const int SignalAffinityLimit = 250;
    private const int PlaylistAffinityLimit = 120;

    private static readonly ConditionalWeakTable<IMemoryCache, ConcurrentDictionary<string, RecommendationFlightEntry>>
        SharedFlightsByCache = new();

    private ConcurrentDictionary<string, RecommendationFlightEntry> GetFlightRegistry() =>
        SharedFlightsByCache.GetOrCreateValue(cache);

    private sealed class RecommendationFlightEntry(TimeSpan? operationTimeout) : IDisposable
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

        public Lazy<Task<RecommendationsResponse>> TaskLazy = null!;

        public CancellationToken GetToken()
        {
            lock (_gate)
                return _disposed || _cts is null ? new CancellationToken(canceled: true) : _cts.Token;
        }

        public bool TryEnterWaiter()
        {
            lock (_gate)
            {
                if (_cancelRequested || _taskCompleted || _disposed)
                    return false;
                _activeWaiters++;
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

        public void ReleaseWaiter(string key, ConcurrentDictionary<string, RecommendationFlightEntry> registry)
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
                registry.TryRemove(new KeyValuePair<string, RecommendationFlightEntry>(key, this));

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

    internal async Task<RecommendationsResponse> RunSingleFlightAsync(
        string key,
        Func<CancellationToken, Task<RecommendationsResponse>> factory,
        CancellationToken callerToken,
        TimeSpan? operationTimeout = null)
    {
        callerToken.ThrowIfCancellationRequested();
        var registry = GetFlightRegistry();

        RecommendationFlightEntry entry;
        while (true)
        {
            var candidate = new RecommendationFlightEntry(operationTimeout);
            candidate.TaskLazy = new Lazy<Task<RecommendationsResponse>>(async () =>
            {
                try
                {
                    return await factory(candidate.GetToken());
                }
                finally
                {
                    registry.TryRemove(new KeyValuePair<string, RecommendationFlightEntry>(key, candidate));
                    candidate.MarkTaskCompleted();
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication);

            entry = registry.GetOrAdd(key, candidate);
            if (!ReferenceEquals(candidate, entry))
                candidate.Dispose();

            if (!entry.TryEnterWaiter())
            {
                registry.TryRemove(new KeyValuePair<string, RecommendationFlightEntry>(key, entry));
                callerToken.ThrowIfCancellationRequested();
                continue;
            }

            break;
        }

        var sharedTask = entry.TaskLazy.Value;
        try
        {
            return await sharedTask.WaitAsync(callerToken);
        }
        finally
        {
            entry.ReleaseWaiter(key, registry);
        }
    }

    internal static IQueryable<UserTrackSignal> BuildSignalAffinityPoolQuery(
        ListenDbContext db,
        Guid userId,
        bool playableYouTubeOnly)
    {
        IQueryable<UserTrackSignal> query = db.UserTrackSignals
            .AsNoTracking()
            .Where(s => s.UserId == userId);

        if (playableYouTubeOnly)
        {
            query = query.Where(s =>
                s.Provider.Trim().ToLower() == CatalogPlaybackReference.YouTubeProviderName
                && Regex.IsMatch(s.ExternalId.Trim(), CatalogPlaybackReference.YouTubeVideoIdPattern));
        }

        return query
            .OrderByDescending(s => s.LastInteractedAtUtc)
            .ThenByDescending(s => s.Id)
            .Take(SignalAffinityLimit);
    }

    private static string UserVersionCacheKey(Guid userId) => $"recs:ver:{userId}";

    private long GetUserCacheVersion(Guid userId) =>
        cache.TryGetValue(UserVersionCacheKey(userId), out long ver) ? ver : 1L;

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> FilterPlayableTrackRadioCandidatesAsync(
        IEnumerable<YouTubeCatalogTrack> rankedCandidates,
        Func<YouTubeCatalogTrack, CancellationToken, Task<bool>> isPlayableAsync,
        int maxConcurrency = 4,
        CancellationToken ct = default)
    {
        var candidates = rankedCandidates.ToList();
        if (candidates.Count == 0) return Array.Empty<YouTubeCatalogTrack>();

        using var semaphore = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 8));
        var results = new (YouTubeCatalogTrack Track, bool Playable)[candidates.Count];

        var tasks = candidates.Select(async (track, index) =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                if (ct.IsCancellationRequested) return;
                var playable = false;
                try
                {
                    playable = await isPlayableAsync(track, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "TrackRadio: availability check failed for {Artist} - {Title}", track.Artist, track.Title);
                    playable = false;
                }
                results[index] = (track, playable);
            }
            finally
            {
                semaphore.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);

        return results.Where(r => r.Playable).Select(r => r.Track).ToList();
    }

    public void InvalidateUserRecommendations(Guid userId)
    {
        var nextVersion = GetUserCacheVersion(userId) + 1;
        cache.Set(UserVersionCacheKey(userId), nextVersion, TimeSpan.FromHours(6));
    }

    internal static string BuildRecommendationsCacheKey(Guid userId, long version) =>
        $"recs:v11:{userId}:v{version}";

    internal static RecommendationsResponse RebindRecommendationsStreamUrls(
        RecommendationsResponse response,
        string baseUrl)
    {
        var shelves = response.Shelves
            .Select(shelf => shelf with
            {
                Tracks = shelf.Tracks
                    .Select(track => track with
                    {
                        StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                            baseUrl, track.Provider, track.ExternalId)
                    })
                    .ToList()
            })
            .ToList();

        var albums = response.Albums
            .Select(album => album.Tracks.Count == 0
                ? album
                : album with
                {
                    Tracks = album.Tracks
                        .Select(track => track with
                        {
                            StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                                baseUrl, track.Provider, track.ExternalId)
                        })
                        .ToList()
                })
            .ToList();

        return new RecommendationsResponse(shelves, albums)
        {
            Artists = response.Artists
        };
    }

    public async Task<RecommendationsResponse> BuildRecommendationsAsync(
        Guid userId,
        string baseUrl,
        CancellationToken ct = default)
    {
        var requestTimer = Stopwatch.StartNew();
        var version = GetUserCacheVersion(userId);
        var cacheKey = BuildRecommendationsCacheKey(userId, version);
        if (cache.TryGetValue(cacheKey, out RecommendationsResponse? cached) && cached is not null)
        {
            logger.LogInformation("Perf.Cache correlation_id={CorrelationId} outcome=hit category=recommendations albums={AlbumCount}", PerformanceCorrelation.CurrentId, cached.Albums.Count);
            logger.LogInformation("Perf.HomeAlbums correlation_id={CorrelationId} outcome=cache_hit requested={Requested} received={Received} duration_ms={DurationMs:F1}",
                PerformanceCorrelation.CurrentId, 12, cached.Albums.Count, requestTimer.Elapsed.TotalMilliseconds);
            return RebindRecommendationsStreamUrls(cached, baseUrl);
        }
        logger.LogInformation("Perf.Cache correlation_id={CorrelationId} outcome=miss category=recommendations", PerformanceCorrelation.CurrentId);

        var nowUtc = DateTime.UtcNow;

        var signals = await BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: false)
            .ToListAsync(ct);
        if (signals.Count == SignalAffinityLimit)
        {
            var playableSignals = await BuildSignalAffinityPoolQuery(db, userId, playableYouTubeOnly: true)
                .ToListAsync(ct);
            signals = signals
                .Concat(playableSignals)
                .DistinctBy(s => s.Id)
                .ToList();
        }

        var recentSearches = await db.UserSearchLogs
            .AsNoTracking()
            .Where(l => l.UserId == userId)
            .OrderByDescending(l => l.SearchedAtUtc)
            .Take(10)
            .Select(l => l.Query)
            .ToListAsync(ct);

        var playlistTracks = await db.Playlists
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .SelectMany(p => p.Tracks)
            .OrderByDescending(pt => pt.AddedAtUtc)
            .ThenByDescending(pt => pt.Id)
            .Take(PlaylistAffinityLimit)
            .ToListAsync(ct);
        if (playlistTracks.Count == PlaylistAffinityLimit)
        {
            var playablePlaylistTracks = await db.Playlists
                .AsNoTracking()
                .Where(p => p.UserId == userId)
                .SelectMany(p => p.Tracks)
                .Where(pt => pt.Provider.Trim().ToLower() == CatalogPlaybackReference.YouTubeProviderName
                    && Regex.IsMatch(pt.ExternalId.Trim(), CatalogPlaybackReference.YouTubeVideoIdPattern))
                .OrderByDescending(pt => pt.AddedAtUtc)
                .ThenByDescending(pt => pt.Id)
                .Take(PlaylistAffinityLimit)
                .ToListAsync(ct);
            playlistTracks = playlistTracks
                .Concat(playablePlaylistTracks)
                .DistinctBy(pt => pt.Id)
                .ToList();
        }

        var sharedResult = await RunSingleFlightAsync(cacheKey, async sharedCt =>
        {
            if (cache.TryGetValue(cacheKey, out RecommendationsResponse? doubleChecked) && doubleChecked is not null)
                return doubleChecked;

            return await BuildRecommendationsFromInputsAsync(
                userId,
                version,
                cacheKey,
                baseUrl,
                nowUtc,
                signals,
                recentSearches,
                playlistTracks,
                requestTimer,
                sharedCt);
        }, ct);

        return RebindRecommendationsStreamUrls(sharedResult, baseUrl);
    }

    private async Task<RecommendationsResponse> BuildRecommendationsFromInputsAsync(
        Guid userId,
        long version,
        string cacheKey,
        string baseUrl,
        DateTime nowUtc,
        List<UserTrackSignal> signals,
        List<string> recentSearches,
        List<PlaylistTrack> playlistTracks,
        Stopwatch requestTimer,
        CancellationToken ct)
    {
        Task<IReadOnlyList<YouTubeCatalogTrack>> trendingTask;
        try
        {
            trendingTask = youtube.SearchAsync(
                "top hits brasil oficial topic",
                baseUrl,
                limit: 24,
                officialOnly: true,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Perf.Recommendations trending source failed");
            trendingTask = Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>(Array.Empty<YouTubeCatalogTrack>());
        }

        if (signals.Count == 0 && playlistTracks.Count == 0)
        {
            IReadOnlyList<YouTubeCatalogTrack> coldTrendingRaw;
            try
            {
                coldTrendingRaw = await trendingTask;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Perf.Recommendations trending source failed");
                coldTrendingRaw = Array.Empty<YouTubeCatalogTrack>();
            }
            var coldOfficialTrending = SanitizeTracks(coldTrendingRaw);

            var coldSeed = await FetchCandidatePoolAsync(recentSearches, [], baseUrl, ct);
            var coldCombined = MergeAndDeduplicate([.. coldOfficialTrending, .. coldSeed])
                .Where(CatalogPlaybackReference.HasPlayableYouTubeReference)
                .ToList();
            var coldAlbums = await BuildRecommendedAlbumsWithArtistFallbackAsync(
                coldCombined,
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                [],
                baseUrl,
                limit: 12,
                ct);

            var coldTopArtists = coldCombined
                .Select(t => t.Artist.Trim())
                .Where(a => !string.IsNullOrWhiteSpace(a)
                            && !a.Equals("Artista", StringComparison.OrdinalIgnoreCase)
                            && YouTubeProvider.IsPlausibleArtistName(a))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();
            var coldArtists = BuildRecommendedArtists(coldTopArtists, coldCombined, 4);

            var coldPayload = new RecommendationsResponse(
                [
                    new RecommendationShelfResponse(
                        "daily-mix",
                        "Mix Inicial",
                        "Faixas oficiais para começar a moldar o seu gosto.",
                        coldCombined.Take(12).ToList()
                    ),
                    new RecommendationShelfResponse(
                        "discovery-weekly",
                        "Descobertas",
                        "Novas faixas oficiais para explorar.",
                        coldCombined.Skip(6).Take(12).ToList()
                    )
                ],
                coldAlbums
            )
            {
                Artists = coldArtists
            };

            var storedCold = RebindRecommendationsStreamUrls(coldPayload, string.Empty);
            if (GetUserCacheVersion(userId) == version)
                cache.Set(cacheKey, storedCold, TimeSpan.FromMinutes(coldAlbums.Count == 0 ? 0.5 : 10));
            logger.LogInformation("Perf.HomeAlbums correlation_id={CorrelationId} outcome=completed requested={Requested} received={Received} duration_ms={DurationMs:F1}",
                PerformanceCorrelation.CurrentId, 12, coldAlbums.Count, requestTimer.Elapsed.TotalMilliseconds);
            return storedCold;
        }

        var artistScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var albumScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var trackAffinities = new Dictionary<string, TrackAffinity>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in signals)
        {
            var daysOld = Math.Max(0, (nowUtc - s.LastInteractedAtUtc).TotalDays);
            var recencyWeight = 0.35 + (0.95 * Math.Exp(-daysOld / 14.0));

            var listens = Math.Max(s.PlayCount, s.CompletedCount + s.EarlySkipCount);
            var completionRate = listens > 0
                ? Math.Clamp((double)s.CompletedCount / listens, 0.0, 1.0)
                : 0.0;
            var skipRate = listens > 0
                ? Math.Clamp((double)s.EarlySkipCount / listens, 0.0, 1.0)
                : 0.0;

            var signalScore = 0.0;
            signalScore += Math.Min(s.PlayCount, 20) * 1.2;
            signalScore += Math.Min(s.CompletedCount, 20) * 2.4;
            signalScore += (s.TotalListenedSeconds / 60.0) * 1.1;
            signalScore += completionRate * 3.0;
            signalScore += Math.Min(s.PlaylistAddCount, 10) * 2.0;

            if (s.IsLiked)
                signalScore += 6.5;

            signalScore -= Math.Min(s.EarlySkipCount, 15) * 2.2;
            if (!s.IsLiked && skipRate >= 0.65 && s.CompletedCount == 0)
                signalScore -= 4.5;

            var weightedScore = signalScore * recencyWeight;
            var mostlySkipped = !s.IsLiked && skipRate >= 0.65 && s.CompletedCount == 0;

            var track = new YouTubeCatalogTrack(
                s.Provider,
                s.ExternalId,
                s.Title,
                s.Artist,
                s.Album,
                s.DurationSeconds,
                s.ArtworkUrl ?? string.Empty,
                CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, s.Provider, s.ExternalId)
            );

            if (IsNoiseTrack(track))
                continue;

            var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            AddScore(artistScores, track.Artist, weightedScore * 0.75);

            if (!string.IsNullOrWhiteSpace(track.Album)
                && !track.Album.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
            {
                AddScore(albumScores, $"{track.Artist}::{track.Album}", weightedScore * 0.85);
            }

            if (trackAffinities.TryGetValue(key, out var existing))
            {
                trackAffinities[key] = existing with
                {
                    Track = PreferPlayableTrack(existing.Track, track),
                    Score = existing.Score + weightedScore,
                    LastInteractedUtc = s.LastInteractedAtUtc > existing.LastInteractedUtc
                        ? s.LastInteractedAtUtc
                        : existing.LastInteractedUtc,
                    IsLiked = existing.IsLiked || s.IsLiked,
                    MostlySkippedEarly = existing.MostlySkippedEarly && !s.IsLiked && mostlySkipped
                };
            }
            else
            {
                trackAffinities[key] = new TrackAffinity(
                    key,
                    track,
                    weightedScore,
                    s.LastInteractedAtUtc,
                    s.IsLiked,
                    mostlySkipped
                );
            }
        }

        foreach (var pt in playlistTracks)
        {
            var track = new YouTubeCatalogTrack(
                pt.Provider,
                pt.ExternalId,
                pt.Title,
                pt.Artist,
                pt.Album,
                pt.DurationSeconds,
                pt.ArtworkUrl ?? string.Empty,
                CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, pt.Provider, pt.ExternalId)
            );

            if (IsNoiseTrack(track))
                continue;

            AddScore(artistScores, track.Artist, 3.0);
            var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            if (!trackAffinities.TryGetValue(key, out var existingPlaylistAffinity))
            {
                trackAffinities[key] = new TrackAffinity(
                    key,
                    track,
                    3.5,
                    nowUtc,
                    IsLiked: false,
                    MostlySkippedEarly: false
                );
            }
            else
            {
                var preferredTrack = PreferPlayableTrack(existingPlaylistAffinity.Track, track);
                if (!ReferenceEquals(preferredTrack, existingPlaylistAffinity.Track))
                    trackAffinities[key] = existingPlaylistAffinity with { Track = preferredTrack };
            }
        }

        var topArtists = artistScores
            .OrderByDescending(kv => kv.Value)
            .Take(8)
            .Select(kv => kv.Key)
            .ToList();

        // Dispara o pool de candidatos em paralelo com trendingTask (já iniciada).
        var candidatePoolTask = FetchCandidatePoolAsync(recentSearches, topArtists, baseUrl, ct);

        IReadOnlyList<YouTubeCatalogTrack> trendingRaw;
        try
        {
            trendingRaw = await trendingTask;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { await candidatePoolTask; } catch { }
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Perf.Recommendations trending source failed");
            trendingRaw = Array.Empty<YouTubeCatalogTrack>();
        }
        var officialTrending = SanitizeTracks(trendingRaw);
        var candidatePool = await candidatePoolTask;
        var allCandidates = MergeAndDeduplicate([
            .. trackAffinities.Values
                .Where(a => a.Score > 0 && CatalogPlaybackReference.HasPlayableYouTubeReference(a.Track))
                .OrderByDescending(a => a.Score)
                .Select(a => a.Track),
            .. candidatePool.Where(CatalogPlaybackReference.HasPlayableYouTubeReference),
            .. officialTrending.Where(CatalogPlaybackReference.HasPlayableYouTubeReference)
        ]);

        var rankedDaily = RankWithContentAndDiversity(
            allCandidates,
            trackAffinities,
            artistScores,
            albumScores,
            discoveryMode: false,
            maxPerArtist: 2,
            limit: 12);

        var rankedDiscovery = RankWithContentAndDiversity(
            allCandidates,
            trackAffinities,
            artistScores,
            albumScores,
            discoveryMode: true,
            maxPerArtist: 2,
            limit: 12);

        var albums = await BuildRecommendedAlbumsWithArtistFallbackAsync(
            allCandidates,
            albumScores,
            topArtists,
            baseUrl,
            limit: 12,
            ct);

        var recommendedArtists = BuildRecommendedArtists(topArtists, allCandidates, 4);

        var payload = new RecommendationsResponse(
            [
                new RecommendationShelfResponse(
                    "daily-mix",
                    "Feito para você",
                    "Ranking baseado em tempo ouvido, conclusões/skips, curtidas, afinidade recente e diversidade.",
                    rankedDaily
                ),
                new RecommendationShelfResponse(
                    "discovery-weekly",
                    "Radar de Descobertas",
                    "Novas faixas oficiais alinhadas aos seus artistas e buscas recentes.",
                    rankedDiscovery
                )
            ],
            albums
        )
        {
            Artists = recommendedArtists
        };

        var storedPayload = RebindRecommendationsStreamUrls(payload, string.Empty);
        if (GetUserCacheVersion(userId) == version)
            cache.Set(cacheKey, storedPayload, TimeSpan.FromMinutes(albums.Count == 0 ? 0.5 : 10));
        logger.LogInformation("Perf.HomeAlbums correlation_id={CorrelationId} outcome=completed requested={Requested} received={Received} duration_ms={DurationMs:F1}",
            PerformanceCorrelation.CurrentId, 12, albums.Count, requestTimer.Elapsed.TotalMilliseconds);
        return storedPayload;
    }

    public async Task RecordEventAsync(
        Guid userId,
        RecordListeningEventRequest request,
        CancellationToken ct = default)
    {
        var track = request.Track;
        if (string.IsNullOrWhiteSpace(track.ExternalId))
            return;

        var totalSec = request.TotalSeconds > 0 ? request.TotalSeconds : track.DurationSeconds;
        var listenedSec = Math.Max(0, request.ListenedSeconds);
        var isCompleted = request.Completed
            || (totalSec > 0 && listenedSec >= totalSec * 0.8);
        var isSkippedEarly = !isCompleted
            && (request.SkippedEarly || (listenedSec > 0 && listenedSec < 30));

        var signal = await GetOrCreateSignalAsync(userId, track, ct);
        if (totalSec > 0)
            signal.DurationSeconds = totalSec;

        signal.PlayCount += 1;
        signal.TotalListenedSeconds += listenedSec;
        if (isCompleted)
            signal.CompletedCount += 1;
        if (isSkippedEarly)
            signal.EarlySkipCount += 1;

        signal.LastInteractedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        InvalidateUserRecommendations(userId);
    }

    public async Task SyncLikeSignalAsync(
        Guid userId,
        YouTubeCatalogTrack track,
        bool isLiked,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.ExternalId))
            return;

        await StageLikeSignalAsync(userId, track, isLiked, ct);
        await db.SaveChangesAsync(ct);
        InvalidateUserRecommendations(userId);
    }

    internal async Task StageLikeSignalAsync(
        Guid userId,
        YouTubeCatalogTrack track,
        bool isLiked,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.ExternalId))
            return;

        var signal = await GetOrCreateSignalAsync(userId, track, ct);
        signal.IsLiked = isLiked;
        signal.LastInteractedAtUtc = DateTime.UtcNow;
    }

    public async Task SyncPlaylistAddSignalAsync(
        Guid userId,
        YouTubeCatalogTrack track,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.ExternalId))
            return;

        var signal = await GetOrCreateSignalAsync(userId, track, ct);
        signal.PlaylistAddCount += 1;
        signal.LastInteractedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        InvalidateUserRecommendations(userId);
    }

    public async Task RecordSearchQueryAsync(
        Guid userId,
        string query,
        CancellationToken ct = default)
    {
        var cleaned = query?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleaned))
            return;

        var existing = await db.UserSearchLogs.FirstOrDefaultAsync(
            l => l.UserId == userId && l.Query == cleaned,
            ct);

        if (existing is null)
        {
            db.UserSearchLogs.Add(new UserSearchLog
            {
                UserId = userId,
                Query = cleaned
            });
        }
        else
        {
            existing.SearchCount += 1;
            existing.SearchedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task<UserTrackSignal> GetOrCreateSignalAsync(
        Guid userId,
        YouTubeCatalogTrack track,
        CancellationToken ct)
    {
        var signal = await db.UserTrackSignals.FirstOrDefaultAsync(
            s => s.UserId == userId
                 && s.Provider == track.Provider
                 && s.ExternalId == track.ExternalId,
            ct);

        if (signal is null)
        {
            signal = new UserTrackSignal
            {
                UserId = userId,
                Provider = track.Provider,
                ExternalId = track.ExternalId,
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                DurationSeconds = track.DurationSeconds,
                ArtworkUrl = track.ArtworkUrl,
                LastInteractedAtUtc = DateTime.UtcNow
            };
            db.UserTrackSignals.Add(signal);
        }
        else
        {
            signal.Title = track.Title;
            signal.Artist = track.Artist;
            signal.Album = track.Album;
            if (track.DurationSeconds > 0)
                signal.DurationSeconds = track.DurationSeconds;
            if (!string.IsNullOrWhiteSpace(track.ArtworkUrl))
                signal.ArtworkUrl = track.ArtworkUrl;
        }

        return signal;
    }

    private static IReadOnlyList<ArtistCardDto> BuildRecommendedArtists(
        IReadOnlyList<string> artistNames,
        IReadOnlyList<YouTubeCatalogTrack> tracks,
        int limit)
    {
        var firstTrackByArtist = tracks
            .GroupBy(t => t.Artist.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.FirstOrDefault(), StringComparer.OrdinalIgnoreCase);

        var result = new List<ArtistCardDto>();
        foreach (var artist in artistNames
                     .Where(a => !string.IsNullOrWhiteSpace(a))
                     .Select(a => a.Trim())
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Take(limit))
        {
            firstTrackByArtist.TryGetValue(artist, out var track);
            var normalized = artist.Trim().ToLowerInvariant().Replace(' ', '-');
            result.Add(new ArtistCardDto(
                $"artist-{normalized}",
                artist,
                "Artista",
                track?.ArtworkUrl ?? string.Empty));
        }

        return result;
    }

    private async Task<List<YouTubeCatalogTrack>> FetchCandidatePoolAsync(
        IReadOnlyList<string> recentSearches,
        IReadOnlyList<string> topArtists,
        string baseUrl,
        CancellationToken ct)
    {
        var queries = new List<string>();
        queries.AddRange(topArtists.Take(3).Select(a => $"{a} \"Topic\""));
        queries.AddRange(recentSearches.Take(2).Where(q => !string.IsNullOrWhiteSpace(q)));

        if (queries.Count == 0)
            return [];

        var tasks = queries
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .Select(async q =>
            {
                try
                {
                    return await youtube.SearchAsync(q, baseUrl, limit: 12, officialOnly: true, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Perf.Recommendations candidate query failed query={Query}", q);
                    return (IReadOnlyList<YouTubeCatalogTrack>)Array.Empty<YouTubeCatalogTrack>();
                }
            });

        var results = await Task.WhenAll(tasks);
        return SanitizeTracks(results.SelectMany(r => r));
    }

    private static List<YouTubeCatalogTrack> RankWithContentAndDiversity(
        IReadOnlyList<YouTubeCatalogTrack> candidates,
        IReadOnlyDictionary<string, TrackAffinity> affinities,
        Dictionary<string, double> artistScores,
        Dictionary<string, double> albumScores,
        bool discoveryMode,
        int maxPerArtist,
        int limit)
    {
        var scored = new List<(YouTubeCatalogTrack Track, double FinalScore)>();

        foreach (var track in candidates)
        {
            if (IsNoiseTrack(track))
                continue;

            var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            affinities.TryGetValue(key, out var affinity);

            if (affinity is not null && affinity.MostlySkippedEarly && !affinity.IsLiked && affinity.Score < 1.5)
                continue;

            var contentScore = 0.0;
            if (artistScores.TryGetValue(track.Artist, out var aScore))
                contentScore += aScore * 0.6;

            if (!string.IsNullOrWhiteSpace(track.Album)
                && albumScores.TryGetValue($"{track.Artist}::{track.Album}", out var alScore))
                contentScore += alScore * 0.5;

            var personalScore = affinity?.Score ?? 0.0;

            var finalScore = discoveryMode
                ? (contentScore * 1.1) + (personalScore <= 0.5 ? 4.0 : personalScore * 0.25)
                : personalScore + contentScore;

            scored.Add((track, finalScore));
        }

        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var selected = new List<YouTubeCatalogTrack>();

        foreach (var item in scored.OrderByDescending(x => x.FinalScore))
        {
            var artistKey = item.Track.Artist.Trim();
            artistCounts.TryGetValue(artistKey, out var count);
            if (count >= maxPerArtist)
                continue;

            artistCounts[artistKey] = count + 1;
            selected.Add(item.Track);

            if (selected.Count >= limit)
                break;
        }

        return selected;
    }

    private async Task<List<RecommendedAlbumResponse>> BuildRecommendedAlbumsWithArtistFallbackAsync(
        IReadOnlyList<YouTubeCatalogTrack> tracks,
        Dictionary<string, double> albumScores,
        IReadOnlyList<string> topArtists,
        string baseUrl,
        int limit,
        CancellationToken ct)
    {
        var albums = BuildRecommendedAlbums(tracks, albumScores, limit);
        if (albums.Count >= limit)
            return albums;

        var seenKeys = new HashSet<string>(
            albums.Select(a => $"{a.Artist.Trim()}::{a.Title.Trim()}"),
            StringComparer.OrdinalIgnoreCase);

        var seedArtists = topArtists
            .Concat(tracks.Select(t => t.Artist.Trim()))
            .Where(a => !string.IsNullOrWhiteSpace(a)
                        && !a.Equals("Artista", StringComparison.OrdinalIgnoreCase)
                        && YouTubeProvider.IsPlausibleArtistName(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        if (seedArtists.Count == 0)
            return albums;

        using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        fallbackCts.CancelAfter(TimeSpan.FromSeconds(6));

        var artistDiscographies = await Task.WhenAll(
            seedArtists.Select(async artist =>
            {
                try
                {
                    return await youtube.GetArtistAlbumsAsync(artist, baseUrl, fallbackCts.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        "Perf.HomeAlbums correlation_id={CorrelationId} outcome=artist_fallback_failed artist={Artist} error={ErrorType}",
                        PerformanceCorrelation.CurrentId, artist, ex.GetType().Name);
                    return (IReadOnlyList<RecommendedAlbumResponse>)[];
                }
            }));

        const int maxPerArtist = 4;
        var index = 0;
        var addedAny = true;
        while (albums.Count < limit && addedAny && index < maxPerArtist * 2)
        {
            addedAny = false;
            foreach (var discography in artistDiscographies)
            {
                if (albums.Count >= limit) break;
                if (index >= discography.Count) continue;
                addedAny = true;

                var candidate = discography[index];
                if (string.IsNullOrWhiteSpace(candidate.Title) || string.IsNullOrWhiteSpace(candidate.Artist))
                    continue;
                if (string.IsNullOrWhiteSpace(candidate.SourceProvider) || string.IsNullOrWhiteSpace(candidate.SourceAlbumId))
                    continue;

                var key = $"{candidate.Artist.Trim()}::{candidate.Title.Trim()}";
                if (seenKeys.Add(key))
                    albums.Add(candidate);
            }
            index++;
        }

        return albums;
    }

    private static List<RecommendedAlbumResponse> BuildRecommendedAlbums(
        IReadOnlyList<YouTubeCatalogTrack> tracks,
        Dictionary<string, double> albumScores,
        int limit)
    {
        return tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.Album)
                        && !t.Album.Equals("YouTube", StringComparison.OrdinalIgnoreCase)
                        && !t.Album.Equals(t.Title, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(t.ExternalId)
                        && !string.IsNullOrWhiteSpace(t.Title))
            .GroupBy(t => $"{t.Artist.Trim()}::{t.Album.Trim()}", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .Select(g =>
            {
                var first = g.First();
                albumScores.TryGetValue(g.Key, out var score);
                var uniqueTracks = new List<YouTubeCatalogTrack>();
                var seenTrackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var track in g)
                {
                    var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
                    if (seenTrackKeys.Add(key)) uniqueTracks.Add(track);
                }

                var stableKey = $"{first.Artist.Trim()}::{first.Album.Trim()}";
                var stableId = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stableKey)))
                    [..16]
                    .ToLowerInvariant();
                return new
                {
                    Score = score + (uniqueTracks.Count * 0.5),
                    Album = new RecommendedAlbumResponse(
                        $"rec-album-{stableId}",
                        first.Album.Trim(),
                        first.Artist.Trim(),
                        first.ArtworkUrl ?? string.Empty,
                        0,
                        Array.Empty<YouTubeCatalogTrack>(),
                        SourceProvider: null,
                        SourceAlbumId: null,
                        TracksLoaded: false)
                };
            })
            .OrderByDescending(x => x.Score)
            .Take(limit)
            .Select(x => x.Album)
            .ToList();
    }

    /// <summary>
    /// Uses discovery provenance as an ordering tier, not a numeric similarity score. ListenBrainz
    /// related-artist membership is a useful discovery signal, but does not claim track-level similarity.
    /// Candidates retain provider order within each tier; repeated artists are capped for diversity.
    /// </summary>
    public IReadOnlyList<TrackRadioDiscoveryCandidate> RankTrackRadioCandidates(
        YouTubeCatalogTrack seed,
        IEnumerable<TrackRadioDiscoveryCandidate> candidates,
        IReadOnlyList<UserTrackSignal>? userSignals = null,
        IReadOnlySet<string>? playlistTrackKeys = null)
    {
        var seedKey = YouTubeProvider.BuildCanonicalTrackKey(seed.Artist, seed.Title);
        var inputCandidates = candidates.ToArray();
        var validCandidates = inputCandidates
            .Where(candidate => candidate.Track is not null
                && !string.IsNullOrWhiteSpace(candidate.Track.ExternalId)
                && !string.IsNullOrWhiteSpace(candidate.Track.Title)
                && YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title) != seedKey)
            .ToArray();

        var artistAffinity = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var trackAffinity = new Dictionary<string, (double Score, bool MostlySkippedEarly)>(StringComparer.OrdinalIgnoreCase);
        if (userSignals is { Count: > 0 })
        {
            foreach (var signal in userSignals)
            {
                var listens = Math.Max(signal.PlayCount, signal.CompletedCount + signal.EarlySkipCount);
                var skipRate = listens > 0 ? (double)signal.EarlySkipCount / listens : 0.0;
                var mostlySkipped = !signal.IsLiked && skipRate >= 0.65 && signal.CompletedCount == 0;
                var score = Math.Min(signal.CompletedCount, 10) * 1.2
                    + Math.Min(signal.PlayCount, 10) * 0.5
                    + Math.Min(signal.PlaylistAddCount, 5) * 1.0
                    + (signal.IsLiked ? 4.0 : 0.0)
                    - Math.Min(signal.EarlySkipCount, 10) * 2.0;

                var artistKey = YouTubeProvider.BuildCanonicalTrackKey(signal.Artist, string.Empty);
                if (!string.IsNullOrWhiteSpace(artistKey))
                    artistAffinity[artistKey] = artistAffinity.TryGetValue(artistKey, out var cur) ? cur + score * 0.4 : score * 0.4;

                var trackKey = YouTubeProvider.BuildCanonicalTrackKey(signal.Artist, signal.Title);
                if (!string.IsNullOrWhiteSpace(trackKey))
                    trackAffinity[trackKey] = (score, mostlySkipped);
            }
        }

        var ordered = validCandidates
            .Select((candidate, index) =>
            {
                var trackKey = YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title);
                var artistKey = YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, string.Empty);
                var hasSignal = trackAffinity.TryGetValue(trackKey, out var sig);
                var isSkippedTrack = hasSignal && sig.MostlySkippedEarly;
                var personalScore = (hasSignal ? sig.Score : 0.0)
                    + (artistAffinity.TryGetValue(artistKey, out var aScore) ? Math.Clamp(aScore, -4.0, 6.0) : 0.0)
                    + (playlistTrackKeys is not null && playlistTrackKeys.Contains(trackKey) ? 1.5 : 0.0);
                return (candidate, index, isSkippedTrack, personalScore);
            })
            .Where(item => !item.isSkippedTrack)
            .OrderByDescending(item => item.candidate.Source)
            .ThenByDescending(item => item.personalScore)
            .ThenBy(item => item.index)
            .Select(item => item.candidate);

        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<TrackRadioDiscoveryCandidate>();
        foreach (var candidate in ordered)
        {
            var artistKey = YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, string.Empty);
            artistCounts.TryGetValue(artistKey, out var count);
            if (count >= 2) continue;
            artistCounts[artistKey] = count + 1;
            result.Add(candidate);
        }

        logger.LogInformation(
            "TrackRadio ranking input={InputCandidates} valid={ValidCandidates} removedByArtistDiversity={RemovedByArtistDiversity} listenBrainz={ListenBrainzCandidates}",
            inputCandidates.Length,
            validCandidates.Length,
            validCandidates.Length - result.Count,
            result.Count(candidate => candidate.Source == TrackRadioCandidateSource.ListenBrainz));
        return result;
    }

    private static List<YouTubeCatalogTrack> SanitizeTracks(IEnumerable<YouTubeCatalogTrack> raw) =>
        raw.Where(t => !IsNoiseTrack(t)).ToList();

    private static List<YouTubeCatalogTrack> MergeAndDeduplicate(IEnumerable<YouTubeCatalogTrack> tracks)
    {
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var list = new List<YouTubeCatalogTrack>();

        foreach (var t in tracks)
        {
            if (string.IsNullOrWhiteSpace(t.ExternalId) || string.IsNullOrWhiteSpace(t.Title))
                continue;

            var key = YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title);
            if (!indexByKey.TryGetValue(key, out var existingIndex))
            {
                indexByKey[key] = list.Count;
                list.Add(t);
                continue;
            }

            var existing = list[existingIndex];
            var preferred = PreferPlayableTrack(existing, t);
            list[existingIndex] = preferred;
        }

        return list;
    }

    private static YouTubeCatalogTrack PreferPlayableTrack(
        YouTubeCatalogTrack existing,
        YouTubeCatalogTrack incoming)
    {
        var existingPlayable = CatalogPlaybackReference.HasPlayableYouTubeReference(existing);
        var incomingPlayable = CatalogPlaybackReference.HasPlayableYouTubeReference(incoming);
        var winner = incomingPlayable && !existingPlayable ? incoming : existing;
        var donor = ReferenceEquals(winner, incoming) ? existing : incoming;

        var album = string.IsNullOrWhiteSpace(winner.Album) ? donor.Album : winner.Album;
        var artworkUrl = string.IsNullOrWhiteSpace(winner.ArtworkUrl) ? donor.ArtworkUrl : winner.ArtworkUrl;
        if (ReferenceEquals(album, winner.Album) && ReferenceEquals(artworkUrl, winner.ArtworkUrl))
            return winner;

        return winner with
        {
            Album = album,
            ArtworkUrl = artworkUrl
        };
    }

    private static bool IsNoiseTrack(YouTubeCatalogTrack track) =>
        YouTubeProvider.IsOfficialOrVariantNoise(
            track.Title,
            track.Artist,
            track.DurationSeconds,
            rawQuery: string.Empty);

    private static void AddScore(IDictionary<string, double> map, string key, double delta)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        map[key] = map.TryGetValue(key, out var current) ? current + delta : delta;
    }
}
