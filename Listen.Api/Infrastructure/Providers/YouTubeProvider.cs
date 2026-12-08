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
    private static readonly string[] HardNoiseKeywords =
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
        "reaction",
        "react",
        "tutorial"
    ];

    private static readonly string[] VariantKeywords =
    [
        "live",
        "ao vivo",
        "acoustic",
        "acústico",
        "remix",
        "cover",
        "version",
        "versão",
        "unplugged",
        "session",
        "edit",
        "dub",
        "extended",
        "demo",
        "remaster",
        "remastered"
    ];

    private readonly YoutubeClient _youtube = new();

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
        string query,
        string baseUrl,
        int limit = 25,
        bool officialOnly = true,
        CancellationToken ct = default)
    {
        var normalizedQuery = query.Trim();
        var cacheKey = $"yt:search:v4:{normalizedQuery.ToLowerInvariant()}:{limit}:{officialOnly}:{baseUrl}";

        if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubeCatalogTrack>? cached) && cached is not null)
            return cached;

        var queryAllowsVariant = VariantKeywords.Any(v =>
            normalizedQuery.Contains(v, StringComparison.OrdinalIgnoreCase));

        var effectiveQuery = string.IsNullOrWhiteSpace(normalizedQuery)
            ? "topic official audio pop rock mpb"
            : officialOnly && !queryAllowsVariant
                ? $"{normalizedQuery} topic"
                : normalizedQuery;

        var rawVideos = new List<VideoSearchResult>();
        var fetchTarget = Math.Max(limit * 4, 48);

        await foreach (var video in _youtube.Search.GetVideosAsync(effectiveQuery).WithCancellation(ct))
        {
            rawVideos.Add(video);
            if (rawVideos.Count >= fetchTarget)
                break;
        }

        var seenCanonicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var orderedTracks = rawVideos
            .Where(v => !string.IsNullOrWhiteSpace(v.Id.Value) && !string.IsNullOrWhiteSpace(v.Title))
            .Select(v => new
            {
                Video = v,
                DurationSeconds = (int)(v.Duration?.TotalSeconds ?? 0),
                Score = ScoreVideo(v, normalizedQuery, officialOnly)
            })
            .Where(x => x.Score > int.MinValue)
            .OrderByDescending(x => x.Score)
            .Select(x => MapToTrack(x.Video, x.DurationSeconds, baseUrl))
            .Where(track =>
            {
                var canonicalKey = BuildCanonicalTrackKey(track.Artist, track.Title);
                return seenCanonicalKeys.Add(canonicalKey);
            })
            .Take(limit)
            .ToList();

        cache.Set(cacheKey, (IReadOnlyList<YouTubeCatalogTrack>)orderedTracks, TimeSpan.FromMinutes(15));
        return orderedTracks;
    }

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAlbumTracksAsync(
        string artist,
        string albumTitle,
        string baseUrl,
        int limit = 10,
        CancellationToken ct = default)
    {
        var query = $"{artist} {albumTitle} topic".Trim();
        return await SearchAsync(query, baseUrl, limit: limit, officialOnly: true, ct);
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

    public static string BuildCanonicalTrackKey(string artist, string title)
    {
        var cleanArtist = NormalizeForComparison(CleanArtist(artist));
        var cleanTitle = NormalizeForComparison(StripVariantSuffixes(CleanTitle(title)));
        return $"{cleanArtist}::{cleanTitle}";
    }

    public static bool IsOfficialOrVariantNoise(string title, string channelTitle, int durationSeconds, string rawQuery)
    {
        if (durationSeconds <= 45 || durationSeconds > 660)
            return true;

        var titleLower = title.ToLowerInvariant();
        var authorLower = channelTitle.ToLowerInvariant();
        var queryLower = rawQuery.ToLowerInvariant();

        foreach (var hard in HardNoiseKeywords)
        {
            if (!queryLower.Contains(hard) && (titleLower.Contains(hard) || authorLower.Contains(hard)))
                return true;
        }

        foreach (var variant in VariantKeywords)
        {
            if (!queryLower.Contains(variant) && titleLower.Contains(variant))
                return true;
        }

        return false;
    }

    private static int ScoreVideo(VideoSearchResult video, string rawQuery, bool officialOnly)
    {
        var seconds = (int)(video.Duration?.TotalSeconds ?? 0);
        if (seconds <= 0)
            return int.MinValue;

        if (officialOnly && IsOfficialOrVariantNoise(video.Title, video.Author.ChannelTitle, seconds, rawQuery))
            return int.MinValue;

        var score = 0;

        if (seconds is >= 75 and <= 480)
            score += 45;
        else if (seconds is > 480 and <= 660)
            score += 10;
        else
            score -= 80;

        var titleLower = video.Title.ToLowerInvariant();
        var authorLower = video.Author.ChannelTitle.ToLowerInvariant();
        var queryLower = rawQuery.ToLowerInvariant();

        var isTopic = authorLower.EndsWith(" - topic");
        var isVevo = authorLower.Contains("vevo");
        var isOfficialLabel = titleLower.Contains("official audio")
            || titleLower.Contains("áudio oficial")
            || titleLower.Contains("official music video")
            || titleLower.Contains("clipe oficial");

        // Canais "- Topic" possuem capa de álbum 1:1 nativa e áudio oficial sem ruído de clipe
        if (isTopic) score += 85;
        if (isVevo) score += 35;
        if (isOfficialLabel) score += 30;

        if (officialOnly && !(isTopic || isVevo || isOfficialLabel))
            score -= 35;

        foreach (var hard in HardNoiseKeywords)
        {
            if (!queryLower.Contains(hard) && titleLower.Contains(hard))
                score -= 80;
        }

        foreach (var variant in VariantKeywords)
        {
            if (!queryLower.Contains(variant) && titleLower.Contains(variant))
                score -= 70;
        }

        if (!string.IsNullOrWhiteSpace(queryLower))
        {
            if (titleLower.Contains(queryLower))
                score += 65;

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
                    score += 35;
            }
        }

        return score;
    }

    private static YouTubeCatalogTrack MapToTrack(VideoSearchResult video, int durationSeconds, string baseUrl)
    {
        var rawCleanTitle = StripVariantSuffixes(CleanTitle(video.Title));
        var rawCleanArtist = CleanArtist(video.Author.ChannelTitle);

        var (parsedArtist, parsedTitle, parsedAlbum) = ExtractMetadata(rawCleanTitle, rawCleanArtist);
        var thumbnailUrl = PickBestSquareOrCleanThumbnail(video);

        return new YouTubeCatalogTrack(
            "youtube",
            video.Id.Value,
            parsedTitle,
            parsedArtist,
            parsedAlbum,
            durationSeconds,
            thumbnailUrl,
            $"{baseUrl}/api/catalog/stream/{video.Id.Value}"
        );
    }

    private static (string Artist, string Title, string Album) ExtractMetadata(string title, string channelArtist)
    {
        var artist = channelArtist;
        var cleanTitle = title;

        // Se o título vier no formato "Banda - Música", separa artista e título limpos
        var dashSplit = Regex.Split(cleanTitle, @"\s[-–—]\s", RegexOptions.None);
        if (dashSplit.Length == 2
            && !string.IsNullOrWhiteSpace(dashSplit[0])
            && !string.IsNullOrWhiteSpace(dashSplit[1]))
        {
            if (channelArtist.Contains(dashSplit[0].Trim(), StringComparison.OrdinalIgnoreCase)
                || dashSplit[0].Trim().Contains(channelArtist, StringComparison.OrdinalIgnoreCase))
            {
                artist = dashSplit[0].Trim();
                cleanTitle = dashSplit[1].Trim();
            }
        }

        // Usa o título limpo como nome do single/álbum quando não há metadado separado
        var album = cleanTitle;
        return (artist, cleanTitle, album);
    }

    private static string PickBestSquareOrCleanThumbnail(VideoSearchResult video)
    {
        // Capas 1:1 (lh3.googleusercontent / yt3) quando presentes em faixas Art Track
        var squareArt = video.Thumbnails.FirstOrDefault(t =>
            t.Resolution.Width > 0 && t.Resolution.Width == t.Resolution.Height);
        if (squareArt is not null)
            return squareArt.Url;

        var hq = video.Thumbnails.FirstOrDefault(t =>
            t.Url.Contains("hqdefault.jpg", StringComparison.OrdinalIgnoreCase));
        if (hq is not null)
            return hq.Url;

        var best = video.Thumbnails
            .Where(t => !t.Url.Contains("maxresdefault.jpg", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Resolution.Area)
            .FirstOrDefault();

        return best?.Url ?? $"https://i.ytimg.com/vi/{video.Id.Value}/hqdefault.jpg";
    }

    private static string CleanTitle(string title)
    {
        var withoutHashtags = Regex.Replace(title, @"#\S+", string.Empty);
        return Regex.Replace(withoutHashtags, @"\s{2,}", " ").Trim();
    }

    private static string StripVariantSuffixes(string title)
    {
        var cleaned = Regex.Replace(
            title,
            @"[\(\[]\s*(official\s*(audio|video|music\s*video|lyric\s*video)?|áudio\s*oficial|clipe\s*oficial|hd|4k|hq|visualizer|lyric(s)?|letra|remaster(ed)?(\s*\d{4})?|album\s*version)\s*[\)\]]",
            string.Empty,
            RegexOptions.IgnoreCase);

        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
    }

    private static string CleanArtist(string channelTitle)
    {
        var cleaned = Regex.Replace(channelTitle, @"\s*-\s*Topic$", string.Empty, RegexOptions.IgnoreCase);
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
    }

    private static string NormalizeForComparison(string text)
    {
        var lower = text.ToLowerInvariant();
        return Regex.Replace(lower, @"[^a-z0-9à-ú]+", " ").Trim();
    }
}