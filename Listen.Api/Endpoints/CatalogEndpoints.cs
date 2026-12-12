using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Diagnostics;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Endpoints;

public static class CatalogEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/catalog");

        group.MapGet("/trending", async (
            HttpContext http,
            YouTubeProvider youtube,
            TrackRankingService ranker,
            CatalogRepositoryService catalogRepo,
            IMemoryCache cache,
            ILogger<YouTubeProvider> logger,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var cacheKey = $"catalog:trending:v1:{baseUrl}";

            if (cache.TryGetValue(cacheKey, out IReadOnlyList<YouTubeCatalogTrack>? cachedTrending) && cachedTrending is not null)
            {
                logger.LogInformation("Perf.Cache outcome=hit category=trending");
                return Results.Ok(cachedTrending);
            }
            logger.LogInformation("Perf.Cache outcome=miss category=trending");

            var rawCandidates = await youtube.SearchDetailedAsync(
                "top hits brasil oficial topic",
                baseUrl,
                limit: 24,
                officialOnly: true,
                ct);

            var ranked = ranker.RankAndFilter(rawCandidates, query: string.Empty, includeHighConfidence: true);

            try
            {
                await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CatalogTrendingPersistError] {ex.Message}");
            }

            IReadOnlyList<YouTubeCatalogTrack> tracks = ranked.Count > 0
                ? ranked.Take(20).Select(r => r.Track).ToList()
                : rawCandidates.Select(c => c.Track).Take(20).ToList();

            if (tracks.Count > 0)
            {
                cache.Set(cacheKey, tracks, TimeSpan.FromMinutes(10));
            }

            return Results.Ok(tracks);
        });

        group.MapGet("/search", async (
            string q,
            HttpContext http,
            YouTubeProvider youtube,
            TrackRankingService ranker,
            CatalogRepositoryService catalogRepo,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.Ok(Array.Empty<YouTubeCatalogTrack>());

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";

            try
            {
                var cachedTracks = await catalogRepo.GetCachedTracksAsync(q, baseUrl, limit: 24, ct);
                if (cachedTracks.Count >= 6)
                    return Results.Ok(cachedTracks);

                var rawCandidates = await youtube.SearchDetailedAsync(q, baseUrl, limit: 24, officialOnly: true, ct);
                var ranked = ranker.RankAndFilter(rawCandidates, q, includeHighConfidence: true);

                try
                {
                    await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[CatalogSearchPersistError] {ex.Message}");
                }

                return Results.Ok(ranked.Select(r => r.Track).ToList());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Results.Empty;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CatalogSearchError] {ex.Message}");
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        group.MapGet("/search/stream", async (
            string q,
            HttpContext http,
            YouTubeProvider youtube,
            TrackRankingService ranker,
            CatalogRepositoryService catalogRepo,
            ILogger<YouTubeProvider> logger,
            CancellationToken ct) =>
        {
            var trimmed = (q ?? string.Empty).Trim();
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache,no-transform";
            http.Response.Headers.Connection = "keep-alive";

            async Task WriteEventAsync(string eventName, object payload, CancellationToken token)
            {
                if (token.IsCancellationRequested) return;
                var serializeTimer = Stopwatch.StartNew();
                var json = JsonSerializer.Serialize(payload, SseJsonOptions);
                serializeTimer.Stop();
                logger.LogInformation("Perf.Serialization event={Event} elapsed_ms={ElapsedMs:F1} bytes={Bytes}",
                    eventName, serializeTimer.Elapsed.TotalMilliseconds, System.Text.Encoding.UTF8.GetByteCount(json));
                await http.Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", token);
                await http.Response.Body.FlushAsync(token);
            }

            if (trimmed.Length < 2)
            {
                await WriteEventAsync("tracks", Array.Empty<YouTubeCatalogTrack>(), ct);
                await WriteEventAsync("albums", Array.Empty<object>(), ct);
                await WriteEventAsync("artists", Array.Empty<object>(), ct);
                await WriteEventAsync("done", new { query = trimmed }, ct);
                return;
            }

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            using var writeLock = new SemaphoreSlim(1, 1);

            async Task SafeEmitAsync(string eventName, object payload)
            {
                if (ct.IsCancellationRequested) return;
                await writeLock.WaitAsync(ct);
                try
                {
                    await WriteEventAsync(eventName, payload, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                finally
                {
                    writeLock.Release();
                }
            }

            var tracksTask = Task.Run(async () =>
            {
                try
                {
                    var cachedTracks = await catalogRepo.GetCachedTracksAsync(trimmed, baseUrl, limit: 24, ct);
                    if (cachedTracks.Count >= 6)
                    {
                        await SafeEmitAsync("tracks", cachedTracks);
                        return cachedTracks;
                    }

                    var rawCandidates = await youtube.SearchDetailedAsync(trimmed, baseUrl, limit: 18, officialOnly: true, ct);
                    var ranked = ranker.RankAndFilter(rawCandidates, trimmed, includeHighConfidence: true);
                    var filteredTracks = ranked.Select(r => r.Track).ToList();

                    await SafeEmitAsync("tracks", filteredTracks);

                    try
                    {
                        await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[CatalogStreamPersistError] {ex.Message}");
                    }

                    return (IReadOnlyList<YouTubeCatalogTrack>)filteredTracks;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return (IReadOnlyList<YouTubeCatalogTrack>)[];
                }
                catch
                {
                    await SafeEmitAsync("tracks", Array.Empty<YouTubeCatalogTrack>());
                    return (IReadOnlyList<YouTubeCatalogTrack>)[];
                }
            }, ct);

            var albumsTask = Task.Run(async () =>
            {
                try
                {
                    var rawAlbums = await youtube.SearchAlbumsAsync(
                        $"{trimmed} album",
                        requiredArtist: null,
                        baseUrl,
                        limit: 12,
                        maxTracksPerAlbum: 50,
                        ct);

                    var mappedAlbums = YouTubeProvider.MapSearchAlbums(rawAlbums);
                    await SafeEmitAsync("albums", mappedAlbums);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch
                {
                    await SafeEmitAsync("albums", Array.Empty<object>());
                }
            }, ct);

            var artistsTask = Task.Run(async () =>
            {
                try
                {
                    var tracksForArtists = await tracksTask;
                    if (ct.IsCancellationRequested) return;

                    var artists = await youtube.BuildArtistCardsFromTracksAsync(trimmed, tracksForArtists, ct);
                    await SafeEmitAsync("artists", artists);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch
                {
                    await SafeEmitAsync("artists", Array.Empty<object>());
                }
            }, ct);

            await Task.WhenAll(tracksTask, albumsTask, artistsTask);
            await SafeEmitAsync("done", new { query = trimmed });
        });

        group.MapGet("/search/overview", async (
            string q,
            HttpContext http,
            YouTubeProvider youtube,
            TrackRankingService ranker,
            CatalogRepositoryService catalogRepo,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";

            try
            {
                IReadOnlyList<YouTubeSearchCandidate> candidates = [];
                IReadOnlyList<YouTubeCatalogTrack> tracks = [];
                var overview = await youtube.SearchOverviewAsync(q ?? string.Empty, baseUrl, async () =>
                {
                    if (string.IsNullOrWhiteSpace(q)) return tracks;
                    candidates = await youtube.SearchDetailedAsync(q, baseUrl, limit: 24, officialOnly: true, ct);
                    var ranked = ranker.RankAndFilter(candidates, q, includeHighConfidence: true);
                    try
                    {
                        await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[CatalogOverviewPersistError] {ex.Message}");
                    }

                    tracks = ranked.Count > 0
                        ? ranked.Select(r => r.Track).ToList()
                        : candidates.Select(candidate => candidate.Track).ToList();
                    return tracks;
                }, ct);
                return Results.Ok(overview);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Results.Empty;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CatalogOverviewError] {ex.Message}");
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        group.MapGet("/artist/{name}", async (
            string name,
            HttpContext http,
            ListenDbContext db,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var decodedName = Uri.UnescapeDataString(name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(decodedName))
                return Results.BadRequest(new { message = "Nome do artista obrigatório." });

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var libraryTracks = new List<YouTubeCatalogTrack>();

            var sub = http.User.FindFirstValue(ClaimTypes.NameIdentifier)
                      ?? http.User.FindFirstValue("sub");

            if (Guid.TryParse(sub, out var userId))
            {
                var signals = await db.UserTrackSignals
                    .AsNoTracking()
                    .Where(s => s.UserId == userId
                                && (s.IsLiked || s.PlayCount > 0)
                                && EF.Functions.ILike(s.Artist, $"%{decodedName}%"))
                    .OrderByDescending(s => s.IsLiked)
                    .ThenByDescending(s => s.PlayCount)
                    .Take(8)
                    .ToListAsync(ct);

                libraryTracks = signals.Select(s => new YouTubeCatalogTrack(
                    s.Provider,
                    s.ExternalId,
                    s.Title,
                    s.Artist,
                    s.Album,
                    s.DurationSeconds,
                    s.ArtworkUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{s.ExternalId}"
                )).ToList();
            }

            var profile = await youtube.GetArtistProfileAsync(decodedName, libraryTracks, baseUrl, ct);
            return Results.Ok(profile);
        });

        group.MapGet("/lyrics", async (
            string? title,
            string? artist,
            int? durationSeconds,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var response = await youtube.GetLyricsAsync(title, artist, durationSeconds, ct);
            return Results.Ok(response);
        });

        group.MapGet("/stream/{videoId}", async (
            string videoId,
            string? download,
            HttpContext http,
            YouTubeProvider youtube,
            IHttpClientFactory httpClientFactory,
            CancellationToken ct) =>
        {
            var cleanId = Uri.UnescapeDataString(videoId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanId))
                return Results.BadRequest(new { message = "ID do vídeo obrigatório." });

            var isDownload = !string.IsNullOrWhiteSpace(download)
                && (string.Equals(download, "1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(download, "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(download, "yes", StringComparison.OrdinalIgnoreCase));

            var streamUrl = await youtube.GetAudioStreamUrlAsync(cleanId, ct);
            if (string.IsNullOrWhiteSpace(streamUrl))
            {
                return Results.Json(
                    new { message = "Stream bloqueado (403) ou indisponível no servidor Render." },
                    statusCode: StatusCodes.Status502BadGateway);
            }

            try
            {
                var client = httpClientFactory.CreateClient("YoutubeExplode");
                using var request = new HttpRequestMessage(HttpMethod.Get, streamUrl);
                request.Headers.Referrer = new Uri("https://www.youtube.com/");

                if (http.Request.Headers.TryGetValue("Range", out var rangeHeader) && !string.IsNullOrWhiteSpace(rangeHeader))
                {
                    request.Headers.TryAddWithoutValidation("Range", rangeHeader.ToString());
                }

                var upstream = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (upstream.IsSuccessStatusCode || upstream.StatusCode == HttpStatusCode.PartialContent)
                {
                    var contentType = upstream.Content.Headers.ContentType?.ToString() ?? "audio/mp4";
                    var ext = contentType.Contains("mp4", StringComparison.OrdinalIgnoreCase)
                        ? "m4a"
                        : contentType.Contains("mpeg", StringComparison.OrdinalIgnoreCase)
                            ? "mp3"
                            : contentType.Contains("ogg", StringComparison.OrdinalIgnoreCase)
                                ? "ogg"
                                : "webm";

                    http.Response.StatusCode = (int)upstream.StatusCode;

                    if (isDownload)
                    {
                        http.Response.Headers.ContentDisposition = $"attachment; filename=\"{cleanId}.{ext}\"";
                    }

                    http.Response.Headers.AccessControlExposeHeaders = "Content-Disposition, Content-Length, Content-Type, Content-Range, Accept-Ranges";
                    http.Response.Headers.AcceptRanges = "bytes";

                    if (upstream.Content.Headers.ContentRange is not null)
                    {
                        http.Response.Headers.ContentRange = upstream.Content.Headers.ContentRange.ToString();
                    }

                    if (upstream.Content.Headers.ContentLength is long len && len > 0)
                    {
                        http.Response.ContentLength = len;
                    }

                    var bodyStream = await upstream.Content.ReadAsStreamAsync(ct);
                    return Results.Stream(bodyStream, contentType: contentType, enableRangeProcessing: false);
                }

                Console.Error.WriteLine($"[CatalogStreamUpstreamStatus:{cleanId}] {(int)upstream.StatusCode} {upstream.ReasonPhrase}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CatalogStreamProxyError:{cleanId}] {ex.Message}");
            }

            return Results.Redirect(streamUrl);
        });

        return app;
    }
}

public sealed record LyricLineDto(double? TimeSeconds, string Text);

public sealed record TrackLyricsResponse(bool Found, bool Synced, IReadOnlyList<LyricLineDto> Lines);
