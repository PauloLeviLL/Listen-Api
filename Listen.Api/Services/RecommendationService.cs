using System.Text.RegularExpressions;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Services;

public sealed class RecommendationService(
    ListenDbContext db,
    YouTubeProvider youtube,
    IMemoryCache cache)
{
    private static readonly string[] SlopMarkers =
    [
        "mix",
        "playlist",
        "compilation",
        "megamix",
        "full album",
        "álbum completo",
        "horas",
        "hour",
        "karaoke",
        "instrumental",
        "slowed",
        "sped up",
        "8d audio",
        "nightcore",
        "react",
        "reaction",
        "tutorial",
        "cover de",
        "ai cover"
    ];

    private static readonly HashSet<string> StopWords =
    [
        "the", "and", "for", "with", "from", "official", "audio", "video", "lyric", "lyrics",
        "feat", "ft", "ao", "vivo", "com", "para", "uma", "um", "dos", "das", "que", "por", "em"
    ];

    public async Task RecordEventAsync(
        Guid userId,
        RecordListeningEventRequest req,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Track.ExternalId) || req.Track.Provider == "local")
            return;

        var signal = await db.UserTrackSignals.FirstOrDefaultAsync(
            s => s.UserId == userId && s.Provider == req.Track.Provider && s.ExternalId == req.Track.ExternalId,
            ct);

        var listened = Math.Max(0, req.ListenedSeconds);
        var total = Math.Max(req.TotalSeconds, req.Track.DurationSeconds);
        var finished = req.Completed || (total > 0 && listened >= total * 0.8);
        var skippedEarly = !finished && (req.SkippedEarly || (listened > 0 && listened < 30));

        if (signal is null)
        {
            signal = new UserTrackSignal
            {
                UserId = userId,
                Provider = req.Track.Provider,
                ExternalId = req.Track.ExternalId,
                Title = req.Track.Title,
                Artist = req.Track.Artist,
                Album = req.Track.Album,
                DurationSeconds = total,
                ArtworkUrl = req.Track.ArtworkUrl,
                PlayCount = 1,
                CompletedCount = finished ? 1 : 0,
                EarlySkipCount = skippedEarly ? 1 : 0,
                TotalListenedSeconds = listened,
                LastInteractedAtUtc = DateTime.UtcNow
            };
            db.UserTrackSignals.Add(signal);
        }
        else
        {
            signal.Title = req.Track.Title;
            signal.Artist = req.Track.Artist;
            signal.Album = req.Track.Album;
            if (total > 0) signal.DurationSeconds = total;
            if (!string.IsNullOrWhiteSpace(req.Track.ArtworkUrl)) signal.ArtworkUrl = req.Track.ArtworkUrl;
            signal.PlayCount += 1;
            if (finished) signal.CompletedCount += 1;
            if (skippedEarly) signal.EarlySkipCount += 1;
            signal.TotalListenedSeconds += listened;
            signal.LastInteractedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        cache.Remove($"recs:{userId}");
    }

    public async Task SyncLikeSignalAsync(
        Guid userId,
        YouTubeCatalogTrack track,
        bool isLiked,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.ExternalId) || track.Provider == "local")
            return;

        var signal = await db.UserTrackSignals.FirstOrDefaultAsync(
            s => s.UserId == userId && s.Provider == track.Provider && s.ExternalId == track.ExternalId,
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
                IsLiked = isLiked,
                LastInteractedAtUtc = DateTime.UtcNow
            };
            db.UserTrackSignals.Add(signal);
        }
        else
        {
            signal.IsLiked = isLiked;
            signal.LastInteractedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        cache.Remove($"recs:{userId}");
    }

    public async Task SyncPlaylistAddSignalAsync(
        Guid userId,
        YouTubeCatalogTrack track,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.ExternalId) || track.Provider == "local")
            return;

        var signal = await db.UserTrackSignals.FirstOrDefaultAsync(
            s => s.UserId == userId && s.Provider == track.Provider && s.ExternalId == track.ExternalId,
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
                PlaylistAddCount = 1,
                LastInteractedAtUtc = DateTime.UtcNow
            };
            db.UserTrackSignals.Add(signal);
        }
        else
        {
            signal.PlaylistAddCount += 1;
            signal.LastInteractedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        cache.Remove($"recs:{userId}");
    }

    public async Task RecordSearchQueryAsync(Guid userId, string query, CancellationToken ct = default)
    {
        var normalized = query.Trim().ToLowerInvariant();
        if (normalized.Length < 2) return;

        var existing = await db.UserSearchLogs.FirstOrDefaultAsync(
            l => l.UserId == userId && l.Query == normalized,
            ct);

        if (existing is null)
        {
            db.UserSearchLogs.Add(new UserSearchLog
            {
                UserId = userId,
                Query = normalized,
                SearchCount = 1,
                SearchedAtUtc = DateTime.UtcNow
            });
        }
        else
        {
            existing.SearchCount += 1;
            existing.SearchedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<RecommendationsResponse> BuildRecommendationsAsync(
        Guid userId,
        string baseUrl,
        CancellationToken ct = default)
    {
        var cacheKey = $"recs:{userId}";
        if (cache.TryGetValue(cacheKey, out RecommendationsResponse? cached) && cached is not null)
            return cached;

        var signals = await db.UserTrackSignals
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .ToListAsync(ct);

        var searches = await db.UserSearchLogs
            .AsNoTracking()
            .Where(l => l.UserId == userId)
            .OrderByDescending(l => l.SearchedAtUtc)
            .Take(8)
            .ToListAsync(ct);

        var playlistNames = await db.Playlists
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => p.Name)
            .ToListAsync(ct);

        var scoredSignals = signals
            .Select(s => new
            {
                Signal = s,
                Affinity = ComputeSignalAffinity(s)
            })
            .ToList();

        var knownKeys = signals
            .Select(s => $"{s.Provider}:{s.ExternalId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var earlySkippedKeys = signals
            .Where(s => !s.IsLiked && s.EarlySkipCount >= 2 && s.CompletedCount == 0)
            .Select(s => $"{s.Provider}:{s.ExternalId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var artistScores = scoredSignals
            .GroupBy(x => x.Signal.Artist.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => !string.IsNullOrWhiteSpace(g.Key))
            .ToDictionary(
                g => g.Key,
                g => g.Sum(x => x.Affinity),
                StringComparer.OrdinalIgnoreCase);

        var topArtists = artistScores
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Take(4)
            .Select(kv => kv.Key)
            .ToList();

        var nlpKeywords = ExtractNlpKeywords(
            scoredSignals.Where(x => x.Affinity > 10).Select(x => x.Signal.Title),
            playlistNames);

        var discoveryQueries = new List<string>();
        foreach (var artist in topArtists.Take(2))
            discoveryQueries.Add($"{artist} music official audio");

        if (nlpKeywords.Count > 0)
            discoveryQueries.Add($"{string.Join(' ', nlpKeywords.Take(2))} musica");

        foreach (var log in searches.Take(2))
            discoveryQueries.Add(log.Query);

        if (discoveryQueries.Count == 0)
        {
            discoveryQueries.Add("mpb indie rock pop hits");
            discoveryQueries.Add("eletronica lofi synthwave hits");
        }

        // Filtragem colaborativa simples entre usuários com interseção de faixas positivas
        var userPositiveIds = signals
            .Where(s => s.IsLiked || s.CompletedCount > 0 || s.PlaylistAddCount > 0)
            .Select(s => s.ExternalId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var collaborativeTracks = new List<YouTubeCatalogTrack>();
        if (userPositiveIds.Count > 0)
        {
            var otherSignals = await db.UserTrackSignals
                .AsNoTracking()
                .Where(s => s.UserId != userId && (s.IsLiked || s.CompletedCount > 0))
                .ToListAsync(ct);

            var neighbors = otherSignals
                .GroupBy(s => s.UserId)
                .Select(g =>
                {
                    var otherIds = g.Select(x => x.ExternalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var overlap = otherIds.Count(id => userPositiveIds.Contains(id));
                    var union = otherIds.Union(userPositiveIds).Count();
                    var jaccard = union == 0 ? 0.0 : (double)overlap / union;
                    return new { UserId = g.Key, Jaccard = jaccard, Items = g.ToList() };
                })
                .Where(n => n.Jaccard > 0)
                .OrderByDescending(n => n.Jaccard)
                .Take(5)
                .ToList();

            collaborativeTracks = neighbors
                .SelectMany(n => n.Items)
                .Where(item => !knownKeys.Contains($"{item.Provider}:{item.ExternalId}"))
                .Where(item => !IsSlop(item.Title, item.DurationSeconds))
                .DistinctBy(item => $"{item.Provider}:{item.ExternalId}")
                .Take(10)
                .Select(item => new YouTubeCatalogTrack(
                    item.Provider,
                    item.ExternalId,
                    item.Title,
                    item.Artist,
                    item.Album,
                    item.DurationSeconds,
                    item.ArtworkUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{item.ExternalId}"
                ))
                .ToList();
        }

        var discoveryPool = new List<YouTubeCatalogTrack>();
        foreach (var q in discoveryQueries.Distinct(StringComparer.OrdinalIgnoreCase).Take(3))
        {
            var found = await youtube.SearchAsync(q, baseUrl, limit: 12, ct);
            discoveryPool.AddRange(found);
        }

        var filteredDiscovery = discoveryPool
            .Where(t => !knownKeys.Contains($"{t.Provider}:{t.ExternalId}"))
            .Where(t => !earlySkippedKeys.Contains($"{t.Provider}:{t.ExternalId}"))
            .Where(t => !IsSlop(t.Title, t.DurationSeconds))
            .DistinctBy(t => $"{t.Provider}:{t.ExternalId}")
            .Select(t => new
            {
                Track = t,
                Score = ScoreCandidate(t, artistScores, nlpKeywords)
            })
            .OrderByDescending(x => x.Score)
            .Select(x => x.Track)
            .Take(12)
            .ToList();

        // Mix Diário: combina favoritas/mais ouvidas com afinidade de artista + descobertas
        var personalFavorites = scoredSignals
            .Where(x => x.Affinity > 0 && !earlySkippedKeys.Contains($"{x.Signal.Provider}:{x.Signal.ExternalId}"))
            .OrderByDescending(x => x.Affinity)
            .Take(6)
            .Select(x => new YouTubeCatalogTrack(
                x.Signal.Provider,
                x.Signal.ExternalId,
                x.Signal.Title,
                x.Signal.Artist,
                x.Signal.Album,
                x.Signal.DurationSeconds,
                x.Signal.ArtworkUrl ?? string.Empty,
                $"{baseUrl}/api/catalog/stream/{x.Signal.ExternalId}"
            ))
            .ToList();

        var dailyMix = personalFavorites
            .Concat(filteredDiscovery.Take(8))
            .DistinctBy(t => $"{t.Provider}:{t.ExternalId}")
            .Take(12)
            .ToList();

        var shelves = new List<RecommendationShelfResponse>
        {
            new(
                "daily-mix",
                "Mix Diário",
                "Baseado nas suas curtidas, conclusões de faixa, artistas frequentes e sinais recentes",
                dailyMix
            ),
            new(
                "discovery-weekly",
                "Descoberta da Semana",
                "Novas faixas fora do seu histórico imediato com filtro anti-slop",
                filteredDiscovery
            )
        };

        if (collaborativeTracks.Count > 0)
        {
            shelves.Add(new RecommendationShelfResponse(
                "similar-listeners",
                "Ouvintes com o Mesmo Gosto",
                "Faixas que outros ouvintes com hábitos parecidos aos seus curtiram ou concluíram",
                collaborativeTracks
            ));
        }

        var response = new RecommendationsResponse(shelves);
        cache.Set(cacheKey, response, TimeSpan.FromMinutes(10));
        return response;
    }

    private static double ComputeSignalAffinity(UserTrackSignal s)
    {
        var baseScore = 0.0;
        if (s.IsLiked) baseScore += 35;
        baseScore += s.PlaylistAddCount * 30;
        baseScore += s.CompletedCount * 15;
        baseScore += Math.Min(s.PlayCount, 10) * 6;
        baseScore -= s.EarlySkipCount * 25;

        var daysSince = Math.Max(0, (DateTime.UtcNow - s.LastInteractedAtUtc).TotalDays);
        var decay = Math.Exp(-daysSince / 21.0);
        return baseScore * (0.45 + 0.55 * decay);
    }

    private static int ScoreCandidate(
        YouTubeCatalogTrack track,
        IReadOnlyDictionary<string, double> artistScores,
        IReadOnlyCollection<string> keywords)
    {
        var score = 0;
        if (!string.IsNullOrWhiteSpace(track.Artist) && artistScores.TryGetValue(track.Artist.Trim(), out var artistAff))
            score += (int)Math.Clamp(artistAff, -40, 80);

        var titleLower = track.Title.ToLowerInvariant();
        foreach (var kw in keywords)
        {
            if (titleLower.Contains(kw))
                score += 12;
        }

        if (track.DurationSeconds is >= 90 and <= 480)
            score += 15;

        return score;
    }

    private static bool IsSlop(string title, int durationSeconds)
    {
        if (durationSeconds <= 0 || durationSeconds > 780)
            return true;

        var lower = title.ToLowerInvariant();
        return SlopMarkers.Any(marker => lower.Contains(marker));
    }

    private static List<string> ExtractNlpKeywords(
        IEnumerable<string> titles,
        IEnumerable<string> playlistNames)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var text in titles.Concat(playlistNames))
        {
            var words = Regex.Matches(text.ToLowerInvariant(), @"[a-zà-ú]{3,}")
                .Select(m => m.Value)
                .Where(w => !StopWords.Contains(w));

            foreach (var w in words)
            {
                counts[w] = counts.TryGetValue(w, out var c) ? c + 1 : 1;
            }
        }

        return counts
            .OrderByDescending(kv => kv.Value)
            .Take(6)
            .Select(kv => kv.Key)
            .ToList();
    }
}