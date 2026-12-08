using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Playlists;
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

public sealed record YouTubeAlbumSearchResult(
    string AlbumTitle,
    string Artist,
    string ArtworkUrl,
    IReadOnlyList<YouTubeCatalogTrack> Tracks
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
        "tutorial",
        "type beat",
        "free for profit",
        "free beat",
        "(free)",
        "[free"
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
        var cacheKey = $"yt:search:v8:{normalizedQuery.ToLowerInvariant()}:{limit}:{officialOnly}:{baseUrl}";

        if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubeCatalogTrack>? cached) && cached is not null)
            return cached;

        var queryAllowsVariant = VariantKeywords.Any(v =>
            normalizedQuery.Contains(v, StringComparison.OrdinalIgnoreCase));

        var effectiveQuery = string.IsNullOrWhiteSpace(normalizedQuery)
            ? "radiohead foo fighters queen topic"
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
            .Select(x => MapSearchVideoToTrack(x.Video, x.DurationSeconds, string.Empty, baseUrl))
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

    public async Task<YouTubeAlbumSearchResult?> FindAlbumAsync(
        string artist,
        string? albumHint,
        string baseUrl,
        int maxTracks = 10,
        CancellationToken ct = default)
    {
        var cleanArtist = CleanArtist(artist).Trim();
        var cleanHint = StripVariantSuffixes(CleanTitle(albumHint ?? string.Empty)).Trim();

        if (string.IsNullOrWhiteSpace(cleanArtist))
            return null;

        var cacheKey = $"yt:album:v8:{cleanArtist.ToLowerInvariant()}:{cleanHint.ToLowerInvariant()}:{maxTracks}:{baseUrl}";
        if (cache.TryGetValue(cacheKey, out YouTubeAlbumSearchResult? cached) && cached is not null)
            return cached;

        var queries = new List<string>();
        if (!string.IsNullOrWhiteSpace(cleanHint)
            && !string.Equals(cleanHint, cleanArtist, StringComparison.OrdinalIgnoreCase))
        {
            queries.Add($"{cleanArtist} {cleanHint} album");
            queries.Add($"{cleanArtist} {cleanHint}");
        }
        queries.Add($"{cleanArtist} studio album");
        queries.Add($"{cleanArtist} album");

        PlaylistSearchResult? bestPlaylist = null;
        var bestScore = int.MinValue;

        foreach (var q in queries.Distinct(StringComparer.OrdinalIgnoreCase).Take(3))
        {
            var foundPlaylists = new List<PlaylistSearchResult>();
            await foreach (var pl in _youtube.Search.GetPlaylistsAsync(q).WithCancellation(ct))
            {
                foundPlaylists.Add(pl);
                if (foundPlaylists.Count >= 8)
                    break;
            }

            foreach (var pl in foundPlaylists)
            {
                var score = ScorePlaylist(pl, cleanArtist, cleanHint);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestPlaylist = pl;
                }
            }

            if (bestScore >= 120)
                break;
        }

        if (bestPlaylist is null || bestScore <= int.MinValue)
            return null;

        var playlistVideos = new List<PlaylistVideo>();
        await foreach (var item in _youtube.Playlists.GetVideosAsync(bestPlaylist.Id).WithCancellation(ct))
        {
            playlistVideos.Add(item);
            if (playlistVideos.Count >= maxTracks * 2)
                break;
        }

        var playlistThumbs = bestPlaylist.Thumbnails?.ToList() ?? [];
        var playlistThumbUrl = playlistThumbs.FirstOrDefault()?.Url;

        var resolvedAlbumTitle = CleanAlbumTitle(bestPlaylist.Title ?? string.Empty, cleanArtist);
        if (string.IsNullOrWhiteSpace(resolvedAlbumTitle))
            resolvedAlbumTitle = !string.IsNullOrWhiteSpace(cleanHint) ? cleanHint : $"{cleanArtist} — Álbum";

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracks = new List<YouTubeCatalogTrack>();

        foreach (var vid in playlistVideos)
        {
            var seconds = (int)(vid.Duration?.TotalSeconds ?? 0);
            if (string.IsNullOrWhiteSpace(vid.Id.Value) || string.IsNullOrWhiteSpace(vid.Title))
                continue;

            var channelTitle = vid.Author?.ChannelTitle ?? string.Empty;
            if (IsOfficialOrVariantNoise(vid.Title, channelTitle, seconds, resolvedAlbumTitle))
                continue;

            var rawArtist = CleanArtist(channelTitle);
            var rawTitle = StripVariantSuffixes(CleanTitle(vid.Title));
            var (parsedArtist, parsedTitle) = SplitArtistAndTitle(rawTitle, rawArtist);

            if (string.IsNullOrWhiteSpace(parsedArtist))
                parsedArtist = cleanArtist;

            var canon = BuildCanonicalTrackKey(parsedArtist, parsedTitle);
            if (!seenKeys.Add(canon))
                continue;

            var vidThumbs = vid.Thumbnails?.ToList() ?? [];
            var art = vidThumbs.FirstOrDefault(t =>
                          t.Resolution.Width > 0 && t.Resolution.Width == t.Resolution.Height)?.Url
                      ?? vidThumbs.FirstOrDefault(t =>
                          (t.Url ?? string.Empty).Contains("hqdefault.jpg", StringComparison.OrdinalIgnoreCase))?.Url
                      ?? playlistThumbUrl
                      ?? $"https://i.ytimg.com/vi/{vid.Id.Value}/hqdefault.jpg";

            tracks.Add(new YouTubeCatalogTrack(
                "youtube",
                vid.Id.Value,
                parsedTitle,
                parsedArtist,
                resolvedAlbumTitle,
                seconds,
                art,
                $"{baseUrl}/api/catalog/stream/{vid.Id.Value}"
            ));

            if (tracks.Count >= maxTracks)
                break;
        }

        if (tracks.Count == 0)
            return null;

        var albumArt = playlistThumbUrl ?? tracks[0].ArtworkUrl;
        var result = new YouTubeAlbumSearchResult(
            resolvedAlbumTitle,
            cleanArtist,
            albumArt,
            tracks
        );

        cache.Set(cacheKey, result, TimeSpan.FromMinutes(20));
        return result;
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

        if (authorLower.StartsWith("prod.") || authorLower.Contains("beats"))
            return true;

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

    private static int ScorePlaylist(PlaylistSearchResult playlist, string cleanArtist, string cleanHint)
    {
        var titleLower = (playlist.Title ?? string.Empty).ToLowerInvariant();
        var authorLower = (playlist.Author?.ChannelTitle ?? string.Empty).ToLowerInvariant();
        var artistLower = cleanArtist.ToLowerInvariant();

        if (titleLower.Contains("mega mix") || titleLower.Contains("megamix") || titleLower.Contains("compilation"))
            return int.MinValue;

        var score = 0;

        if (authorLower.Contains(artistLower) || titleLower.Contains(artistLower))
            score += 80;
        else
            return int.MinValue;

        if (authorLower.EndsWith(" - topic") || authorLower.Contains("official"))
            score += 40;

        if (!string.IsNullOrWhiteSpace(cleanHint))
        {
            var hintLower = cleanHint.ToLowerInvariant();
            if (titleLower.Contains(hintLower))
                score += 75;
        }

        if (titleLower.Contains("album") || titleLower.Contains("álbum"))
            score += 20;

        return score;
    }

    private static int ScoreVideo(VideoSearchResult video, string rawQuery, bool officialOnly)
    {
        var seconds = (int)(video.Duration?.TotalSeconds ?? 0);
        if (seconds <= 0)
            return int.MinValue;

        var title = video.Title ?? string.Empty;
        var channelTitle = video.Author?.ChannelTitle ?? string.Empty;

        if (officialOnly && IsOfficialOrVariantNoise(title, channelTitle, seconds, rawQuery))
            return int.MinValue;

        var score = 0;

        if (seconds is >= 75 and <= 480)
            score += 45;
        else if (seconds is > 480 and <= 660)
            score += 10;
        else
            score -= 80;

        var titleLower = title.ToLowerInvariant();
        var authorLower = channelTitle.ToLowerInvariant();
        var queryLower = rawQuery.ToLowerInvariant();

        var isTopic = authorLower.EndsWith(" - topic");
        var isVevo = authorLower.Contains("vevo");
        var isOfficialLabel = titleLower.Contains("official audio")
            || titleLower.Contains("áudio oficial")
            || titleLower.Contains("official music video")
            || titleLower.Contains("clipe oficial");

        if (isTopic) score += 90;
        if (isVevo) score += 35;
        if (isOfficialLabel) score += 30;

        if (officialOnly && !(isTopic || isVevo || isOfficialLabel))
            score -= 40;

        foreach (var hard in HardNoiseKeywords)
        {
            if (!queryLower.Contains(hard) && titleLower.Contains(hard))
                score -= 90;
        }

        foreach (var variant in VariantKeywords)
        {
            if (!queryLower.Contains(variant) && titleLower.Contains(variant))
                score -= 75;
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

    private static YouTubeCatalogTrack MapSearchVideoToTrack(
        VideoSearchResult video,
        int durationSeconds,
        string album,
        string baseUrl)
    {
        var rawCleanTitle = StripVariantSuffixes(CleanTitle(video.Title ?? string.Empty));
        var rawCleanArtist = CleanArtist(video.Author?.ChannelTitle ?? string.Empty);
        var (parsedArtist, parsedTitle) = SplitArtistAndTitle(rawCleanTitle, rawCleanArtist);
        var thumbnailUrl = PickBestSquareOrCleanThumbnail(video);

        return new YouTubeCatalogTrack(
            "youtube",
            video.Id.Value,
            parsedTitle,
            parsedArtist,
            album,
            durationSeconds,
            thumbnailUrl,
            $"{baseUrl}/api/catalog/stream/{video.Id.Value}"
        );
    }

    private static (string Artist, string Title) SplitArtistAndTitle(string title, string channelArtist)
    {
        var artist = channelArtist;
        var cleanTitle = title;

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

        return (artist, cleanTitle);
    }

    private static string CleanAlbumTitle(string rawPlaylistTitle, string cleanArtist)
    {
        var cleaned = StripVariantSuffixes(CleanTitle(rawPlaylistTitle));
        cleaned = Regex.Replace(cleaned, @"\b(album|álbum|full\s*album|playlist)\b", string.Empty, RegexOptions.IgnoreCase);

        if (!string.IsNullOrWhiteSpace(cleanArtist))
        {
            cleaned = Regex.Replace(
                cleaned,
                $@"^\s*{Regex.Escape(cleanArtist)}\s*[-–—:|]?\s*",
                string.Empty,
                RegexOptions.IgnoreCase);
        }

        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim(' ', '-', '–', '—', ':', '|');
    }

    private static string PickBestSquareOrCleanThumbnail(VideoSearchResult video)
    {
        var thumbs = video.Thumbnails?.ToList() ?? [];

        var squareArt = thumbs.FirstOrDefault(t =>
            t.Resolution.Width > 0 && t.Resolution.Width == t.Resolution.Height);
        if (squareArt is not null && !string.IsNullOrWhiteSpace(squareArt.Url))
            return squareArt.Url;

        var hq = thumbs.FirstOrDefault(t =>
            (t.Url ?? string.Empty).Contains("hqdefault.jpg", StringComparison.OrdinalIgnoreCase));
        if (hq is not null && !string.IsNullOrWhiteSpace(hq.Url))
            return hq.Url;

        var best = thumbs
            .Where(t => !(t.Url ?? string.Empty).Contains("maxresdefault.jpg", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Resolution.Area)
            .FirstOrDefault();

        return !string.IsNullOrWhiteSpace(best?.Url)
            ? best.Url
            : $"https://i.ytimg.com/vi/{video.Id.Value}/hqdefault.jpg";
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