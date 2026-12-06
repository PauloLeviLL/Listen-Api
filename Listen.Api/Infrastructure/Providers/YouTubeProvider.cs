using System.Collections.Concurrent;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos.Streams;

namespace Listen.Api.Infrastructure.Providers;

public sealed record YouTubeCatalogTrack(
    string Provider,
    string ExternalId,
    string Title,
    string Artist,
    string Album,
    int DurationSeconds,
    string? ArtworkUrl,
    string StreamUrl
);

public sealed class YouTubeProvider
{
    private readonly YoutubeClient _youtube = new();
    private readonly ConcurrentDictionary<string, (string Url, DateTime ExpiresAtUtc)> _streamCache = new();

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
        string query,
        string baseUrl,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var results = new List<YouTubeCatalogTrack>();

        await foreach (var video in _youtube.Search.GetVideosAsync(query.Trim(), cancellationToken))
        {
            var id = video.Id.Value;
            var durationSeconds = video.Duration.HasValue
                ? (int)Math.Max(0, video.Duration.Value.TotalSeconds)
                : 0;

            var artworkUrl = video.Thumbnails
                .OrderByDescending(t => t.Resolution.Area)
                .FirstOrDefault()?.Url;

            var (title, artist) = SplitTitleAndArtist(video.Title, video.Author.ChannelTitle);

            results.Add(new YouTubeCatalogTrack(
                Provider: "youtube",
                ExternalId: id,
                Title: title,
                Artist: artist,
                Album: "YouTube",
                DurationSeconds: durationSeconds,
                ArtworkUrl: artworkUrl,
                StreamUrl: $"{baseUrl.TrimEnd('/')}/api/catalog/stream/{id}"
            ));

            if (results.Count >= limit)
                break;
        }

        return results;
    }

    public async Task<string?> GetAudioStreamUrlAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        if (_streamCache.TryGetValue(videoId, out var cached) && cached.ExpiresAtUtc > now)
            return cached.Url;

        var manifest = await _youtube.Videos.Streams.GetManifestAsync(videoId, cancellationToken);
        var bestAudio = manifest
            .GetAudioOnlyStreams()
            .OrderByDescending(s => s.Bitrate)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(bestAudio?.Url))
            return null;

        _streamCache[videoId] = (bestAudio.Url, now.AddMinutes(30));
        return bestAudio.Url;
    }

    private static (string Title, string Artist) SplitTitleAndArtist(string rawTitle, string channelName)
    {
        var parts = rawTitle.Split(" - ", 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            return (Title: parts[1], Artist: parts[0]);

        return (Title: rawTitle, Artist: channelName);
    }
}