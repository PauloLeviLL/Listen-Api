using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Search;
using YoutubeExplode.Videos.Streams;

namespace Listen.Api.Infrastructure.Providers;

public sealed record YouTubeCatalogTrack(
    string Provider,
    string ExternalId,
    string Title,
    string Artist,
    string Album,
    int DurationSeconds,
    string ArtworkUrl,
    string StreamUrl
);

public sealed class YouTubeProvider(IMemoryCache cache)
{
    private static readonly string[] NoiseKeywords =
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
        "nightcore"
    ];

    private readonly YoutubeClient _youtube = new();

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
        string query,
        string baseUrl,
        int limit = 25,
        CancellationToken ct = default)
    {
        var normalizedQuery = query.Trim();
        var cacheKey = $"yt:search:fast:{normalizedQuery.ToLowerInvariant()}:{limit}:{baseUrl}";

        if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubeCatalogTrack>? cached) && cached is not null)
            return cached;

        var effectiveQuery = string.IsNullOrWhiteSpace(normalizedQuery)
            ? "mpb rock nacional internacional musica"
            : normalizedQuery;

        var rawVideos = new List<VideoSearchResult>();
        var fetchTarget = Math.Max(limit * 2, 24);

        await foreach (var video in _youtube.Search.GetVideosAsync(effectiveQuery).WithCancellation(ct))
        {
            rawVideos.Add(video);
            if (rawVideos.Count >= fetchTarget)
                break;
        }

        var orderedTracks = rawVideos
            .Where(v => !string.IsNullOrWhiteSpace(v.Id.Value) && !string.IsNullOrWhiteSpace(v.Title))
            .Select(v => new
            {
                Video = v,
                DurationSeconds = (int)(v.Duration?.TotalSeconds ?? 0),
                Score = ScoreVideo(v, normalizedQuery)
            })
            .Where(x => x.Score > int.MinValue)
            .OrderByDescending(x => x.Score)
            .Take(limit)
            .Select(x => MapToTrack(x.Video, x.DurationSeconds, baseUrl))
            .ToList();

        cache.Set(cacheKey, (IReadOnlyList<YouTubeCatalogTrack>)orderedTracks, TimeSpan.FromMinutes(15));
        return orderedTracks;
    }

    public async Task<string?> GetAudioStreamUrlAsync(string videoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return null;

        var cacheKey = $"yt:stream:{videoId}";
        if (cache.TryGetValue(cacheKey, out string? cachedUrl) && !string.IsNullOrWhiteSpace(cachedUrl))
            return cachedUrl;

        var manifest = await _youtube.Videos.Streams.GetManifestAsync(videoId, ct);
        var audioStream = manifest
            .GetAudioOnlyStreams()
            .OrderByDescending(s => s.Bitrate)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(audioStream?.Url))
            cache.Set(cacheKey, audioStream.Url, TimeSpan.FromMinutes(30));

        return audioStream?.Url;
    }

    private static int ScoreVideo(VideoSearchResult video, string rawQuery)
    {
        var seconds = (int)(video.Duration?.TotalSeconds ?? 0);

        if (seconds <= 0)
            return int.MinValue;

        var score = 0;

        if (seconds is >= 75 and <= 600)
            score += 40;
        else if (seconds is > 600 and <= 1200)
            score += 5;
        else if (seconds > 1200)
            score -= 70;
        else
            score -= 25;

        var titleLower = video.Title.ToLowerInvariant();
        var authorLower = video.Author.ChannelTitle.ToLowerInvariant();
        var queryLower = rawQuery.ToLowerInvariant();

        if (titleLower.Contains("official audio") || titleLower.Contains("áudio oficial") || titleLower.Contains("clipe oficial"))
            score += 20;

        if (authorLower.EndsWith(" - topic") || authorLower.Contains("vevo"))
            score += 25;

        foreach (var noise in NoiseKeywords)
        {
            if (!queryLower.Contains(noise) && titleLower.Contains(noise))
                score -= 50;
        }

        if (!queryLower.Contains("ao vivo") && !queryLower.Contains("live") &&
            (titleLower.Contains("ao vivo") || titleLower.Contains("live")) && seconds > 600)
        {
            score -= 35;
        }

        if (!string.IsNullOrWhiteSpace(queryLower))
        {
            if (titleLower.Contains(queryLower))
                score += 75;

            var terms = queryLower
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (terms.Length > 0)
            {
                var matchedTerms = 0;
                foreach (var term in terms)
                {
                    var inTitle = titleLower.Contains(term);
                    var inAuthor = authorLower.Contains(term);
                    if (inTitle) score += 25;
                    if (inAuthor) score += 20;
                    if (inTitle || inAuthor) matchedTerms++;
                }

                if (matchedTerms == terms.Length)
                    score += 40;
                else if (terms.Length >= 2 && matchedTerms == 1)
                    score -= 35;
            }
        }

        return score;
    }

    private static YouTubeCatalogTrack MapToTrack(VideoSearchResult video, int durationSeconds, string baseUrl)
    {
        var cleanTitle = CleanTitle(video.Title);
        var cleanArtist = CleanArtist(video.Author.ChannelTitle);
        var thumbnailUrl = video.Thumbnails
            .OrderByDescending(t => t.Resolution.Area)
            .FirstOrDefault()?.Url
            ?? $"https://i.ytimg.com/vi/{video.Id.Value}/hqdefault.jpg";

        return new YouTubeCatalogTrack(
            "youtube",
            video.Id.Value,
            cleanTitle,
            cleanArtist,
            "YouTube",
            durationSeconds,
            thumbnailUrl,
            $"{baseUrl}/api/catalog/stream/{video.Id.Value}"
        );
    }

    private static string CleanTitle(string title)
    {
        var withoutHashtags = Regex.Replace(title, @"#\S+", string.Empty);
        return Regex.Replace(withoutHashtags, @"\s{2,}", " ").Trim();
    }

    private static string CleanArtist(string channelTitle)
    {
        var cleaned = Regex.Replace(channelTitle, @"\s*-\s*Topic$", string.Empty, RegexOptions.IgnoreCase);
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
    }
}