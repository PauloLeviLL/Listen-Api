using System.Net;
using System.Text.RegularExpressions;
using Listen.Api.Contracts;
using Microsoft.Extensions.Caching.Memory;
using YoutubeExplode;
using YoutubeExplode.Channels;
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
    private sealed record ArtistVisualMedia(string? AvatarUrl, string? BannerUrl);

    private static readonly HttpClient SharedHttp = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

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
        var cacheKey = $"yt:search:v9:{normalizedQuery.ToLowerInvariant()}:{limit}:{officialOnly}:{baseUrl}";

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
        var albums = await SearchAlbumsAsync(
            string.IsNullOrWhiteSpace(albumHint) ? $"{artist} album" : $"{artist} {albumHint} album",
            artist,
            baseUrl,
            limit: 1,
            maxTracksPerAlbum: maxTracks,
            ct);

        return albums.FirstOrDefault();
    }

    public async Task<IReadOnlyList<YouTubeAlbumSearchResult>> SearchAlbumsAsync(
        string query,
        string? requiredArtist,
        string baseUrl,
        int limit = 6,
        int maxTracksPerAlbum = 10,
        CancellationToken ct = default)
    {
        var cleanQuery = query.Trim();
        if (string.IsNullOrWhiteSpace(cleanQuery))
            return [];

        var cacheKey = $"yt:albums:v9:{cleanQuery.ToLowerInvariant()}:{(requiredArtist ?? string.Empty).ToLowerInvariant()}:{limit}:{maxTracksPerAlbum}:{baseUrl}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubeAlbumSearchResult>? cached) && cached is not null)
            return cached;

        var searchPhrase = cleanQuery.Contains("album", StringComparison.OrdinalIgnoreCase)
            ? cleanQuery
            : $"{cleanQuery} album";

        var candidates = new List<PlaylistSearchResult>();
        await foreach (var pl in _youtube.Search.GetPlaylistsAsync(searchPhrase).WithCancellation(ct))
        {
            candidates.Add(pl);
            if (candidates.Count >= Math.Max(limit * 4, 14))
                break;
        }

        var rankedPlaylists = candidates
            .Select(pl => new
            {
                Playlist = pl,
                Score = ScorePlaylist(pl, requiredArtist ?? string.Empty, cleanQuery)
            })
            .Where(x => x.Score > int.MinValue)
            .OrderByDescending(x => x.Score)
            .Take(limit * 2)
            .ToList();

        var results = new List<YouTubeAlbumSearchResult>();
        var seenAlbumTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in rankedPlaylists)
        {
            if (results.Count >= limit)
                break;

            var pl = item.Playlist;
            var resolvedArtist = !string.IsNullOrWhiteSpace(requiredArtist)
                ? CleanArtist(requiredArtist)
                : CleanArtist(pl.Author?.ChannelTitle ?? string.Empty);

            if (string.IsNullOrWhiteSpace(resolvedArtist))
                resolvedArtist = "Artista";

            var resolvedAlbumTitle = CleanAlbumTitle(pl.Title ?? string.Empty, resolvedArtist);
            if (string.IsNullOrWhiteSpace(resolvedAlbumTitle))
                continue;

            var titleKey = $"{NormalizeForComparison(resolvedArtist)}::{NormalizeForComparison(resolvedAlbumTitle)}";
            if (!seenAlbumTitles.Add(titleKey))
                continue;

            var playlistVideos = new List<PlaylistVideo>();
            await foreach (var vid in _youtube.Playlists.GetVideosAsync(pl.Id).WithCancellation(ct))
            {
                playlistVideos.Add(vid);
                if (playlistVideos.Count >= maxTracksPerAlbum * 2)
                    break;
            }

            var playlistThumbs = pl.Thumbnails?.ToList() ?? [];
            var playlistThumbUrl = playlistThumbs.FirstOrDefault()?.Url;

            var seenTrackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                    parsedArtist = resolvedArtist;

                var canon = BuildCanonicalTrackKey(parsedArtist, parsedTitle);
                if (!seenTrackKeys.Add(canon))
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

                if (tracks.Count >= maxTracksPerAlbum)
                    break;
            }

            if (tracks.Count < 2)
                continue;

            var albumArt = playlistThumbUrl ?? tracks[0].ArtworkUrl;
            results.Add(new YouTubeAlbumSearchResult(
                resolvedAlbumTitle,
                resolvedArtist,
                albumArt,
                tracks
            ));
        }

        cache.Set(cacheKey, (IReadOnlyList<YouTubeAlbumSearchResult>)results, TimeSpan.FromMinutes(20));
        return results;
    }

    public async Task<CatalogSearchOverviewResponse> SearchOverviewAsync(
        string query,
        string baseUrl,
        CancellationToken ct = default)
    {
        var trimmed = query.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return new CatalogSearchOverviewResponse(trimmed, [], [], []);

        var tracksTask = SearchAsync(trimmed, baseUrl, limit: 18, officialOnly: true, ct);
        var albumsTask = SearchAlbumsAsync(trimmed, requiredArtist: null, baseUrl, limit: 6, maxTracksPerAlbum: 10, ct);

        await Task.WhenAll(tracksTask, albumsTask);

        var tracks = await tracksTask;
        var rawAlbums = await albumsTask;

        var artistMap = new Dictionary<string, ArtistCardDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in tracks)
        {
            var artistName = t.Artist.Trim();
            if (string.IsNullOrWhiteSpace(artistName))
                continue;

            if (!artistMap.ContainsKey(artistName))
            {
                artistMap[artistName] = new ArtistCardDto(
                    $"artist-{NormalizeForComparison(artistName).Replace(' ', '-')}",
                    artistName,
                    "Artista",
                    t.ArtworkUrl
                );
            }
        }

        var orderedArtists = artistMap.Values
            .OrderByDescending(a => a.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(a => a.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .Take(6)
            .ToList();

        var resolvedArtists = await Task.WhenAll(
            orderedArtists.Select(async a =>
            {
                var media = await ResolveArtistMediaAsync(a.Name, ct);
                return !string.IsNullOrWhiteSpace(media.AvatarUrl)
                    ? a with { AvatarUrl = media.AvatarUrl }
                    : a;
            }));

        var albums = rawAlbums
            .Select((a, idx) => new RecommendedAlbumResponse(
                $"search-album-{idx}-{NormalizeForComparison(a.AlbumTitle).Replace(' ', '-')}",
                a.AlbumTitle,
                a.Artist,
                a.ArtworkUrl,
                a.Tracks.Count,
                a.Tracks
            ))
            .ToList();

        return new CatalogSearchOverviewResponse(
            trimmed,
            resolvedArtists,
            albums,
            tracks
        );
    }

    public async Task<ArtistProfileResponse> GetArtistProfileAsync(
        string artistName,
        IReadOnlyList<YouTubeCatalogTrack> libraryTracks,
        string baseUrl,
        CancellationToken ct = default)
    {
        var cleanName = CleanArtist(artistName).Trim();
        var cacheKey = $"yt:artist-profile:v11:{cleanName.ToLowerInvariant()}:{baseUrl}";

        if (cache.TryGetValue(cacheKey, out ArtistProfileResponse? cached) && cached is not null)
        {
            return cached with { LibraryTracks = libraryTracks };
        }

        var topTracksTask = SearchAsync($"{cleanName} topic", baseUrl, limit: 12, officialOnly: true, ct);
        var albumsTask = SearchAlbumsAsync($"{cleanName} studio album", cleanName, baseUrl, limit: 6, maxTracksPerAlbum: 10, ct);
        var relatedTask = SearchAsync($"artistas parecidos com {cleanName}", baseUrl, limit: 14, officialOnly: true, ct);
        var mediaTask = ResolveArtistMediaAsync(cleanName, ct);

        await Task.WhenAll(topTracksTask, albumsTask, relatedTask, mediaTask);

        var rawTop = await topTracksTask;
        var rawAlbums = await albumsTask;
        var rawRelated = await relatedTask;
        var media = await mediaTask;

        var topTracks = rawTop
            .Where(t => t.Artist.Contains(cleanName, StringComparison.OrdinalIgnoreCase)
                        || cleanName.Contains(t.Artist, StringComparison.OrdinalIgnoreCase))
            .Take(8)
            .ToList();

        if (topTracks.Count == 0)
            topTracks = rawTop.Take(8).ToList();

        var albums = rawAlbums
            .Select((a, idx) => new RecommendedAlbumResponse(
                $"artist-album-{idx}-{NormalizeForComparison(a.AlbumTitle).Replace(' ', '-')}",
                a.AlbumTitle,
                cleanName,
                a.ArtworkUrl,
                a.Tracks.Count,
                a.Tracks
            ))
            .ToList();

        var albumTrackKeys = albums
            .SelectMany(a => a.Tracks)
            .Select(t => BuildCanonicalTrackKey(t.Artist, t.Title))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var singles = rawTop
            .Where(t => !albumTrackKeys.Contains(BuildCanonicalTrackKey(t.Artist, t.Title)))
            .Take(6)
            .ToList();

        var baseRelated = rawRelated
            .Where(t => !string.IsNullOrWhiteSpace(t.Artist)
                        && !t.Artist.Equals(cleanName, StringComparison.OrdinalIgnoreCase)
                        && !t.Artist.Contains(cleanName, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(t => t.Artist.Trim(), StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .Select(t => new ArtistCardDto(
                $"related-{NormalizeForComparison(t.Artist).Replace(' ', '-')}",
                t.Artist.Trim(),
                "Artista",
                t.ArtworkUrl
            ))
            .ToList();

        var resolvedRelated = await Task.WhenAll(
            baseRelated.Select(async rel =>
            {
                var relMedia = await ResolveArtistMediaAsync(rel.Name, ct);
                return !string.IsNullOrWhiteSpace(relMedia.AvatarUrl)
                    ? rel with { AvatarUrl = relMedia.AvatarUrl }
                    : rel;
            }));

        var fallbackArt = topTracks.FirstOrDefault()?.ArtworkUrl
            ?? albums.FirstOrDefault()?.ArtworkUrl
            ?? string.Empty;

        var heroAvatar = !string.IsNullOrWhiteSpace(media.AvatarUrl) ? media.AvatarUrl : fallbackArt;
        var bannerArt = !string.IsNullOrWhiteSpace(media.BannerUrl) ? media.BannerUrl : heroAvatar;

        var profile = new ArtistProfileResponse(
            cleanName,
            "Artista",
            bannerArt,
            heroAvatar,
            topTracks,
            albums,
            singles,
            libraryTracks,
            resolvedRelated
        );

        cache.Set(cacheKey, profile, TimeSpan.FromMinutes(20));
        return profile;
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

    private async Task<ArtistVisualMedia> ResolveArtistMediaAsync(
        string artistName,
        CancellationToken ct = default)
    {
        var clean = CleanArtist(artistName).Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return new ArtistVisualMedia(null, null);

        var cacheKey = $"yt:artist-media:v2:{clean.ToLowerInvariant()}";
        if (cache.TryGetValue(cacheKey, out ArtistVisualMedia? cached) && cached is not null)
            return cached;

        ChannelSearchResult? bestChannel = null;

        await foreach (var ch in _youtube.Search.GetChannelsAsync(clean).WithCancellation(ct))
        {
            var title = ch.Title ?? string.Empty;
            if (title.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
                continue;

            var normalizedTitle = NormalizeForComparison(title);
            var normalizedArtist = NormalizeForComparison(clean);

            if (normalizedTitle.Equals(normalizedArtist, StringComparison.OrdinalIgnoreCase))
            {
                bestChannel = ch;
                break;
            }

            if (bestChannel is null && normalizedTitle.Contains(normalizedArtist, StringComparison.OrdinalIgnoreCase))
            {
                bestChannel = ch;
            }
        }

        string? avatarUrl = null;
        string? bannerUrl = null;

        if (bestChannel is not null)
        {
            try
            {
                var fullChannel = await _youtube.Channels.GetAsync(bestChannel.Id, ct);
                avatarUrl = fullChannel.Thumbnails
                    .OrderByDescending(t => t.Resolution.Area)
                    .FirstOrDefault()?.Url;
            }
            catch
            {
                avatarUrl = bestChannel.Thumbnails
                    .OrderByDescending(t => t.Resolution.Area)
                    .FirstOrDefault()?.Url;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.youtube.com/channel/{bestChannel.Id.Value}");
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                req.Headers.AcceptLanguage.ParseAdd("pt-BR,pt;q=0.9,en;q=0.8");

                using var res = await SharedHttp.SendAsync(req, ct);
                if (res.IsSuccessStatusCode)
                {
                    var html = await res.Content.ReadAsStringAsync(ct);
                    var bannerMatches = Regex.Matches(
                        html,
                        @"https://yt3\.(?:googleusercontent|ggpht)\.com/[a-zA-Z0-9_\-]+=(?:w\d+-fcrop64=[^""\\]+|w\d+[^""\\]*)",
                        RegexOptions.IgnoreCase);

                    var wideBanner = bannerMatches
                        .Select(m => m.Value.Replace(@"\u0026", "&"))
                        .FirstOrDefault(u =>
                            u.Contains("w2560", StringComparison.OrdinalIgnoreCase) ||
                            u.Contains("w2120", StringComparison.OrdinalIgnoreCase) ||
                            u.Contains("w1707", StringComparison.OrdinalIgnoreCase) ||
                            u.Contains("w1060", StringComparison.OrdinalIgnoreCase));

                    if (!string.IsNullOrWhiteSpace(wideBanner))
                    {
                        bannerUrl = wideBanner;
                    }
                }
            }
            catch
            {
                // Ignora falha de rede e usa fallback abaixo
            }
        }

        if (string.IsNullOrWhiteSpace(avatarUrl) || string.IsNullOrWhiteSpace(bannerUrl))
        {
            try
            {
                var deezerJson = await SharedHttp.GetStringAsync(
                    $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(clean)}&limit=1",
                    ct);

                var picMatch = Regex.Match(deezerJson, @"""picture_xl""\s*:\s*""([^""]+)""");
                if (picMatch.Success)
                {
                    var deezerPic = picMatch.Groups[1].Value.Replace(@"\/", "/");
                    avatarUrl ??= deezerPic;
                    bannerUrl ??= deezerPic;
                }
            }
            catch
            {
                // Ignora se offline
            }
        }

        var media = new ArtistVisualMedia(avatarUrl, bannerUrl);
        if (!string.IsNullOrWhiteSpace(avatarUrl) || !string.IsNullOrWhiteSpace(bannerUrl))
        {
            cache.Set(cacheKey, media, TimeSpan.FromHours(6));
        }

        return media;
    }

    private static int ScorePlaylist(PlaylistSearchResult playlist, string requiredArtist, string cleanQuery)
    {
        var titleLower = (playlist.Title ?? string.Empty).ToLowerInvariant();
        var authorLower = (playlist.Author?.ChannelTitle ?? string.Empty).ToLowerInvariant();

        if (titleLower.Contains("mega mix") || titleLower.Contains("megamix") || titleLower.Contains("compilation"))
            return int.MinValue;

        var score = 0;

        if (!string.IsNullOrWhiteSpace(requiredArtist))
        {
            var artistLower = requiredArtist.ToLowerInvariant();
            if (authorLower.Contains(artistLower) || titleLower.Contains(artistLower))
                score += 80;
            else
                return int.MinValue;
        }
        else if (!string.IsNullOrWhiteSpace(cleanQuery))
        {
            var queryTerms = cleanQuery
                .ToLowerInvariant()
                .Replace("album", string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (queryTerms.Any(t => titleLower.Contains(t) || authorLower.Contains(t)))
                score += 65;
            else
                return int.MinValue;
        }

        if (authorLower.EndsWith(" - topic") || authorLower.Contains("official"))
            score += 40;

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