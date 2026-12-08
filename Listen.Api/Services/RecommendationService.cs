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
        "ai cover",
        "type beat",
        "free for profit",
        "free beat",
        "(free)",
        "[free"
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
        cache.Remove($"recs:{userId}:v8");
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
        cache.Remove($"recs:{userId}:v8");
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
        cache.Remove($"recs:{userId}:v8");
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
        var cacheKey = $"recs:{userId}:v8";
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

        var knownCanonicalKeys = signals
            .Select(s => YouTubeProvider.BuildCanonicalTrackKey(s.Artist, s.Title))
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
            .Take(6)
            .Select(kv => kv.Key)
            .ToList();

        var nlpKeywords = ExtractNlpKeywords(
            scoredSignals.Where(x => x.Affinity > 10).Select(x => x.Signal.Title),
            playlistNames);

        var discoveryQueries = new List<string>();
        foreach (var artist in topArtists.Take(3))
        {
            discoveryQueries.Add($"artistas parecidos com {artist}");
            discoveryQueries.Add($"{artist} topic");
        }

        if (nlpKeywords.Count > 0)
            discoveryQueries.Add($"{string.Join(' ', nlpKeywords.Take(2))} topic");

        foreach (var log in searches.Take(2))
            discoveryQueries.Add(log.Query);

        if (discoveryQueries.Count == 0)
        {
            discoveryQueries.Add("radiohead ok computer topic");
            discoveryQueries.Add("foo fighters the colour and the shape topic");
            discoveryQueries.Add("queen sheer heart attack topic");
            discoveryQueries.Add("pantera cowboys from hell topic");
        }

        var discoveryPool = new List<YouTubeCatalogTrack>();
        foreach (var q in discoveryQueries.Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
        {
            var found = await youtube.SearchAsync(q, baseUrl, limit: 15, officialOnly: true, ct);
            discoveryPool.AddRange(found);
        }

        var seenDiscoveryCanonical = new HashSet<string>(knownCanonicalKeys, StringComparer.OrdinalIgnoreCase);
        var discoveryPerArtist = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var filteredDiscovery = discoveryPool
            .Where(t => !knownKeys.Contains($"{t.Provider}:{t.ExternalId}"))
            .Where(t => !earlySkippedKeys.Contains($"{t.Provider}:{t.ExternalId}"))
            .Where(t => !IsSlop(t.Title, t.DurationSeconds))
            .DistinctBy(t => $"{t.Provider}:{t.ExternalId}")
            .Where(t => seenDiscoveryCanonical.Add(YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title)))
            .Select(t => new
            {
                Track = t,
                Score = ScoreCandidate(t, artistScores, nlpKeywords)
            })
            .OrderByDescending(x => x.Score)
            .Where(x =>
            {
                var artistKey = x.Track.Artist.Trim();
                if (string.IsNullOrWhiteSpace(artistKey)) return true;
                var count = discoveryPerArtist.TryGetValue(artistKey, out var current) ? current : 0;
                if (count >= 2) return false;
                discoveryPerArtist[artistKey] = count + 1;
                return true;
            })
            .Select(x => x.Track)
            .Take(12)
            .ToList();

        var seenMixCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var personalFavorites = scoredSignals
            .Where(x => x.Affinity > 0 && !earlySkippedKeys.Contains($"{x.Signal.Provider}:{x.Signal.ExternalId}"))
            .OrderByDescending(x => x.Affinity)
            .Where(x => seenMixCanonical.Add(YouTubeProvider.BuildCanonicalTrackKey(x.Signal.Artist, x.Signal.Title)))
            .Take(6)
            .Select(x => new YouTubeCatalogTrack(
                x.Signal.Provider,
                x.Signal.ExternalId,
                x.Signal.Title,
                x.Signal.Artist,
                string.IsNullOrWhiteSpace(x.Signal.Album) || x.Signal.Album == "YouTube"
                    ? string.Empty
                    : x.Signal.Album,
                x.Signal.DurationSeconds,
                x.Signal.ArtworkUrl ?? string.Empty,
                $"{baseUrl}/api/catalog/stream/{x.Signal.ExternalId}"
            ))
            .ToList();

        var dailyMix = personalFavorites
            .Concat(filteredDiscovery.Where(t => seenMixCanonical.Add(YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title))).Take(8))
            .DistinctBy(t => $"{t.Provider}:{t.ExternalId}")
            .Take(12)
            .ToList();

        var albumSeedTracks = dailyMix
            .Concat(filteredDiscovery)
            .DistinctBy(t => YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title))
            .ToList();

        var albums = new List<RecommendedAlbumResponse>();
        var usedAlbumArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var seed in albumSeedTracks)
        {
            if (albums.Count >= 6) break;

            var artistKey = seed.Artist.Trim();
            if (string.IsNullOrWhiteSpace(artistKey) || !usedAlbumArtists.Add(artistKey))
                continue;

            var albumHint = !string.IsNullOrWhiteSpace(seed.Album) && seed.Album != "YouTube"
                ? seed.Album
                : null;

            var albumResult = await youtube.FindAlbumAsync(
                seed.Artist,
                albumHint,
                baseUrl,
                maxTracks: 10,
                ct);

            if (albumResult is not null && albumResult.Tracks is { Count: > 0 })
            {
                var albumTitle = string.IsNullOrWhiteSpace(albumResult.AlbumTitle)
                    ? $"{seed.Artist} — Seleção Oficial"
                    : albumResult.AlbumTitle;

                albums.Add(new RecommendedAlbumResponse(
                    $"album-{seed.ExternalId}",
                    albumTitle,
                    string.IsNullOrWhiteSpace(albumResult.Artist) ? seed.Artist : albumResult.Artist,
                    string.IsNullOrWhiteSpace(albumResult.ArtworkUrl) ? (seed.ArtworkUrl ?? string.Empty) : albumResult.ArtworkUrl,
                    albumResult.Tracks.Count,
                    albumResult.Tracks
                ));
                continue;
            }

            var sameArtistTracks = albumSeedTracks
                .Where(t => string.Equals(t.Artist.Trim(), artistKey, StringComparison.OrdinalIgnoreCase))
                .Select(t => t with { Album = $"{seed.Artist} — Seleção Oficial" })
                .Take(8)
                .ToList();

            if (sameArtistTracks.Count == 0)
            {
                sameArtistTracks.Add(seed with { Album = $"{seed.Artist} — Seleção Oficial" });
            }

            albums.Add(new RecommendedAlbumResponse(
                $"album-{seed.ExternalId}",
                $"{seed.Artist} — Seleção Oficial",
                seed.Artist,
                seed.ArtworkUrl ?? string.Empty,
                sameArtistTracks.Count,
                sameArtistTracks
            ));
        }

        var shelves = new List<RecommendationShelfResponse>
        {
            new(
                "daily-mix",
                "Mix Diário",
                "Faixas oficiais selecionadas com base no que você ouve e curte",
                dailyMix
            ),
            new(
                "discovery-weekly",
                "Descoberta da Semana",
                "Artistas relacionados e lançamentos sem versões repetidas",
                filteredDiscovery
            )
        };

        var response = new RecommendationsResponse(shelves, albums);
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
            score += (int)Math.Clamp(artistAff * 0.5, -25, 35);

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