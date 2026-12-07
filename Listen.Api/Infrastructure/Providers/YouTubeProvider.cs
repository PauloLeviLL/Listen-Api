using System.Text.RegularExpressions;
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

public sealed class YouTubeProvider
{
    private readonly YoutubeClient _youtube = new();

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
        string query,
        string baseUrl,
        int limit = 25,
        CancellationToken ct = default)
    {
        var normalizedQuery = query.Trim();
        var effectiveQuery = string.IsNullOrWhiteSpace(normalizedQuery)
            ? "mpb rock nacional internacional musica"
            : normalizedQuery;

        var rawVideos = new List<VideoSearchResult>();
        var fetchTarget = Math.Max(limit * 3, 45);

        await foreach (var video in _youtube.Search.GetVideosAsync(effectiveQuery).WithCancellation(ct))
        {
            rawVideos.Add(video);
            if (rawVideos.Count >= fetchTarget)
                break;
        }

        var scoredTracks = rawVideos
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

        return scoredTracks;
    }

    public async Task<string?> GetAudioStreamUrlAsync(string videoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return null;

        var manifest = await _youtube.Videos.Streams.GetManifestAsync(videoId, ct);
        var audioStream = manifest
            .GetAudioOnlyStreams()
            .OrderByDescending(s => s.Bitrate)
            .FirstOrDefault();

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
            score += 10;
        else if (seconds > 1200)
            score -= 55;
        else
            score -= 20;

        var titleLower = video.Title.ToLowerInvariant();
        var authorLower = video.Author.ChannelTitle.ToLowerInvariant();

        if (titleLower.Contains("official audio") || titleLower.Contains("áudio oficial") || titleLower.Contains("clipe oficial"))
            score += 15;

        if (authorLower.EndsWith(" - topic") || authorLower.Contains("vevo"))
            score += 15;

        if (titleLower.Contains("mix") || titleLower.Contains("playlist") || titleLower.Contains("compilation") || titleLower.Contains("horas") || (titleLower.Contains("ao vivo") && seconds > 900))
            score -= 25;

        if (!string.IsNullOrWhiteSpace(rawQuery))
        {
            var terms = rawQuery
                .ToLowerInvariant()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var term in terms)
            {
                if (titleLower.Contains(term))
                    score += 20;
                if (authorLower.Contains(term))
                    score += 20;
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