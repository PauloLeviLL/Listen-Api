using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Endpoints;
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
    ILogger<RecommendationService> logger,
    DiscoveryRadarService discoveryRadar)
{
    internal sealed record TrackAffinity(
        string Key,
        YouTubeCatalogTrack Track,
        double Score,
        DateTime LastInteractedUtc,
        bool IsLiked,
        bool MostlySkippedEarly
    );

    private const int SignalAffinityLimit = 250;
    private const int PlaylistAffinityLimit = 120;
    private const int LikedAlbumAffinityLimit = 100;
    internal const double LikedAlbumScore = 4.5;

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
        $"recs:v16:{userId}:v{version}";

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

        var likedAlbums = await db.LikedAlbums
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .Take(LikedAlbumAffinityLimit)
            .ToListAsync(ct);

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
                likedAlbums,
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
        List<LikedAlbum> likedAlbums,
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

        if (signals.Count == 0 && playlistTracks.Count == 0 && likedAlbums.Count == 0)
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

            var (coldDaily, coldDiscovery) = BuildColdStartShelves(coldCombined, limit: 12);

            var coldPayload = new RecommendationsResponse(
                [
                    new RecommendationShelfResponse(
                        "daily-mix",
                        "Mix Inicial",
                        "Faixas oficiais para começar a moldar o seu gosto.",
                        coldDaily
                    ),
                    new RecommendationShelfResponse(
                        "discovery-weekly",
                        "Descobertas",
                        "Novas faixas oficiais para explorar.",
                        coldDiscovery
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

        ApplyLikedAlbumAffinities(likedAlbums, artistScores, albumScores);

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

        var exposureCutoffUtc = nowUtc - ExposureRecoveryWindow;
        var recentExposures = await db.UserRecommendationExposures
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.LastShownAtUtc >= exposureCutoffUtc)
            .ToListAsync(ct);

        var dailyExposures = recentExposures
            .Where(e => string.Equals(e.ShelfId, DailyMixShelfId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(e => $"{e.Provider}:{e.ExternalId}", StringComparer.OrdinalIgnoreCase);
        var radarExposures = recentExposures
            .Where(e => string.Equals(e.ShelfId, DiscoveryRadarShelfId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(e => $"{e.Provider}:{e.ExternalId}", StringComparer.OrdinalIgnoreCase);

        var rankedDaily = SelectDailyMix(
            allCandidates,
            trackAffinities,
            artistScores,
            albumScores,
            maxPerArtist: 2,
            maxPerAlbum: 2,
            limit: 12,
            exposures: dailyExposures,
            nowUtc: nowUtc);

        var dailyIdentityKeys = rankedDaily
            .Select(BuildTrackIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dailyMusicalKeys = rankedDaily
            .Select(BuildMusicalIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dailyBaseSongKeys = rankedDaily
            .Select(BuildBaseSongIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var radarExclusions = new DiscoveryRadarExclusions(
            IdentityKeys: dailyIdentityKeys,
            MusicalKeys: dailyMusicalKeys,
            BaseSongKeys: dailyBaseSongKeys);

        IReadOnlyList<DiscoveryRadarCandidate> radarCandidates = Array.Empty<DiscoveryRadarCandidate>();
        IReadOnlyList<DiscoveryRadarWeightedTag> radarSelectedTags = Array.Empty<DiscoveryRadarWeightedTag>();
        try
        {
            var radarResult = await discoveryRadar.DiscoverPoolAsync(
                artistScores,
                baseUrl,
                limit: DiscoveryRadarService.DefaultPoolLimit,
                maxPerTag: DiscoveryRadarService.DefaultMaxPoolPerTag,
                exclusions: radarExclusions,
                nowUtc: nowUtc,
                cancellationToken: ct);

            if (radarResult.TemporarilyUnavailable)
            {
                logger.LogWarning(
                    "DiscoveryRadar: unavailable during recommendations build; returning empty/independent radar without generic fallback. userId={UserId} reason={Reason}",
                    userId, radarResult.Reason);
            }

            radarCandidates = radarResult.Candidates
                .Where(c => CatalogPlaybackReference.HasPlayableYouTubeReference(c.Track))
                .ToArray();
            radarSelectedTags = radarResult.SelectedTags;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "DiscoveryRadar: unexpected failure during recommendations build; returning empty radar without Daily Mix or generic fallback. userId={UserId}",
                userId);
        }

        var rankedDiscovery = radarCandidates.Count > 0
            ? RankDiscoveryRadarCandidates(
                radarCandidates,
                radarSelectedTags,
                trackAffinities,
                artistScores,
                excludedIdentityKeys: dailyIdentityKeys,
                excludedMusicalKeys: dailyMusicalKeys,
                excludedBaseSongKeys: dailyBaseSongKeys,
                maxPerArtist: DiscoveryRadarService.MaxPerArtist,
                maxPerAlbum: DiscoveryRadarService.MaxPerAlbum,
                maxPerTag: DiscoveryRadarService.MaxPerTag,
                limit: DiscoveryRadarService.DefaultLimit,
                exposures: radarExposures,
                nowUtc: nowUtc)
            : [];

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
        var artistQueries = topArtists
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .Select(a => (Query: $"{a} \"Topic\"", Limit: 12, MaxDistinctPerQuery: 12));
        var searchQueries = recentSearches
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .Select(q => (Query: q, Limit: 6, MaxDistinctPerQuery: 3));

        var queries = artistQueries
            .Concat(searchQueries)
            .DistinctBy(q => q.Query, StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        if (queries.Count == 0)
            return [];

        var tasks = queries.Select(async entry =>
        {
            try
            {
                var found = await youtube.SearchAsync(entry.Query, baseUrl, limit: entry.Limit, officialOnly: true, ct);
                return SanitizeTracks(found)
                    .DistinctBy(BuildBaseSongIdentityKey, StringComparer.OrdinalIgnoreCase)
                    .Take(entry.MaxDistinctPerQuery)
                    .ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Perf.Recommendations candidate query failed query={Query}", entry.Query);
                return [];
            }
        });

        var results = await Task.WhenAll(tasks);
        return SanitizeTracks(results.SelectMany(r => r));
    }

    private static readonly System.Text.RegularExpressions.Regex ArtistEditorialSuffixRegex = new(
        @"(?:\s*-\s*topic\b|\btopic\b|\bofficial(?:\s+(?:audio|video|music|channel))?\b|\bmusic\s+channel\b|\bmusic\b|\blyrics?\b|\bvevo\b|\baudio\b|\brecords\b|\btv\b|\bhd\b|\b4k\b)+$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TitleBracketedMetadataRegex = new(
        @"\s*[\(\[]\s*(?:official(?:\s+(?:audio|video|music\s+video|lyric\s+video|visualizer))?|lyrics?(?:\s+video)?|audio|video|hd|4k|hq|visualizer|remaster(?:ed)?(?:\s+\d{4})?|(?:\d{4}\s+)?remaster(?:ed)?|live(?:\s+(?:at|in|from|on)\b[^\)\]]*)?|ao\s+vivo(?:\s+(?:em|no|na)\b[^\)\]]*)?|acoustic|ac[uú]stico|unplugged|remix|cover|instrumental|radio\s+edit|single\s+version|album\s+version|explicit|clean|demo|feat\.?\s+[^\)\]]+|ft\.?\s+[^\)\]]+)\s*[\)\]]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TitleTrailingEditorialRegex = new(
        @"\s*[-–|]\s*(?:official(?:\s+(?:audio|video|music\s+video|lyric\s+video))?|lyrics?|audio|hd|4k|remaster(?:ed)?(?:\s+\d{4})?|live(?:\s+at\b.*)?|ao\s+vivo(?:\s+em\b.*)?|acoustic|ac[uú]stico|remix|cover|instrumental)\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string BuildCanonicalArtistKey(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return string.Empty;

        var key = YouTubeProvider.BuildCanonicalTrackKey(artist, string.Empty);
        var sep = key.IndexOf("::", StringComparison.Ordinal);
        var raw = sep >= 0 ? key[..sep] : key;
        var stripped = raw;
        while (true)
        {
            var next = ArtistEditorialSuffixRegex.Replace(stripped, string.Empty).Trim();
            if (next.Length == stripped.Length || string.IsNullOrWhiteSpace(next))
                break;
            stripped = next;
        }
        return TrackIdentityNormalizer.Normalize(stripped);
    }

    internal static string BuildCanonicalBaseTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var cleaned = title.Trim();
        // Remove sufixos editoriais/versões entre parênteses ou colchetes: (Official Audio), (Live), [Lyrics], etc.
        cleaned = TitleBracketedMetadataRegex.Replace(cleaned, string.Empty).Trim();
        // Remove sufixos editoriais após hífen/barra vertical.
        while (true)
        {
            var next = TitleTrailingEditorialRegex.Replace(cleaned, string.Empty).Trim();
            if (next.Length == cleaned.Length || string.IsNullOrWhiteSpace(next))
                break;
            cleaned = next;
        }
        return TrackIdentityNormalizer.Normalize(cleaned);
    }

    /// <summary>
    /// Identidade da música-base (artista canônico + título-base normalizado).
    /// Quando metadados são incompletos, cai para a identidade da publicação para evitar falsos agrupamentos.
    /// </summary>
    internal static string BuildBaseSongIdentityKey(YouTubeCatalogTrack track)
    {
        var artistKey = BuildCanonicalArtistKey(track.Artist);
        var titleKey = BuildCanonicalBaseTitle(track.Title);
        if (string.IsNullOrWhiteSpace(artistKey) || string.IsNullOrWhiteSpace(titleKey))
            return BuildTrackIdentityKey(track);

        return $"{artistKey}::{titleKey}";
    }

    /// <summary>
    /// Identidade da gravação: prioriza ISRC / MusicBrainz Recording ID quando disponíveis;
    /// na ausência deles, usa artista canônico + título-base + tag opcional de versão.
    /// </summary>
    internal static string BuildRecordingIdentityKey(
        YouTubeCatalogTrack track,
        string? isrc = null,
        string? musicBrainzRecordingId = null)
    {
        if (!string.IsNullOrWhiteSpace(isrc))
            return $"isrc:{isrc.Trim().ToUpperInvariant()}";

        if (!string.IsNullOrWhiteSpace(musicBrainzRecordingId))
            return $"mbid:{musicBrainzRecordingId.Trim().ToLowerInvariant()}";

        return BuildMusicalIdentityKey(track);
    }

    internal static string? DetectTitleVariantTag(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var normalized = title.ToLowerInvariant();
        if (normalized.Contains("remix", StringComparison.Ordinal)) return "remix";
        if (normalized.Contains("ao vivo", StringComparison.Ordinal) ||
            normalized.Contains("(live", StringComparison.Ordinal) ||
            normalized.Contains("[live", StringComparison.Ordinal) ||
            normalized.EndsWith(" live", StringComparison.Ordinal) ||
            normalized.Contains(" live ", StringComparison.Ordinal)) return "live";
        if (normalized.Contains("acoustic", StringComparison.Ordinal) ||
            normalized.Contains("acústico", StringComparison.Ordinal) ||
            normalized.Contains("acustico", StringComparison.Ordinal) ||
            normalized.Contains("unplugged", StringComparison.Ordinal)) return "acoustic";
        if (normalized.Contains("cover", StringComparison.Ordinal)) return "cover";
        if (normalized.Contains("instrumental", StringComparison.Ordinal)) return "instrumental";
        return null;
    }

    /// <summary>
    /// Identidade musical normalizada (artista + título + tag opcional de versão),
    /// independente do ID de vídeo ou canal de publicação no YouTube.
    /// </summary>
    internal static string BuildMusicalIdentityKey(YouTubeCatalogTrack track)
    {
        var artistKey = BuildCanonicalArtistKey(track.Artist);
        var titleKey = BuildCanonicalBaseTitle(track.Title);
        if (string.IsNullOrWhiteSpace(artistKey) || string.IsNullOrWhiteSpace(titleKey))
            return BuildTrackIdentityKey(track);

        var variant = DetectTitleVariantTag(track.Title);
        var baseKey = $"{artistKey}::{titleKey}";
        return variant is null ? baseKey : $"{baseKey}::{variant}";
    }

    internal static string BuildTrackIdentityKey(YouTubeCatalogTrack track)
    {
        var provider = CatalogPlaybackReference.NormalizeProvider(track.Provider);
        var externalId = CatalogPlaybackReference.NormalizeExternalId(track.ExternalId);
        if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(externalId))
            return $"{provider}:{externalId}";

        return YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
    }

    internal const string DailyMixShelfId = "daily-mix";
    internal const string DiscoveryRadarShelfId = "discovery-weekly";
    internal const int MaxExposureBatchSize = 50;
    internal const int MaxBatchClaimAttempts = 3;
    private static readonly HashSet<string> AllowedExposureShelves = new(StringComparer.OrdinalIgnoreCase)
    {
        DailyMixShelfId,
        DiscoveryRadarShelfId
    };
    private static readonly TimeSpan ExposureRecentCooldown = TimeSpan.FromHours(48);
    private static readonly TimeSpan ExposureRecoveryWindow = TimeSpan.FromDays(7);

    internal static bool IsAllowedShelfId(string? shelfId) =>
        !string.IsNullOrWhiteSpace(shelfId) && AllowedExposureShelves.Contains(shelfId.Trim());

    internal static double CalculateExposurePenalty(
        UserRecommendationExposure? exposure,
        DateTime nowUtc,
        bool isDiscovery,
        bool isLiked)
    {
        if (exposure is null || isLiked || exposure.ShownCount <= 0)
            return 0.0;

        var age = nowUtc - exposure.LastShownAtUtc;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        if (age >= ExposureRecoveryWindow)
            return 0.0;

        var hasPositiveInteraction = exposure.LastClickedAtUtc is not null || exposure.LastPlayedAtUtc is not null;
        var extraShows = Math.Max(0, exposure.ShownCount - 1);

        var baseRecentPenalty = hasPositiveInteraction
            ? (isDiscovery ? 2.0 : 1.0)
            : isDiscovery
                ? Math.Min(6.0 + extraShows * 1.0, 10.0)
                : Math.Min(3.5 + extraShows * 0.5, 6.5);

        if (age <= ExposureRecentCooldown)
            return baseRecentPenalty;

        // Recuperação linear gradual entre 48h e 7 dias (nunca bane permanentemente).
        var recoveryProgress = (age - ExposureRecentCooldown).TotalHours /
                               (ExposureRecoveryWindow - ExposureRecentCooldown).TotalHours;
        return baseRecentPenalty * (1.0 - Math.Clamp(recoveryProgress, 0.0, 1.0));
    }

    internal enum ExposureBatchStatus
    {
        Processed,
        Duplicate,
        Conflict
    }

    internal readonly record struct ExposureBatchResult(
        ExposureBatchStatus Status,
        int Created,
        int Updated,
        int Discarded
    );

    internal static async Task<ExposureBatchResult> RecordExposuresAsync(
        ListenDbContext db,
        Guid userId,
        string shelfId,
        IReadOnlyList<RecommendationExposureItemRequest> items,
        string? batchId = null,
        DateTime? nowOverrideUtc = null,
        CancellationToken ct = default)
    {
        var normalizedShelf = shelfId.Trim().ToLowerInvariant();
        if (!AllowedExposureShelves.Contains(normalizedShelf) || items.Count == 0)
            return new ExposureBatchResult(ExposureBatchStatus.Processed, 0, 0, items.Count);

        var normalizedBatchId = string.IsNullOrWhiteSpace(batchId) ? null : batchId.Trim();
        var now = nowOverrideUtc ?? DateTime.UtcNow;
        var deduplicated = new Dictionary<string, (string Provider, string ExternalId, bool Shown, bool Clicked, bool Played)>(
            StringComparer.OrdinalIgnoreCase);
        var discarded = 0;

        foreach (var raw in items.Take(MaxExposureBatchSize))
        {
            var provider = CatalogPlaybackReference.NormalizeProvider(raw.Provider);
            var externalId = CatalogPlaybackReference.NormalizeExternalId(raw.ExternalId);
            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(externalId))
            {
                discarded++;
                continue;
            }
            if (provider.Length > 40 || externalId.Length > 128)
            {
                discarded++;
                continue;
            }

            var eventType = (raw.EventType ?? "shown").Trim().ToLowerInvariant();
            var isShown = eventType == "shown";
            var isClicked = eventType == "clicked";
            var isPlayed = eventType == "played";
            if (!isShown && !isClicked && !isPlayed)
            {
                discarded++;
                continue;
            }

            var key = $"{provider}:{externalId}";
            if (deduplicated.TryGetValue(key, out var existingEntry))
            {
                deduplicated[key] = (
                    provider,
                    externalId,
                    existingEntry.Shown || isShown,
                    existingEntry.Clicked || isClicked,
                    existingEntry.Played || isPlayed);
            }
            else
            {
                deduplicated[key] = (provider, externalId, isShown, isClicked, isPlayed);
            }
        }

        if (items.Count > MaxExposureBatchSize)
            discarded += items.Count - MaxExposureBatchSize;

        if (deduplicated.Count == 0)
            return new ExposureBatchResult(ExposureBatchStatus.Processed, 0, 0, discarded);

        var payloadHash = ComputeExposurePayloadHash(normalizedShelf, deduplicated);

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (normalizedBatchId is not null)
            {
                var claimed = false;
                for (var attempt = 1; attempt <= MaxBatchClaimAttempts; attempt++)
                {
                    var inserted = await db.Database.ExecuteSqlInterpolatedAsync($@"
                        INSERT INTO ""UserRecommendationExposureBatches"" (""UserId"", ""BatchId"", ""ShelfId"", ""PayloadHash"", ""ProcessedAtUtc"")
                        VALUES ({userId}, {normalizedBatchId}, {normalizedShelf}, {payloadHash}, {now})
                        ON CONFLICT (""UserId"", ""BatchId"") DO NOTHING", ct);

                    if (inserted > 0)
                    {
                        claimed = true;
                        break;
                    }

                    var existingHash = await db.UserRecommendationExposureBatches
                        .AsNoTracking()
                        .Where(b => b.UserId == userId && b.BatchId == normalizedBatchId)
                        .Select(b => b.PayloadHash)
                        .FirstOrDefaultAsync(ct);

                    var resolvedStatus = ResolveExistingBatchStatus(existingHash, payloadHash);
                    if (resolvedStatus is not null)
                    {
                        await tx.RollbackAsync(ct);
                        return new ExposureBatchResult(resolvedStatus.Value, 0, 0, 0);
                    }
                }

                if (!claimed)
                {
                    await tx.RollbackAsync(ct);
                    throw new InvalidOperationException(
                        $"Não foi possível confirmar o estado de idempotência do lote '{normalizedBatchId}' após {MaxBatchClaimAttempts} tentativas.");
                }
            }

            foreach (var entry in OrderExposureEntries(deduplicated))
            {
                var shownIncrement = entry.Shown ? 1 : 0;
                DateTime? clickedAt = entry.Clicked ? now : null;
                DateTime? playedAt = entry.Played ? now : null;

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO ""UserRecommendationExposures""
                        (""UserId"", ""Provider"", ""ExternalId"", ""ShelfId"", ""ShownCount"", ""LastShownAtUtc"", ""LastClickedAtUtc"", ""LastPlayedAtUtc"")
                    VALUES
                        ({userId}, {entry.Provider}, {entry.ExternalId}, {normalizedShelf}, {shownIncrement}, {now}, {clickedAt}, {playedAt})
                    ON CONFLICT (""UserId"", ""Provider"", ""ExternalId"", ""ShelfId"") DO UPDATE SET
                        ""ShownCount"" = ""UserRecommendationExposures"".""ShownCount"" + EXCLUDED.""ShownCount"",
                        ""LastShownAtUtc"" = CASE
                            WHEN EXCLUDED.""ShownCount"" > 0 THEN GREATEST(""UserRecommendationExposures"".""LastShownAtUtc"", EXCLUDED.""LastShownAtUtc"")
                            ELSE ""UserRecommendationExposures"".""LastShownAtUtc""
                        END,
                        ""LastClickedAtUtc"" = CASE
                            WHEN EXCLUDED.""LastClickedAtUtc"" IS NULL THEN ""UserRecommendationExposures"".""LastClickedAtUtc""
                            WHEN ""UserRecommendationExposures"".""LastClickedAtUtc"" IS NULL THEN EXCLUDED.""LastClickedAtUtc""
                            ELSE GREATEST(""UserRecommendationExposures"".""LastClickedAtUtc"", EXCLUDED.""LastClickedAtUtc"")
                        END,
                        ""LastPlayedAtUtc"" = CASE
                            WHEN EXCLUDED.""LastPlayedAtUtc"" IS NULL THEN ""UserRecommendationExposures"".""LastPlayedAtUtc""
                            WHEN ""UserRecommendationExposures"".""LastPlayedAtUtc"" IS NULL THEN EXCLUDED.""LastPlayedAtUtc""
                            ELSE GREATEST(""UserRecommendationExposures"".""LastPlayedAtUtc"", EXCLUDED.""LastPlayedAtUtc"")
                        END", ct);
            }

            await tx.CommitAsync(ct);
            return new ExposureBatchResult(ExposureBatchStatus.Processed, deduplicated.Count, 0, discarded);
        }

        // Fallback para provider não-relacional (ex.: EF Core InMemory em testes unitários).
        if (normalizedBatchId is not null)
        {
            var existingBatch = await db.UserRecommendationExposureBatches
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.UserId == userId && b.BatchId == normalizedBatchId, ct);

            if (existingBatch is not null)
            {
                if (!string.Equals(existingBatch.PayloadHash, payloadHash, StringComparison.Ordinal))
                    return new ExposureBatchResult(ExposureBatchStatus.Conflict, 0, 0, 0);

                return new ExposureBatchResult(ExposureBatchStatus.Duplicate, 0, 0, 0);
            }

            db.UserRecommendationExposureBatches.Add(new UserRecommendationExposureBatch
            {
                UserId = userId,
                BatchId = normalizedBatchId,
                ShelfId = normalizedShelf,
                PayloadHash = payloadHash,
                ProcessedAtUtc = now
            });
        }

        var externalIds = deduplicated.Values.Select(v => v.ExternalId).Distinct().ToList();
        var existingRows = await db.UserRecommendationExposures
            .Where(e => e.UserId == userId
                        && e.ShelfId == normalizedShelf
                        && externalIds.Contains(e.ExternalId))
            .ToListAsync(ct);

        var existingMap = existingRows.ToDictionary(
            e => $"{e.Provider}:{e.ExternalId}",
            StringComparer.OrdinalIgnoreCase);

        var created = 0;
        var updated = 0;
        foreach (var entry in OrderExposureEntries(deduplicated))
        {
            var key = $"{entry.Provider}:{entry.ExternalId}";
            if (existingMap.TryGetValue(key, out var row))
            {
                if (entry.Shown)
                {
                    row.ShownCount += 1;
                    if (now > row.LastShownAtUtc) row.LastShownAtUtc = now;
                }
                if (entry.Clicked && (row.LastClickedAtUtc is null || now > row.LastClickedAtUtc.Value))
                    row.LastClickedAtUtc = now;
                if (entry.Played && (row.LastPlayedAtUtc is null || now > row.LastPlayedAtUtc.Value))
                    row.LastPlayedAtUtc = now;
                updated++;
            }
            else
            {
                db.UserRecommendationExposures.Add(new UserRecommendationExposure
                {
                    UserId = userId,
                    Provider = entry.Provider,
                    ExternalId = entry.ExternalId,
                    ShelfId = normalizedShelf,
                    ShownCount = entry.Shown ? 1 : 0,
                    LastShownAtUtc = now,
                    LastClickedAtUtc = entry.Clicked ? now : null,
                    LastPlayedAtUtc = entry.Played ? now : null
                });
                created++;
            }
        }

        await db.SaveChangesAsync(ct);
        return new ExposureBatchResult(ExposureBatchStatus.Processed, created, updated, discarded);
    }

    internal static ExposureBatchStatus? ResolveExistingBatchStatus(string? existingHash, string payloadHash)
    {
        if (existingHash is null)
            return null;

        return string.Equals(existingHash, payloadHash, StringComparison.Ordinal)
            ? ExposureBatchStatus.Duplicate
            : ExposureBatchStatus.Conflict;
    }

    internal static IReadOnlyList<(string Provider, string ExternalId, bool Shown, bool Clicked, bool Played)> OrderExposureEntries(
        IReadOnlyDictionary<string, (string Provider, string ExternalId, bool Shown, bool Clicked, bool Played)> deduplicated) =>
        deduplicated
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Value)
            .ToList();

    private static string ComputeExposurePayloadHash(
        string normalizedShelf,
        Dictionary<string, (string Provider, string ExternalId, bool Shown, bool Clicked, bool Played)> deduplicated)
    {
        var canonical = new System.Text.StringBuilder();
        canonical.Append(normalizedShelf).Append('|');
        foreach (var entry in OrderExposureEntries(deduplicated))
        {
            canonical
                .Append(entry.Provider).Append(':')
                .Append(entry.ExternalId).Append(':')
                .Append(entry.Shown ? '1' : '0')
                .Append(entry.Clicked ? '1' : '0')
                .Append(entry.Played ? '1' : '0')
                .Append(';');
        }
        return Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical.ToString())))
            .ToLowerInvariant();
    }

    internal static (List<YouTubeCatalogTrack> DailyMix, List<YouTubeCatalogTrack> DiscoveryRadar) BuildColdStartShelves(
        IReadOnlyList<YouTubeCatalogTrack> candidates,
        int limit = 12)
    {
        var emptyAffinities = new Dictionary<string, TrackAffinity>(StringComparer.OrdinalIgnoreCase);
        var emptyScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var dailyMix = SelectDailyMix(
            candidates,
            emptyAffinities,
            emptyScores,
            emptyScores,
            maxPerArtist: 2,
            maxPerAlbum: 2,
            limit: limit);

        var dailyIdentityKeys = dailyMix
            .Select(BuildTrackIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dailyMusicalKeys = dailyMix
            .Select(BuildMusicalIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dailyBaseSongKeys = dailyMix
            .Select(BuildBaseSongIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var discovery = SelectDiscoveryRadar(
            candidates,
            emptyAffinities,
            emptyScores,
            emptyScores,
            excludedIdentityKeys: dailyIdentityKeys,
            excludedMusicalKeys: dailyMusicalKeys,
            maxPerArtist: 1,
            maxPerAlbum: 1,
            limit: limit,
            excludedBaseSongKeys: dailyBaseSongKeys);

        return (dailyMix, discovery);
    }

    internal static List<YouTubeCatalogTrack> SelectDailyMix(
        IReadOnlyList<YouTubeCatalogTrack> candidates,
        IReadOnlyDictionary<string, TrackAffinity> affinities,
        IReadOnlyDictionary<string, double> artistScores,
        IReadOnlyDictionary<string, double> albumScores,
        int maxPerArtist = 2,
        int maxPerAlbum = 2,
        int limit = 12,
        IReadOnlyDictionary<string, UserRecommendationExposure>? exposures = null,
        DateTime? nowUtc = null)
    {
        var effectiveNow = nowUtc ?? DateTime.UtcNow;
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

            if (HasDistinctAlbum(track)
                && albumScores.TryGetValue(BuildAlbumDiversityKey(track), out var alScore))
                contentScore += alScore * 0.5;

            var personalScore = affinity?.Score ?? 0.0;
            UserRecommendationExposure? exposure = null;
            exposures?.TryGetValue(BuildTrackIdentityKey(track), out exposure);
            var exposurePenalty = CalculateExposurePenalty(
                exposure,
                effectiveNow,
                isDiscovery: false,
                isLiked: affinity?.IsLiked == true);

            scored.Add((track, personalScore + contentScore - exposurePenalty));
        }

        return ApplyDiversitySelection(
            scored.OrderByDescending(x => x.FinalScore).Select(x => x.Track),
            excludedIdentityKeys: null,
            excludedMusicalKeys: null,
            excludedBaseSongKeys: null,
            maxPerArtist: maxPerArtist,
            maxPerAlbum: maxPerAlbum,
            limit: limit);
    }

    internal const double RadarTagRelevanceWeight = 0.35;
    internal const double RadarListenBrainzMatchWeight = 0.25;
    internal const double RadarNoveltyWeight = 0.25;
    internal const double RadarSpecificityWeight = 0.15;
    internal const double RadarQualityScale = 10.0;
    private const double RadarNeutralTagRelevance = 0.5;
    private static readonly double Log2TagCountDenominator = Math.Log2(11.0);

    internal static double ComputeListenBrainzMatchScore(double percent, int tagCount)
    {
        var percentNormalized = double.IsFinite(percent)
            ? Math.Clamp(percent / 100.0, 0.0, 1.0)
            : 0.0;
        var tagCountNormalized = Math.Clamp(
            Math.Log2(1.0 + Math.Max(0, tagCount)) / Log2TagCountDenominator,
            0.0,
            1.0);
        return (0.75 * percentNormalized) + (0.25 * tagCountNormalized);
    }

    internal static double ComputeRadarNoveltyScore(TrackAffinity? affinity, double artistScore)
    {
        if (affinity?.IsLiked == true)
            return 0.0;

        var safeArtistScore = double.IsFinite(artistScore) ? artistScore : 0.0;
        if (safeArtistScore >= 8.0 || (affinity is not null && affinity.Score >= 5.0))
            return 0.2;

        if (safeArtistScore > 0.0)
            return 0.6;

        return 1.0;
    }

    internal static double ComputeRadarTagRelevance(
        string? sourceTag,
        IReadOnlyDictionary<string, double> tagScoresByName,
        double maxTagScore)
    {
        if (tagScoresByName.Count == 0 || !double.IsFinite(maxTagScore) || maxTagScore <= 0.0)
            return RadarNeutralTagRelevance;

        var normalizedTag = sourceTag?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedTag) || !tagScoresByName.TryGetValue(normalizedTag, out var tagScore))
            return RadarNeutralTagRelevance;

        if (!double.IsFinite(tagScore) || tagScore <= 0.0)
            return 0.0;

        // Com uma única tag válida (tagScore == maxTagScore), o resultado é 1.0 (determinístico).
        return Math.Clamp(tagScore / maxTagScore, 0.0, 1.0);
    }

    internal static List<YouTubeCatalogTrack> RankDiscoveryRadarCandidates(
        IReadOnlyList<DiscoveryRadarCandidate> candidates,
        IReadOnlyList<DiscoveryRadarWeightedTag> selectedTags,
        IReadOnlyDictionary<string, TrackAffinity> affinities,
        IReadOnlyDictionary<string, double> artistScores,
        IReadOnlySet<string>? excludedIdentityKeys = null,
        IReadOnlySet<string>? excludedMusicalKeys = null,
        IReadOnlySet<string>? excludedBaseSongKeys = null,
        int maxPerArtist = DiscoveryRadarService.MaxPerArtist,
        int maxPerAlbum = DiscoveryRadarService.MaxPerAlbum,
        int maxPerTag = DiscoveryRadarService.MaxPerTag,
        int limit = DiscoveryRadarService.DefaultLimit,
        IReadOnlyDictionary<string, UserRecommendationExposure>? exposures = null,
        DateTime? nowUtc = null)
    {
        var effectiveNow = nowUtc ?? DateTime.UtcNow;

        var tagScoresByName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var maxTagScore = 0.0;
        if (selectedTags is { Count: > 0 })
        {
            foreach (var weightedTag in selectedTags)
            {
                var normalized = weightedTag.Tag?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(normalized) || !double.IsFinite(weightedTag.Score) || weightedTag.Score <= 0.0)
                    continue;

                tagScoresByName[normalized] = weightedTag.Score;
                if (weightedTag.Score > maxTagScore)
                    maxTagScore = weightedTag.Score;
            }
        }

        var trackTagsByIdentity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scored = new List<(YouTubeCatalogTrack Track, double FinalScore, string RecordingMbid, string IdentityKey)>(candidates.Count);

        foreach (var candidate in candidates)
        {
            var track = candidate.Track;
            if (IsNoiseTrack(track))
                continue;

            var identityKey = BuildTrackIdentityKey(track);
            var musicalKey = BuildMusicalIdentityKey(track);
            var baseSongKey = BuildBaseSongIdentityKey(track);

            if (excludedIdentityKeys is not null && excludedIdentityKeys.Contains(identityKey))
                continue;
            if (excludedMusicalKeys is not null && excludedMusicalKeys.Contains(musicalKey))
                continue;
            if (excludedBaseSongKeys is not null && excludedBaseSongKeys.Contains(baseSongKey))
                continue;

            var canonicalKey = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            affinities.TryGetValue(canonicalKey, out var affinity);
            if (affinity is not null && affinity.MostlySkippedEarly && !affinity.IsLiked)
                continue;

            artistScores.TryGetValue(track.Artist, out var artistScore);

            var tagRelevance = ComputeRadarTagRelevance(candidate.SourceTag, tagScoresByName, maxTagScore);
            var lbMatch = ComputeListenBrainzMatchScore(candidate.Percent, candidate.TagCount);
            var novelty = ComputeRadarNoveltyScore(affinity, artistScore);
            var specificity = DiscoveryRadarTagSelector.IsBroadGenericTag(candidate.SourceTag)
                ? DiscoveryRadarTagSelector.BroadTagWeightMultiplier
                : 1.0;

            var baseQuality =
                (RadarTagRelevanceWeight * tagRelevance)
                + (RadarListenBrainzMatchWeight * lbMatch)
                + (RadarNoveltyWeight * novelty)
                + (RadarSpecificityWeight * specificity);

            UserRecommendationExposure? exposure = null;
            exposures?.TryGetValue(identityKey, out exposure);
            var exposurePenalty = CalculateExposurePenalty(
                exposure,
                effectiveNow,
                isDiscovery: true,
                isLiked: affinity?.IsLiked == true);

            var finalScore = (baseQuality * RadarQualityScale) - exposurePenalty;
            if (!string.IsNullOrWhiteSpace(candidate.SourceTag))
                trackTagsByIdentity.TryAdd(identityKey, candidate.SourceTag);

            scored.Add((track, finalScore, candidate.RecordingMbid ?? string.Empty, identityKey));
        }

        var orderedTracks = scored
            .OrderByDescending(x => x.FinalScore)
            .ThenBy(x => x.RecordingMbid, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.IdentityKey, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Track);

        return ApplyDiversitySelection(
            orderedTracks,
            excludedIdentityKeys: excludedIdentityKeys,
            excludedMusicalKeys: excludedMusicalKeys,
            excludedBaseSongKeys: excludedBaseSongKeys,
            maxPerArtist: maxPerArtist,
            maxPerAlbum: maxPerAlbum,
            limit: limit,
            trackTagsByIdentity: trackTagsByIdentity,
            maxPerTag: maxPerTag);
    }

    internal static List<YouTubeCatalogTrack> SelectDiscoveryRadar(
        IReadOnlyList<YouTubeCatalogTrack> candidates,
        IReadOnlyDictionary<string, TrackAffinity> affinities,
        IReadOnlyDictionary<string, double> artistScores,
        IReadOnlyDictionary<string, double> albumScores,
        IReadOnlySet<string>? excludedIdentityKeys = null,
        int maxPerArtist = 1,
        int maxPerAlbum = 1,
        int limit = 12,
        IReadOnlyDictionary<string, UserRecommendationExposure>? exposures = null,
        DateTime? nowUtc = null,
        IReadOnlySet<string>? excludedMusicalKeys = null,
        IReadOnlySet<string>? excludedBaseSongKeys = null,
        IReadOnlyDictionary<string, string>? trackTagsByIdentity = null,
        int? maxPerTag = null)
    {
        var effectiveNow = nowUtc ?? DateTime.UtcNow;
        var scored = new List<(YouTubeCatalogTrack Track, double FinalScore)>();

        foreach (var track in candidates)
        {
            if (IsNoiseTrack(track))
                continue;

            var identityKey = BuildTrackIdentityKey(track);
            var musicalKey = BuildMusicalIdentityKey(track);
            var baseSongKey = BuildBaseSongIdentityKey(track);
            if (excludedIdentityKeys is not null && excludedIdentityKeys.Contains(identityKey))
                continue;
            if (excludedMusicalKeys is not null && excludedMusicalKeys.Contains(musicalKey))
                continue;
            if (excludedBaseSongKeys is not null && excludedBaseSongKeys.Contains(baseSongKey))
                continue;

            var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            affinities.TryGetValue(key, out var affinity);

            if (affinity is not null && affinity.MostlySkippedEarly && !affinity.IsLiked)
                continue;

            artistScores.TryGetValue(track.Artist, out var aScore);
            var alScore = 0.0;
            if (HasDistinctAlbum(track))
                albumScores.TryGetValue(BuildAlbumDiversityKey(track), out alScore);

            // Artistas desconhecidos recebem bônus de exploração; artistas muito escutados são penalizados.
            var artistExplorationScore = aScore <= 0.0
                ? 6.0
                : aScore < 8.0
                    ? 2.0 + (aScore * 0.15)
                    : -Math.Min(aScore * 0.5, 6.0);

            var personalScore = affinity?.Score ?? 0.0;
            // Faixas já curtidas ou muito reproduzidas perdem prioridade no Radar (sem banimento permanente).
            var noveltyScore = affinity is null || personalScore <= 0.0
                ? 5.0
                : affinity.IsLiked
                    ? -4.0
                    : personalScore >= 5.0
                        ? -2.5
                        : 1.5;

            UserRecommendationExposure? exposure = null;
            exposures?.TryGetValue(identityKey, out exposure);
            var exposurePenalty = CalculateExposurePenalty(
                exposure,
                effectiveNow,
                isDiscovery: true,
                isLiked: affinity?.IsLiked == true);

            var albumAffinityBridge = aScore > 0.0 && aScore < 8.0 ? alScore * 0.15 : 0.0;
            var finalScore = artistExplorationScore + noveltyScore + albumAffinityBridge - exposurePenalty;

            scored.Add((track, finalScore));
        }

        return ApplyDiversitySelection(
            scored.OrderByDescending(x => x.FinalScore).Select(x => x.Track),
            excludedIdentityKeys: excludedIdentityKeys,
            excludedMusicalKeys: excludedMusicalKeys,
            excludedBaseSongKeys: excludedBaseSongKeys,
            maxPerArtist: maxPerArtist,
            maxPerAlbum: maxPerAlbum,
            limit: limit,
            trackTagsByIdentity: trackTagsByIdentity,
            maxPerTag: maxPerTag);
    }

    private static List<YouTubeCatalogTrack> ApplyDiversitySelection(
        IEnumerable<YouTubeCatalogTrack> orderedCandidates,
        IReadOnlySet<string>? excludedIdentityKeys,
        IReadOnlySet<string>? excludedMusicalKeys,
        IReadOnlySet<string>? excludedBaseSongKeys,
        int maxPerArtist,
        int maxPerAlbum,
        int limit,
        IReadOnlyDictionary<string, string>? trackTagsByIdentity = null,
        int? maxPerTag = null)
    {
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var albumCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedMusicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedBaseSongKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selected = new List<YouTubeCatalogTrack>();

        foreach (var track in orderedCandidates)
        {
            var identityKey = BuildTrackIdentityKey(track);
            var musicalKey = BuildMusicalIdentityKey(track);
            var baseSongKey = BuildBaseSongIdentityKey(track);
            if (excludedIdentityKeys is not null && excludedIdentityKeys.Contains(identityKey))
                continue;
            if (excludedMusicalKeys is not null && excludedMusicalKeys.Contains(musicalKey))
                continue;
            if (excludedBaseSongKeys is not null && excludedBaseSongKeys.Contains(baseSongKey))
                continue;
            if (!selectedIds.Add(identityKey))
                continue;
            if (!selectedMusicalKeys.Add(musicalKey))
                continue;
            if (!selectedBaseSongKeys.Add(baseSongKey))
                continue;

            var artistKey = BuildCanonicalArtistKey(track.Artist);
            if (string.IsNullOrWhiteSpace(artistKey))
                artistKey = track.Artist.Trim();
            artistCounts.TryGetValue(artistKey, out var artistCount);
            if (artistCount >= maxPerArtist)
                continue;

            string? albumKey = null;
            if (HasDistinctAlbum(track))
            {
                albumKey = BuildAlbumDiversityKey(track);
                albumCounts.TryGetValue(albumKey, out var albumCount);
                if (albumCount >= maxPerAlbum)
                    continue;
            }

            string? tagKey = null;
            if (maxPerTag is > 0
                && trackTagsByIdentity is not null
                && trackTagsByIdentity.TryGetValue(identityKey, out var resolvedTag)
                && !string.IsNullOrWhiteSpace(resolvedTag))
            {
                tagKey = resolvedTag.Trim().ToLowerInvariant();
                if (tagCounts.GetValueOrDefault(tagKey) >= maxPerTag.Value)
                    continue;
            }

            artistCounts[artistKey] = artistCount + 1;
            if (albumKey is not null)
                albumCounts[albumKey] = albumCounts.GetValueOrDefault(albumKey) + 1;
            if (tagKey is not null)
                tagCounts[tagKey] = tagCounts.GetValueOrDefault(tagKey) + 1;

            selected.Add(track);
            if (selected.Count >= limit)
                break;
        }

        return selected;
    }

    private static bool HasDistinctAlbum(YouTubeCatalogTrack track) =>
        !string.IsNullOrWhiteSpace(track.Album)
        && !track.Album.Equals("YouTube", StringComparison.OrdinalIgnoreCase)
        && !track.Album.Equals(track.Title, StringComparison.OrdinalIgnoreCase);

    private static string BuildAlbumDiversityKey(YouTubeCatalogTrack track) =>
        $"{track.Artist.Trim()}::{track.Album.Trim()}";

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
        var seedBaseSongKey = BuildBaseSongIdentityKey(seed);
        var inputCandidates = candidates.ToArray();
        var validCandidates = inputCandidates
            .Where(candidate => candidate.Track is not null
                && !string.IsNullOrWhiteSpace(candidate.Track.ExternalId)
                && !string.IsNullOrWhiteSpace(candidate.Track.Title)
                && YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title) != seedKey
                && BuildBaseSongIdentityKey(candidate.Track) != seedBaseSongKey)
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
                var artistKey = BuildCanonicalArtistKey(candidate.Track.Artist);
                var hasSignal = trackAffinity.TryGetValue(trackKey, out var sig);
                var isSkippedTrack = hasSignal && sig.MostlySkippedEarly;
                // A preferência pessoal entra apenas como desempate secundário limitado,
                // para nunca substituir a relevância musical da faixa inicial (seed).
                var rawPersonal = (hasSignal ? sig.Score : 0.0)
                    + (artistAffinity.TryGetValue(artistKey, out var aScore) ? Math.Clamp(aScore, -4.0, 6.0) : 0.0)
                    + (playlistTrackKeys is not null && playlistTrackKeys.Contains(trackKey) ? 1.5 : 0.0);
                var boundedPersonal = Math.Clamp(rawPersonal, -2.0, 2.5);
                return (candidate, index, isSkippedTrack, personalScore: boundedPersonal);
            })
            .Where(item => !item.isSkippedTrack)
            .OrderByDescending(item => item.candidate.Source)
            .ThenByDescending(item => item.personalScore)
            .ThenBy(item => item.index)
            .Select(item => item.candidate)
            .ToList();

        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seenBaseSongKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPublicationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var eligible = new List<TrackRadioDiscoveryCandidate>();
        foreach (var candidate in ordered)
        {
            var pubKey = BuildTrackIdentityKey(candidate.Track);
            var baseSongKey = BuildBaseSongIdentityKey(candidate.Track);
            if (!seenPublicationKeys.Add(pubKey)) continue;
            if (!seenBaseSongKeys.Add(baseSongKey)) continue;

            var artistKey = BuildCanonicalArtistKey(candidate.Track.Artist);
            artistCounts.TryGetValue(artistKey, out var count);
            if (count >= 2) continue;
            artistCounts[artistKey] = count + 1;
            eligible.Add(candidate);
        }

        // Intercala artistas para evitar faixas consecutivas do mesmo artista quando houver variedade.
        var result = new List<TrackRadioDiscoveryCandidate>(eligible.Count);
        var remaining = new List<TrackRadioDiscoveryCandidate>(eligible);
        string? lastArtistKey = null;
        while (remaining.Count > 0)
        {
            var pickIndex = remaining.FindIndex(c =>
                !string.Equals(BuildCanonicalArtistKey(c.Track.Artist), lastArtistKey, StringComparison.OrdinalIgnoreCase));
            if (pickIndex < 0) pickIndex = 0;
            var picked = remaining[pickIndex];
            remaining.RemoveAt(pickIndex);
            result.Add(picked);
            lastArtistKey = BuildCanonicalArtistKey(picked.Track.Artist);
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

    internal static void ApplyLikedAlbumAffinities(
        IReadOnlyList<LikedAlbum> likedAlbums,
        IDictionary<string, double> artistScores,
        IDictionary<string, double> albumScores)
    {
        if (likedAlbums.Count == 0)
            return;

        var seenAlbumRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAlbumKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var album in likedAlbums)
        {
            var artist = album.Artist?.Trim() ?? string.Empty;
            var title = album.Title?.Trim() ?? string.Empty;
            var provider = album.Provider?.Trim().ToLowerInvariant() ?? string.Empty;
            var externalId = album.ExternalId?.Trim() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(externalId))
            {
                if (!seenAlbumRefs.Add($"{provider}:{externalId}"))
                    continue;
            }

            if (string.IsNullOrWhiteSpace(artist) || artist.Equals("Artista", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrWhiteSpace(title) && !title.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
            {
                var albumKey = $"{artist}::{title}";
                if (!seenAlbumKeys.Add(albumKey))
                    continue;

                AddScore(albumScores, albumKey, LikedAlbumScore);
                AddScore(artistScores, artist, LikedAlbumScore * 0.75);
            }
            else
            {
                AddScore(artistScores, artist, LikedAlbumScore * 0.75);
            }
        }
    }

    private static void AddScore(IDictionary<string, double> map, string key, double delta)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        map[key] = map.TryGetValue(key, out var current) ? current + delta : delta;
    }
}
