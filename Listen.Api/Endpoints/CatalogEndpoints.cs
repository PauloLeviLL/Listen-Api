using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Diagnostics;
using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Performance;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Endpoints;

public static class CatalogEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web);

    internal const string TrendingCacheKey = "catalog:trending:v2";

    internal static IReadOnlyList<YouTubeCatalogTrack> RebindTrackStreamUrls(
        IReadOnlyList<YouTubeCatalogTrack> tracks,
        string baseUrl)
    {
        if (tracks.Count == 0)
            return tracks;

        return tracks
            .Select(track => track with
            {
                StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(
                    baseUrl, track.Provider, track.ExternalId)
            })
            .ToList();
    }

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

            if (cache.TryGetValue(TrendingCacheKey, out IReadOnlyList<YouTubeCatalogTrack>? cachedTrending) && cachedTrending is not null)
            {
                logger.LogInformation("Perf.Cache correlation_id={CorrelationId} outcome=hit category=trending",
                    PerformanceCorrelation.CurrentId);
                return Results.Ok(RebindTrackStreamUrls(cachedTrending, baseUrl));
            }
            logger.LogInformation("Perf.Cache correlation_id={CorrelationId} outcome=miss category=trending",
                PerformanceCorrelation.CurrentId);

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
                cache.Set(TrendingCacheKey, RebindTrackStreamUrls(tracks, string.Empty), TimeSpan.FromMinutes(10));
            }

            return Results.Ok(RebindTrackStreamUrls(tracks, baseUrl));
        });

        group.MapGet("/search", async (
            string q,
            HttpContext http,
            YouTubeProvider youtube,
            TrackRankingService ranker,
            CatalogRepositoryService catalogRepo,
            ILogger<YouTubeProvider> logger,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.Ok(Array.Empty<YouTubeCatalogTrack>());

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";

            try
            {
                var cachedCandidates = await catalogRepo.GetCachedRankedTracksAsync(q, baseUrl, ranker, limit: 24, ct);
                if (TrackRankingService.HasSixStrongLocalMatches(cachedCandidates, q))
                    return Results.Ok(ranker.ComposeSearchResults(cachedCandidates, [], limit: 24));

                var rawCandidates = await SearchTrackCandidatesAsync(youtube, q, baseUrl, limit: 24, logger, ct);
                var ranked = ranker.RankAndFilter(rawCandidates, q, includeHighConfidence: true);

                try
                {
                    await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[CatalogSearchPersistError] {ex.Message}");
                }

                var composed = ranker.ComposeSearchResults(cachedCandidates, ranked, limit: 24);
                return Results.Ok(composed);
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
            IServiceScopeFactory scopeFactory,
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
                logger.LogInformation("Perf.Serialization correlation_id={CorrelationId} event={Event} elapsed_ms={ElapsedMs:F1} bytes={Bytes}",
                    PerformanceCorrelation.CurrentId, eventName, serializeTimer.Elapsed.TotalMilliseconds, System.Text.Encoding.UTF8.GetByteCount(json));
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
            Task persistTask = Task.CompletedTask;
            var catalogArtistsTask = Task.Run(async () =>
            {
                await using var artistScope = scopeFactory.CreateAsyncScope();
                var artistRepository = artistScope.ServiceProvider.GetRequiredService<CatalogRepositoryService>();
                return await artistRepository.SearchCatalogArtistsAsync(trimmed, limit: 8, ct);
            }, ct);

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
                IReadOnlyList<RankedCandidate> cachedCandidates = [];
                try
                {
                    cachedCandidates = await catalogRepo.GetCachedRankedTracksAsync(trimmed, baseUrl, ranker, limit: 24, ct);
                    var cachedTracks = ranker.ComposeSearchResults(cachedCandidates, [], limit: 24);
                    if (cachedTracks.Count > 0)
                    {
                        await SafeEmitAsync("tracks", cachedTracks);
                    }
                    if (TrackRankingService.HasSixStrongLocalMatches(cachedCandidates, trimmed))
                    {
                        return cachedTracks;
                    }

                    var rawCandidates = await SearchTrackCandidatesAsync(youtube, trimmed, baseUrl, limit: 18, logger, ct);
                    var ranked = ranker.RankAndFilter(rawCandidates, trimmed, includeHighConfidence: true);
                    var filteredTracks = ranker.ComposeSearchResults(cachedCandidates, ranked, limit: 24);

                    if (ranked.Count > 0 || cachedTracks.Count == 0)
                    {
                        await SafeEmitAsync("tracks", filteredTracks);
                    }

                    // Persistência usa escopo próprio e começa depois da emissão dos resultados.
                    if (ranked.Count > 0)
                    {
                        persistTask = PersistCandidatesAsync(scopeFactory, ranked, ct, logger);
                    }

                    return (IReadOnlyList<YouTubeCatalogTrack>)filteredTracks;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return (IReadOnlyList<YouTubeCatalogTrack>)[];
                }
                catch
                {
                    var cachedTracks = cachedCandidates
                        .Where(candidate => CatalogPlaybackReference.HasPlayableYouTubeReference(candidate.Track))
                        .Select(candidate => candidate.Track)
                        .ToList();
                    await SafeEmitAsync("tracks", cachedTracks);
                    return cachedTracks;
                }
            }, ct);

            var albumsTask = Task.Run(async () =>
            {
                try
                {
                    var mappedAlbums = await youtube.SearchAlbumMetadataAsync(
                        trimmed,
                        baseUrl,
                        limit: 12,
                        ct);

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

            var deezerArtistsTask = Task.Run(async () =>
            {
                try
                {
                    return await youtube.SearchArtistMetadataAsync(trimmed, limit: 8, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Perf.CatalogArtistSearch correlation_id={CorrelationId} source=deezer outcome=failed error_type={ErrorType}",
                        PerformanceCorrelation.CurrentId, ex.GetType().Name);
                    return (IReadOnlyList<ArtistCardDto>)[];
                }
            }, ct);

            var artistsTask = Task.Run(async () =>
            {
                try
                {
                    await CatalogArtistSearchFlow.StreamProgressiveAsync(
                        trimmed,
                        catalogArtistsTask,
                        () => deezerArtistsTask,
                        async () =>
                        {
                            var tracksForArtists = await tracksTask;
                            return ct.IsCancellationRequested
                                ? (IReadOnlyList<ArtistCardDto>)[]
                                : await youtube.BuildArtistCardsFromTracksAsync(trimmed, tracksForArtists, ct);
                        },
                        artists => SafeEmitAsync("artists", artists),
                        logger,
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Perf.CatalogArtistSearch correlation_id={CorrelationId} outcome=stream_failed error_type={ErrorType}",
                        PerformanceCorrelation.CurrentId, ex.GetType().Name);
                }
            }, ct);

            await Task.WhenAll(tracksTask, albumsTask, artistsTask);
            await SafeEmitAsync("done", new { query = trimmed });
            await persistTask;
        });

        group.MapGet("/search/overview", async (
            string q,
            HttpContext http,
            YouTubeProvider youtube,
            TrackRankingService ranker,
            CatalogRepositoryService catalogRepo,
            IServiceScopeFactory scopeFactory,
            ILogger<YouTubeProvider> logger,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";

            try
            {
                IReadOnlyList<YouTubeCatalogTrack> tracks = [];
                var catalogArtistsTask = Task.Run(async () =>
                {
                    await using var artistScope = scopeFactory.CreateAsyncScope();
                    var artistRepository = artistScope.ServiceProvider.GetRequiredService<CatalogRepositoryService>();
                    return await artistRepository.SearchCatalogArtistsAsync(q ?? string.Empty, limit: 8, ct);
                }, ct);
                var deezerArtistsTask = Task.Run(async () =>
                {
                    try
                    {
                        return await youtube.SearchArtistMetadataAsync(q ?? string.Empty, limit: 8, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning("Perf.CatalogArtistSearch correlation_id={CorrelationId} source=deezer outcome=failed error_type={ErrorType}",
                            PerformanceCorrelation.CurrentId, ex.GetType().Name);
                        return (IReadOnlyList<ArtistCardDto>)[];
                    }
                }, ct);
                var overviewTask = youtube.SearchOverviewAsync(q ?? string.Empty, baseUrl, async () =>
                {
                    tracks = await ResolveOverviewTracksAsync(
                        q ?? string.Empty,
                        baseUrl,
                        ranker,
                        catalogRepo,
                        (query, url, limit, token) => SearchTrackCandidatesAsync(youtube, query, url, limit, logger, token),
                        ct);
                    return tracks;
                }, ct);
                var overview = await overviewTask;
                var deezerArtists = await deezerArtistsTask;
                IReadOnlyList<ArtistCardDto> localArtists = [];
                try
                {
                    localArtists = await catalogArtistsTask;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Perf.CatalogArtistSearch correlation_id={CorrelationId} outcome=local_failed error_type={ErrorType}",
                        PerformanceCorrelation.CurrentId, ex.GetType().Name);
                }

                overview = overview with
                {
                    Artists = CatalogRepositoryService.MergeArtistSearchResults(
                        q ?? string.Empty, localArtists, deezerArtists.Concat(overview.Artists), limit: 12)
                };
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
            string name, HttpContext http, ListenDbContext db, YouTubeProvider youtube,
            ILogger<YouTubeProvider> logger, CancellationToken ct) =>
            await HandleArtistProfileAsync(name, [], http, db, youtube, logger, ct));

        group.MapPost("/artist/{name}", async (
            string name, ArtistProfileSeedRequest request, HttpContext http, ListenDbContext db,
            YouTubeProvider youtube, ILogger<YouTubeProvider> logger, CancellationToken ct) =>
            await HandleArtistProfileAsync(name, request.Tracks ?? [], http, db, youtube, logger, ct));

        group.MapGet("/artist/{name}/albums", async (
            string name, HttpContext http, YouTubeProvider youtube, ILogger<YouTubeProvider> logger, CancellationToken ct) =>
        {
            var timer = Stopwatch.StartNew();
            var cleanName = Uri.UnescapeDataString(name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanName))
                return Results.BadRequest(new { message = "Nome do artista obrigatório." });

            logger.LogInformation("Perf.ArtistAlbumsEndpoint correlation_id={CorrelationId} outcome=request_started artist={Artist}",
                PerformanceCorrelation.CurrentId, cleanName);
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            try
            {
                var albums = await youtube.GetArtistAlbumsAsync(cleanName, baseUrl, ct);
                timer.Stop();
                logger.LogInformation("Perf.ArtistAlbumsEndpoint correlation_id={CorrelationId} outcome=completed artist={Artist} albums={AlbumCount} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, cleanName, albums.Count, timer.Elapsed.TotalMilliseconds);
                return Results.Ok(albums);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException ex)
            {
                timer.Stop();
                logger.LogWarning(ex, "Perf.ArtistAlbumsEndpoint correlation_id={CorrelationId} outcome=timeout artist={Artist} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, cleanName, timer.Elapsed.TotalMilliseconds);
                return Results.Problem("Os metadados da discografia demoraram demais para responder.", statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (Exception ex)
            {
                timer.Stop();
                logger.LogWarning(ex, "Perf.ArtistAlbumsEndpoint correlation_id={CorrelationId} outcome=provider_error artist={Artist} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, cleanName, timer.Elapsed.TotalMilliseconds);
                return Results.Problem("Não foi possível consultar a discografia neste momento.", statusCode: StatusCodes.Status502BadGateway);
            }
        });

        group.MapGet("/albums/resolve-tracks", async (
            string artist,
            string album,
            HttpContext http,
            YouTubeProvider youtube,
            ILogger<YouTubeProvider> logger,
            CancellationToken ct) =>
        {
            var timer = Stopwatch.StartNew();
            try
            {
                if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album))
                    return Results.BadRequest(new { message = "artist e album são obrigatórios." });
                if (artist.Length > 200 || album.Length > 200)
                    return Results.BadRequest(new { message = "Parâmetros muito longos." });

                var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
                var candidates = await youtube.GetArtistAlbumsAsync(artist.Trim(), baseUrl, ct);
                var matches = candidates.Where(c =>
                    string.Equals(c.Artist.Trim(), artist.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.Title.Trim(), album.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(c.SourceProvider) &&
                    !string.IsNullOrWhiteSpace(c.SourceAlbumId)).ToList();

                if (matches.Count != 1)
                {
                    return Results.Ok(new AlbumTracklistResponse("not_found", 0, Array.Empty<YouTubeCatalogTrack>()));
                }

                var chosen = matches[0];
                var result = await youtube.GetAlbumTracksAsync(chosen.SourceProvider!, chosen.SourceAlbumId!, artist.Trim(), album.Trim(), baseUrl, ct);
                timer.Stop();
                logger.LogInformation("Perf.AlbumResolveEndpoint correlation_id={CorrelationId} outcome={Outcome} tracks={TrackCount}",
                    PerformanceCorrelation.CurrentId, result.Status, result.Tracks.Count);
                return Results.Ok(result);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Perf.AlbumResolveEndpoint outcome=error");
                return Results.Problem("Não foi possível resolver a tracklist.", statusCode: StatusCodes.Status502BadGateway);
            }
        });
        group.MapGet("/albums/{provider}/{albumId}/tracks", async (
            string provider,
            string albumId,
            string artist,
            string album,
            HttpContext http,
            YouTubeProvider youtube,
            ILogger<YouTubeProvider> logger,
            CancellationToken ct) =>
        {
            var timer = Stopwatch.StartNew();
            try
            {
                var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
                var result = await youtube.GetAlbumTracksAsync(provider, albumId, artist, album, baseUrl, ct);
                timer.Stop();
                logger.LogInformation("Perf.AlbumTracklistEndpoint correlation_id={CorrelationId} provider={Provider} outcome={Outcome} tracks={TrackCount} expected={ExpectedTracks} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, provider, result.Status, result.Tracks.Count, result.ExpectedTracks, timer.Elapsed.TotalMilliseconds);
                return Results.Ok(result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (TimeoutException ex)
            {
                logger.LogWarning(ex, "Perf.AlbumTracklistEndpoint correlation_id={CorrelationId} outcome=timeout provider={Provider} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, provider, timer.Elapsed.TotalMilliseconds);
                return Results.Problem("A tracklist demorou demais para carregar.", statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Perf.AlbumTracklistEndpoint correlation_id={CorrelationId} outcome=provider_error provider={Provider} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, provider, timer.Elapsed.TotalMilliseconds);
                return Results.Problem("Não foi possível carregar a tracklist neste momento.", statusCode: StatusCodes.Status502BadGateway);
            }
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
            ILogger<YouTubeProvider> logger,
            CancellationToken ct) =>
        {
            var cleanId = Uri.UnescapeDataString(videoId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanId))
                return Results.BadRequest(new { message = "ID do vídeo obrigatório." });

            var isDownload = !string.IsNullOrWhiteSpace(download)
                && (string.Equals(download, "1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(download, "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(download, "yes", StringComparison.OrdinalIgnoreCase));

            // Download offline: prefere MP3 192 kbps convertido (yt-dlp + FFmpeg).
            // Qualquer falha aqui cai para o fluxo atual de proxy/redirect abaixo,
            // sem afetar a reprodução (sem download=1 o comportamento é o mesmo).
            if (isDownload)
            {
                string? mp3Path;
                try
                {
                    mp3Path = await youtube.TryExtractConvertedMp3Async(cleanId, ct);
                }
                catch (YouTubeTemporarilyUnavailableException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "YouTube temporariamente indisponível.", detail: ex.Message);
                }
                if (!string.IsNullOrWhiteSpace(mp3Path) && File.Exists(mp3Path))
                {
                    http.Response.Headers.AccessControlExposeHeaders = "Content-Disposition, Content-Length, Content-Type";
                    return Results.File(mp3Path, contentType: "audio/mpeg", fileDownloadName: $"{cleanId}.mp3", enableRangeProcessing: false);
                }
            }

            string? streamUrl;
            try
            {
                streamUrl = await youtube.GetAudioStreamUrlAsync(cleanId, ct);
            }
            catch (YouTubeTemporarilyUnavailableException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "YouTube temporariamente indisponível.", detail: ex.Message);
            }
            if (string.IsNullOrWhiteSpace(streamUrl))
            {
                return Results.Json(
                    new { message = "Stream bloqueado (403) ou indisponível no servidor Render." },
                    statusCode: StatusCodes.Status502BadGateway);
            }

            return await ProxyResolvedStreamAsync(
                http,
                httpClientFactory,
                logger,
                cleanId,
                streamUrl,
                isDownload,
                ct);
        });

        return app;
    }

    internal static async Task<IResult> ProxyResolvedStreamAsync(
        HttpContext http,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        string cleanId,
        string streamUrl,
        bool isDownload,
        CancellationToken ct)
    {
        HttpResponseMessage? upstream = null;
        var responseRegisteredForDisposal = false;
        try
        {
            var client = httpClientFactory.CreateClient("YoutubeExplode");
            using var request = new HttpRequestMessage(HttpMethod.Get, streamUrl);
            request.Headers.Referrer = new Uri("https://www.youtube.com/");

            if (http.Request.Headers.TryGetValue("Range", out var rangeHeader) && !string.IsNullOrWhiteSpace(rangeHeader))
            {
                request.Headers.TryAddWithoutValidation("Range", rangeHeader.ToString());
            }

            upstream = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (upstream.StatusCode == HttpStatusCode.TooManyRequests)
            {
                logger.LogWarning(
                    "Catalog stream upstream rate limited. correlation_id={CorrelationId} video_id={VideoId}",
                    PerformanceCorrelation.CurrentId,
                    cleanId);
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "YouTube temporariamente indisponível.");
            }

            if (!upstream.IsSuccessStatusCode && upstream.StatusCode != HttpStatusCode.PartialContent)
            {
                logger.LogWarning(
                    "Catalog stream upstream failed. correlation_id={CorrelationId} video_id={VideoId} status_code={StatusCode}",
                    PerformanceCorrelation.CurrentId,
                    cleanId,
                    (int)upstream.StatusCode);
                return Results.Problem(
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Falha ao obter o áudio do provedor.");
            }

            var contentType = upstream.Content.Headers.ContentType?.ToString() ?? "audio/mp4";
            var ext = contentType.Contains("mp4", StringComparison.OrdinalIgnoreCase)
                ? "m4a"
                : contentType.Contains("mpeg", StringComparison.OrdinalIgnoreCase)
                    ? "mp3"
                    : contentType.Contains("ogg", StringComparison.OrdinalIgnoreCase)
                        ? "ogg"
                        : "webm";

            var bodyStream = await upstream.Content.ReadAsStreamAsync(ct);
            http.Response.RegisterForDispose(upstream);
            responseRegisteredForDisposal = true;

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

            return Results.Stream(bodyStream, contentType: contentType, enableRangeProcessing: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || http.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (YouTubeRateLimitCircuitOpenException ex)
        {
            logger.LogWarning(
                "Catalog stream upstream rate limited. correlation_id={CorrelationId} video_id={VideoId}",
                PerformanceCorrelation.CurrentId,
                cleanId);
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "YouTube temporariamente indisponível.",
                detail: ex.RetryAfter is null ? null : "Tente novamente mais tarde.");
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Catalog stream proxy failed. correlation_id={CorrelationId} video_id={VideoId} error_type={ErrorType}",
                PerformanceCorrelation.CurrentId,
                cleanId,
                ex.GetType().Name);
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Falha ao obter o áudio do provedor.");
        }
        finally
        {
            if (!responseRegisteredForDisposal)
            {
                upstream?.Dispose();
            }
        }
    }

    internal static async Task<IReadOnlyList<YouTubeCatalogTrack>> ResolveOverviewTracksAsync(
        string query,
        string baseUrl,
        TrackRankingService ranker,
        CatalogRepositoryService catalogRepo,
        Func<string, string, int, CancellationToken, Task<IReadOnlyList<YouTubeSearchCandidate>>> externalSearch,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var cachedCandidates = await catalogRepo.GetCachedRankedTracksAsync(
            query, baseUrl, ranker, limit: 24, ct);
        if (TrackRankingService.HasSixStrongLocalMatches(cachedCandidates, query))
        {
            return ranker.ComposeSearchResults(cachedCandidates, [], limit: 24);
        }

        var candidates = await externalSearch(query, baseUrl, 24, ct);
        var ranked = ranker.RankAndFilter(candidates, query, includeHighConfidence: true);
        if (ranked.Count > 0)
        {
            try
            {
                await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CatalogOverviewPersistError] {ex.Message}");
            }
        }

        return ranker.ComposeSearchResults(cachedCandidates, ranked, limit: 24);
    }

    internal static async Task<IReadOnlyList<YouTubeSearchCandidate>> SearchTrackCandidatesAsync(
        YouTubeProvider youtube,
        string query,
        string baseUrl,
        int limit,
        ILogger logger,
        CancellationToken ct)
    {
        var ytTask = Task.Run(async () =>
        {
            try
            {
                return await youtube.SearchDetailedAsync(query, baseUrl, limit: limit, officialOnly: true, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Perf.TrackDiscovery source=youtube outcome=failed error={ErrorType}", ex.GetType().Name);
                return (IReadOnlyList<YouTubeSearchCandidate>)[];
            }
        }, ct);

        var metadataTask = Task.Run(async () =>
        {
            try
            {
                return await youtube.SearchTrackMetadataAsync(query, limit: limit, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Perf.TrackDiscovery source=deezer outcome=failed error={ErrorType}", ex.GetType().Name);
                return (IReadOnlyList<YouTubeSearchCandidate>)[];
            }
        }, ct);

        await Task.WhenAll(ytTask, metadataTask);
        return (await ytTask).Concat(await metadataTask).ToList();
    }

    private static async Task PersistCandidatesAsync(
        IServiceScopeFactory scopeFactory,
        IReadOnlyList<RankedCandidate> ranked,
        CancellationToken ct,
        ILogger logger)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<CatalogRepositoryService>();
            await repository.PersistRankedCandidatesAsync(ranked, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CatalogPersistenceDiagnostics.LogFailure(logger, ex);
        }
    }

    private static async Task<IResult> HandleArtistProfileAsync(
        string name,
        IReadOnlyList<YouTubeCatalogTrack> seedTracks,
        HttpContext http,
        ListenDbContext db,
        YouTubeProvider youtube,
        ILogger<YouTubeProvider> logger,
        CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var decodedName = Uri.UnescapeDataString(name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(decodedName))
            return Results.BadRequest(new { message = "Nome do artista obrigatório." });

        var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
        var sub = http.User.FindFirstValue(ClaimTypes.NameIdentifier)
                  ?? http.User.FindFirstValue("sub");

        async Task<List<YouTubeCatalogTrack>> LoadLibraryTracksAsync()
        {
            if (!Guid.TryParse(sub, out var userId)) return [];
            using var dbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dbCts.CancelAfter(TimeSpan.FromSeconds(2));
            var dbTimer = Stopwatch.StartNew();
            try
            {
                var signals = await db.UserTrackSignals
                    .AsNoTracking()
                    .Where(s => s.UserId == userId
                                && (s.IsLiked || s.PlayCount > 0)
                                && EF.Functions.ILike(s.Artist, $"%{decodedName}%"))
                    .OrderByDescending(s => s.IsLiked)
                    .ThenByDescending(s => s.PlayCount)
                    .Take(8)
                    .ToListAsync(dbCts.Token);
                dbTimer.Stop();
                logger.LogInformation("Perf.ArtistProfileEndpoint correlation_id={CorrelationId} stage=library_db outcome=completed artist={Artist} tracks={TrackCount} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, decodedName, signals.Count, dbTimer.Elapsed.TotalMilliseconds);
                return MapArtistLibraryTracks(signals, baseUrl);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                dbTimer.Stop();
                logger.LogWarning("Perf.ArtistProfileEndpoint correlation_id={CorrelationId} stage=library_db outcome=timeout artist={Artist} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, decodedName, dbTimer.Elapsed.TotalMilliseconds);
                return [];
            }
            catch (Exception ex)
            {
                dbTimer.Stop();
                logger.LogWarning("Perf.ArtistProfileEndpoint correlation_id={CorrelationId} stage=library_db outcome=failed artist={Artist} error={ErrorType} duration_ms={DurationMs:F1}",
                    PerformanceCorrelation.CurrentId, decodedName, ex.GetType().Name, dbTimer.Elapsed.TotalMilliseconds);
                return [];
            }
        }
        var libraryTask = LoadLibraryTracksAsync();

        var trustedSeedTracks = FilterTrustedArtistSeedTracks(seedTracks, decodedName, baseUrl);

        logger.LogInformation("Perf.ArtistProfileEndpoint correlation_id={CorrelationId} outcome=provider_started artist={Artist} seeds={SeedCount}",
            PerformanceCorrelation.CurrentId, decodedName, trustedSeedTracks.Count);
        var profileTask = youtube.GetArtistProfileAsync(decodedName, [], baseUrl, ct, trustedSeedTracks);
        await Task.WhenAll(profileTask, libraryTask);
        var libraryTracks = await libraryTask;
        var profile = (await profileTask) with { LibraryTracks = libraryTracks };
        timer.Stop();
        logger.LogInformation("Perf.ArtistProfileEndpoint correlation_id={CorrelationId} outcome=completed artist={Artist} tracks={TrackCount} singles={SingleCount} albums={AlbumCount} duration_ms={DurationMs:F1}",
            PerformanceCorrelation.CurrentId, decodedName, profile.TopTracks.Count, profile.Singles.Count,
            profile.Albums.Count, timer.Elapsed.TotalMilliseconds);
        return Results.Ok(profile);
    }

    internal static List<YouTubeCatalogTrack> MapArtistLibraryTracks(
        IEnumerable<Listen.Api.Domain.UserTrackSignal> signals,
        string baseUrl) =>
        signals
            .Select(s => new YouTubeCatalogTrack(
                s.Provider,
                s.ExternalId,
                s.Title,
                s.Artist,
                s.Album,
                s.DurationSeconds,
                s.ArtworkUrl ?? string.Empty,
                CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, s.Provider, s.ExternalId)))
            .ToList();

    internal static List<YouTubeCatalogTrack> FilterTrustedArtistSeedTracks(
        IEnumerable<YouTubeCatalogTrack> seedTracks,
        string decodedName,
        string baseUrl) =>
        seedTracks
            .Where(track => CatalogPlaybackReference.HasPlayableYouTubeReference(track)
                && string.Equals(track.Artist, decodedName, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(track.Title))
            .Select(track =>
            {
                var cleanId = CatalogPlaybackReference.NormalizeExternalId(track.ExternalId);
                return track with
                {
                    Provider = CatalogPlaybackReference.YouTubeProviderName,
                    ExternalId = cleanId,
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, track.Provider, cleanId)
                };
            })
            .DistinctBy(track => track.ExternalId, StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .ToList();
}

public sealed record LyricLineDto(double? TimeSeconds, string Text);

public sealed record ArtistProfileSeedRequest(IReadOnlyList<YouTubeCatalogTrack>? Tracks);

public sealed record TrackLyricsResponse(bool Found, bool Synced, IReadOnlyList<LyricLineDto> Lines);
