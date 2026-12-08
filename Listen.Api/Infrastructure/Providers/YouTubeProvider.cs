using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Search;
using YoutubeExplode.Videos;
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
    private readonly YoutubeClient _youtube = new();

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
        string query,
        string baseUrl,
        int limit = 25,
        CancellationToken ct = default)
    {
        var normalizedQuery = query.Trim();
        var cacheKey = $"yt:search:v2:{normalizedQuery.ToLowerInvariant()}:{limit}:{baseUrl}";

        if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubeCatalogTrack>? cached) && cached is not null)
            return cached;

        var effectiveQuery = string.IsNullOrWhiteSpace(normalizedQuery)
            ? "mpb rock nacional internacional musica"
            : normalizedQuery;

        var candidateVideos = new List<VideoSearchResult>();
        var fetchTarget = Math.Max(limit, 18);

        await foreach (var video in _youtube.Search.GetVideosAsync(effectiveQuery).WithCancellation(ct))
        {
            var seconds = (int)(video.Duration?.TotalSeconds ?? 0);
            if (seconds <= 0 || seconds > 900)
                continue;

            candidateVideos.Add(video);
            if (candidateVideos.Count >= fetchTarget)
                break;
        }

        using var concurrency = new SemaphoreSlim(6);

        var detailTasks = candidateVideos.Select(async video =>
        {
            await concurrency.WaitAsync(ct);
            try
            {
                var details = await _youtube.Videos.GetAsync(video.Id, ct);
                return new EnrichedVideo(video, details, details.Engagement.ViewCount);
            }
            catch
            {
                return new EnrichedVideo(video, null, 0L);
            }
            finally
            {
                concurrency.Release();
            }
        });

        var enriched = await Task.WhenAll(detailTasks);

        var orderedTracks = enriched
            .Where(x => !string.IsNullOrWhiteSpace(x.SearchVideo.Id.Value) && !string.IsNullOrWhiteSpace(x.SearchVideo.Title))
            .OrderByDescending(x => x.Views)
            .Take(limit)
            .Select(x => MapToTrack(x.SearchVideo, x.Details, baseUrl))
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

    private static YouTubeCatalogTrack MapToTrack(VideoSearchResult searchVideo, Video? details, string baseUrl)
    {
        var durationSeconds = (int)(details?.Duration?.TotalSeconds ?? searchVideo.Duration?.TotalSeconds ?? 0);
        var rawTitle = details?.Title ?? searchVideo.Title;
        var rawArtist = details?.Author.ChannelTitle ?? searchVideo.Author.ChannelTitle;

        var cleanTitle = CleanTitle(rawTitle);
        var cleanArtist = CleanArtist(rawArtist);

        var thumbnailUrl = details?.Thumbnails
            .OrderByDescending(t => t.Resolution.Area)
            .FirstOrDefault()?.Url
            ?? searchVideo.Thumbnails
                .OrderByDescending(t => t.Resolution.Area)
                .FirstOrDefault()?.Url
            ?? $"https://i.ytimg.com/vi/{searchVideo.Id.Value}/hqdefault.jpg";

        return new YouTubeCatalogTrack(
            "youtube",
            searchVideo.Id.Value,
            cleanTitle,
            cleanArtist,
            "YouTube",
            durationSeconds,
            thumbnailUrl,
            $"{baseUrl}/api/catalog/stream/{searchVideo.Id.Value}"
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

    private sealed record EnrichedVideo(VideoSearchResult SearchVideo, Video? Details, long Views);
}