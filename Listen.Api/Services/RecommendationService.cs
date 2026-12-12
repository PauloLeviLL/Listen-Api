using System.Collections.Concurrent;
using System.Diagnostics;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Performance;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Services;

public sealed class RecommendationService(
    ListenDbContext db,
    YouTubeProvider youtube,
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

    private static readonly SemaphoreSlim AlbumSeedSemaphore = new(4, 4);
    private static long _albumSeedWaiters;

    private async Task WaitForAlbumSeedGateAsync(CancellationToken ct)
    {
        var queued = Interlocked.Increment(ref _albumSeedWaiters);
        var timer = Stopwatch.StartNew();
        try
        {
            await AlbumSeedSemaphore.WaitAsync(ct);
            timer.Stop();
            logger.LogInformation("Perf.ProviderGate correlation_id={CorrelationId} gate=recommendation_album_seed wait_ms={WaitMs:F1} queued={Queued} available={Available}",
                PerformanceCorrelation.CurrentId, timer.Elapsed.TotalMilliseconds, queued, AlbumSeedSemaphore.CurrentCount);
        }
        catch (OperationCanceledException)
        {
            timer.Stop();
            logger.LogInformation("Perf.ProviderGate correlation_id={CorrelationId} gate=recommendation_album_seed outcome=cancelled wait_ms={WaitMs:F1} queued={Queued}",
                PerformanceCorrelation.CurrentId, timer.Elapsed.TotalMilliseconds, queued);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _albumSeedWaiters);
        }
    }

    private static string UserVersionCacheKey(Guid userId) => $"recs:ver:{userId}";

    private long GetUserCacheVersion(Guid userId) =>
        cache.TryGetValue(UserVersionCacheKey(userId), out long ver) ? ver : 1L;

    public void InvalidateUserRecommendations(Guid userId)
    {
        var nextVersion = GetUserCacheVersion(userId) + 1;
        cache.Set(UserVersionCacheKey(userId), nextVersion, TimeSpan.FromHours(6));
    }

    public async Task<RecommendationsResponse> BuildRecommendationsAsync(
        Guid userId,
        string baseUrl,
        CancellationToken ct = default)
    {
        var requestTimer = Stopwatch.StartNew();
        var version = GetUserCacheVersion(userId);
        var cacheKey = $"recs:v9:{userId}:v{version}:{baseUrl}";
        if (cache.TryGetValue(cacheKey, out RecommendationsResponse? cached) && cached is not null)
        {
            logger.LogInformation("Perf.Cache correlation_id={CorrelationId} outcome=hit category=recommendations albums={AlbumCount}", PerformanceCorrelation.CurrentId, cached.Albums.Count);
            logger.LogInformation("Perf.HomeAlbums correlation_id={CorrelationId} outcome=cache_hit requested={Requested} received={Received} duration_ms={DurationMs:F1}",
                PerformanceCorrelation.CurrentId, 12, cached.Albums.Count, requestTimer.Elapsed.TotalMilliseconds);
            return cached;
        }
        logger.LogInformation("Perf.Cache correlation_id={CorrelationId} outcome=miss category=recommendations", PerformanceCorrelation.CurrentId);

        var nowUtc = DateTime.UtcNow;

        var trendingTask = youtube.SearchAsync(
            "top hits brasil oficial topic",
            baseUrl,
            limit: 30,
            officialOnly: true,
            ct);

        var signals = await db.UserTrackSignals
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.LastInteractedAtUtc)
            .Take(250)
            .ToListAsync(ct);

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
            .Take(120)
            .ToListAsync(ct);

        var trendingRaw = await trendingTask;
        var officialTrending = SanitizeTracks(trendingRaw);

        if (signals.Count == 0 && playlistTracks.Count == 0)
        {
            var coldSeed = await FetchCandidatePoolAsync(recentSearches, [], baseUrl, ct);
            var coldCombined = MergeAndDeduplicate([.. officialTrending, .. coldSeed]);
            var coldAlbums = await BuildRecommendedAlbumsAsync(
                coldCombined,
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                [],
                baseUrl,
                limit: 12,
                ct);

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
            );

            cache.Set(cacheKey, coldPayload, TimeSpan.FromMinutes(coldAlbums.Count == 0 ? 0.5 : 10));
            logger.LogInformation("Perf.HomeAlbums correlation_id={CorrelationId} outcome=completed requested={Requested} received={Received} duration_ms={DurationMs:F1}",
                PerformanceCorrelation.CurrentId, 12, coldAlbums.Count, requestTimer.Elapsed.TotalMilliseconds);
            return coldPayload;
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
                $"{baseUrl}/api/catalog/stream/{s.ExternalId}"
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
                $"{baseUrl}/api/catalog/stream/{pt.ExternalId}"
            );

            if (IsNoiseTrack(track))
                continue;

            AddScore(artistScores, track.Artist, 3.0);
            var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            if (!trackAffinities.ContainsKey(key))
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
        }

        var topArtists = artistScores
            .OrderByDescending(kv => kv.Value)
            .Take(5)
            .Select(kv => kv.Key)
            .ToList();

        var candidatePool = await FetchCandidatePoolAsync(recentSearches, topArtists, baseUrl, ct);
        var allCandidates = MergeAndDeduplicate([
            .. trackAffinities.Values
                .Where(a => a.Score > 0)
                .OrderByDescending(a => a.Score)
                .Select(a => a.Track),
            .. candidatePool,
            .. officialTrending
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

        var albums = await BuildRecommendedAlbumsAsync(
            allCandidates,
            albumScores,
            topArtists,
            baseUrl,
            limit: 12,
            ct);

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
        );

        cache.Set(cacheKey, payload, TimeSpan.FromMinutes(albums.Count == 0 ? 0.5 : 10));
        logger.LogInformation("Perf.HomeAlbums correlation_id={CorrelationId} outcome=completed requested={Requested} received={Received} duration_ms={DurationMs:F1}",
            PerformanceCorrelation.CurrentId, 12, albums.Count, requestTimer.Elapsed.TotalMilliseconds);
        return payload;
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

        var signal = await GetOrCreateSignalAsync(userId, track, ct);
        signal.IsLiked = isLiked;
        signal.LastInteractedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        InvalidateUserRecommendations(userId);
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
            .Select(q => youtube.SearchAsync(q, baseUrl, limit: 12, officialOnly: true, ct));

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

    private async Task<List<RecommendedAlbumResponse>> BuildRecommendedAlbumsAsync(
        IReadOnlyList<YouTubeCatalogTrack> tracks,
        Dictionary<string, double> albumScores,
        IReadOnlyList<string> topArtists,
        string baseUrl,
        int limit,
        CancellationToken ct)
    {
        var groupedSeeds = tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.Album)
                        && !t.Album.Equals("YouTube", StringComparison.OrdinalIgnoreCase)
                        && !t.Album.Equals(t.Title, StringComparison.OrdinalIgnoreCase))
            .GroupBy(t => $"{t.Artist.Trim()}::{t.Album.Trim()}", StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                albumScores.TryGetValue(g.Key, out var score);
                return new
                {
                    Key = $"{first.Artist.Trim()}::{first.Album.Trim()}",
                    Score = score + (g.Count() * 0.8),
                    Artist = first.Artist.Trim(),
                    AlbumTitle = first.Album.Trim(),
                    ArtworkUrl = first.ArtworkUrl,
                    SeedTracks = g.ToList()
                };
            })
            .OrderByDescending(x => x.Score)
            .Take(limit)
            .ToList();

        var existingKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        var resolvedSeedTasks = groupedSeeds.Select(async seed =>
        {
            if (!existingKeys.TryAdd(seed.Key, 0))
                return null;

            await WaitForAlbumSeedGateAsync(ct);
            try
            {
                var resolutionTimer = Stopwatch.StartNew();
                YouTubeAlbumSearchResult? fullAlbum = null;
                try
                {
                    fullAlbum = await youtube.FindAlbumAsync(
                        seed.Artist,
                        seed.AlbumTitle,
                        baseUrl,
                        maxTracks: 60,
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        "Perf.AlbumResolution correlation_id={CorrelationId} source=recommendation_seed outcome=failed duration_ms={DurationMs:F1} error={ErrorType}",
                        PerformanceCorrelation.CurrentId, resolutionTimer.Elapsed.TotalMilliseconds, ex.GetType().Name);
                }
                finally
                {
                    resolutionTimer.Stop();
                }

                var finalTracks = fullAlbum is not null && fullAlbum.Tracks.Count > 0
                    ? fullAlbum.Tracks
                    : seed.SeedTracks;

                var finalTitle = fullAlbum?.AlbumTitle ?? seed.AlbumTitle;
                var finalArtist = fullAlbum?.Artist ?? seed.Artist;
                var finalArt = !string.IsNullOrWhiteSpace(fullAlbum?.ArtworkUrl)
                    ? fullAlbum.ArtworkUrl
                    : seed.ArtworkUrl;

                return new RecommendedAlbumResponse(
                    $"rec-album-{Math.Abs(seed.Key.GetHashCode())}",
                    finalTitle,
                    finalArtist,
                    finalArt,
                    finalTracks.Count,
                    finalTracks
                );
            }
            finally
            {
                AlbumSeedSemaphore.Release();
            }
        });

        var resolvedSeeds = await Task.WhenAll(resolvedSeedTasks);
        var resolvedAlbums = resolvedSeeds
            .Where(a => a is not null)
            .Cast<RecommendedAlbumResponse>()
            .Take(limit)
            .ToList();

        if (resolvedAlbums.Count >= limit)
            return resolvedAlbums;

        var seedArtists = topArtists.Count > 0
            ? topArtists.Take(4).ToList()
            : tracks
                .Select(t => t.Artist.Trim())
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

        var artistAlbumResults = await Task.WhenAll(
            seedArtists.Select(async artist =>
            {
                try
                {
                    return await youtube.SearchAlbumsAsync(
                        $"{artist} album",
                        requiredArtist: artist,
                        baseUrl,
                        limit: 6,
                        maxTracksPerAlbum: 60,
                        ct);
                }
                catch
                {
                    return (IReadOnlyList<YouTubeAlbumSearchResult>)[];
                }
            }));

        foreach (var found in artistAlbumResults)
        {
            if (resolvedAlbums.Count >= limit)
                break;

            foreach (var al in found)
            {
                if (resolvedAlbums.Count >= limit)
                    break;

                var key = $"{al.Artist}::{al.AlbumTitle}";
                if (existingKeys.TryAdd(key, 0))
                {
                    resolvedAlbums.Add(new RecommendedAlbumResponse(
                        $"rec-album-{Math.Abs(key.GetHashCode())}",
                        al.AlbumTitle,
                        al.Artist,
                        al.ArtworkUrl,
                        al.Tracks.Count,
                        al.Tracks
                    ));
                }
            }
        }

        return resolvedAlbums;
    }

    private static List<YouTubeCatalogTrack> SanitizeTracks(IEnumerable<YouTubeCatalogTrack> raw) =>
        raw.Where(t => !IsNoiseTrack(t)).ToList();

    private static List<YouTubeCatalogTrack> MergeAndDeduplicate(IEnumerable<YouTubeCatalogTrack> tracks)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<YouTubeCatalogTrack>();

        foreach (var t in tracks)
        {
            if (string.IsNullOrWhiteSpace(t.ExternalId) || string.IsNullOrWhiteSpace(t.Title))
                continue;

            var key = YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title);
            if (seen.Add(key))
                list.Add(t);
        }

        return list;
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
