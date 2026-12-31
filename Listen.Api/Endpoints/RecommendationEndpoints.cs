using System.Security.Claims;
using System.Text.RegularExpressions;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Performance;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Listen.Api.Endpoints;

public static class RecommendationEndpoints
{
    public static IEndpointRouteBuilder MapRecommendationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/recommendations").RequireAuthorization();

        group.MapGet("/", async (
            ClaimsPrincipal principal,
            RecommendationService recommender,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var result = await recommender.BuildRecommendationsAsync(userId, baseUrl, ct);
            return Results.Ok(result);
        });

        group.MapPost("/exposures", async (
            RecordRecommendationExposuresRequest request,
            ClaimsPrincipal principal,
            ListenDbContext db,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            if (!RecommendationService.IsAllowedShelfId(request.ShelfId))
                return Results.BadRequest(new { message = "ShelfId inválido. Use 'daily-mix' ou 'discovery-weekly'." });

            if (request.BatchId is not null && (string.IsNullOrWhiteSpace(request.BatchId) || request.BatchId.Trim().Length > 64))
                return Results.BadRequest(new { message = "BatchId inválido. Informe até 64 caracteres." });

            if (request.Items is null || request.Items.Count == 0)
                return Results.NoContent();

            var timer = System.Diagnostics.Stopwatch.StartNew();
            var result = await RecommendationService.RecordExposuresAsync(
                db,
                userId,
                request.ShelfId,
                request.Items,
                batchId: request.BatchId,
                ct: ct);

            loggerFactory.CreateLogger("Listen.Api.Recommendations").LogInformation(
                "Recommendations.ExposuresRecorded shelf={Shelf} status={Status} created={Created} updated={Updated} discarded={Discarded} duration_ms={DurationMs:F1}",
                request.ShelfId.Trim().ToLowerInvariant(), result.Status, result.Created, result.Updated, result.Discarded, timer.Elapsed.TotalMilliseconds);

            return result.Status == RecommendationService.ExposureBatchStatus.Conflict
                ? Results.Conflict(new { message = "BatchId já utilizado com um payload diferente." })
                : Results.NoContent();
        });

        group.MapGet("/track", async (
            string provider,
            string externalId,
            int? limit,
            string? exclude,
            string? sessionId,
            ClaimsPrincipal principal,
            RecommendationService recommender,
            TrackRadioDiscoveryPipeline trackRadioPipeline,
            MusicBrainzSeedArtistResolver seedArtistResolver,
            TrackRadioBatchSelector trackRadioBatchSelector,
            ITrackRadioCatalogLookup catalogLookup,
            IOptions<ListenBrainzOptions> listenBrainzOptions,
            ILoggerFactory loggerFactory,
            ListenDbContext db,
            IYouTubeProvider youtube,
            HttpContext http,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("TrackRadio");
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            if (sessionId is not null && !Guid.TryParse(sessionId, out _))
                return Results.BadRequest(new { message = "sessionId deve ser um UUID válido." });
            var discoverySessionId = Guid.TryParse(sessionId, out var parsedSessionId)
                ? parsedSessionId.ToString("D")
                : Guid.NewGuid().ToString("D");

            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(externalId))
                return Results.BadRequest(new { message = "provider e externalId são obrigatórios." });

            var normalizedLimit = Math.Clamp(limit ?? 20, 1, 50);
            logger.LogInformation(
                "TrackRadio endpoint started correlation_id={CorrelationId} provider={Provider} externalId={ExternalId} requestedLimit={RequestedLimit} enabled={Enabled} maxResolvedCandidates={MaxResolvedCandidates} maxSimilarArtists={MaxSimilarArtists}",
                PerformanceCorrelation.CurrentId, provider, externalId, normalizedLimit,
                listenBrainzOptions.Value.TrackRadioEnabled,
                listenBrainzOptions.Value.MaxTrackRadioCandidatesToResolve,
                listenBrainzOptions.Value.MaxSimilarArtists);

            // Resolve seed track metadata from catalog (apenas fontes reproduzíveis elegíveis)
            var baseUrlForSeed = $"{http.Request.Scheme}://{http.Request.Host}";
            var rejectedSeed = ValidateSeedReference(provider, externalId, out var normalizedProvider, out var normalizedExternalId);
            if (rejectedSeed is not null)
                return rejectedSeed;

            var source = await FindEligibleCatalogSeedSourceAsync(db, normalizedProvider, normalizedExternalId, ct);

            YouTubeCatalogTrack seed;
            if (source is not null)
            {
                var cleanSourceId = CatalogPlaybackReference.NormalizeExternalId(source.ProviderTrackId);
                seed = new YouTubeCatalogTrack(
                    CatalogPlaybackReference.YouTubeProviderName,
                    cleanSourceId,
                    source.Track.Title,
                    source.Track.Artist.Name,
                    source.Track.Album?.Title ?? string.Empty,
                    source.Track.DurationSeconds,
                    source.Track.CoverUrl ?? string.Empty,
                    CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrlForSeed, source.Provider, cleanSourceId));
            }
            else
            {
                // A YouTube provider ID is an identifier, not a text query. Resolve its metadata
                // directly so MusicBrainz receives the actual track identity for every UI source.
                YouTubeCatalogTrack? found = null;
                try
                {
                    found = await youtube.GetTrackByIdAsync(normalizedExternalId, baseUrlForSeed, ct);
                }
                catch (YouTubeTemporarilyUnavailableException ex)
                {
                    logger.LogWarning(ex, "TrackRadio seed metadata temporarily unavailable correlation_id={CorrelationId}", PerformanceCorrelation.CurrentId);
                    found = await catalogLookup.FindSeedMetadataAsync(normalizedProvider, normalizedExternalId, baseUrlForSeed, ct);
                    if (found is null)
                    {
                        if (ex.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
                            http.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "A descoberta está temporariamente indisponível.",
                            detail: "O YouTube limitou temporariamente a consulta dos metadados da faixa inicial.");
                    }
                }
                catch (YouTubeMetadataResolutionException ex)
                {
                    logger.LogWarning(ex, "TrackRadio seed metadata resolution failed correlation_id={CorrelationId}", PerformanceCorrelation.CurrentId);
                    found = await catalogLookup.FindSeedMetadataAsync(normalizedProvider, normalizedExternalId, baseUrlForSeed, ct);
                    if (found is null)
                    {
                        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Não foi possível consultar os metadados da faixa inicial.");
                    }
                }
                catch (YouTubeVideoUnavailableException ex)
                {
                    logger.LogInformation(ex, "TrackRadio seed video is missing or unavailable correlation_id={CorrelationId}", PerformanceCorrelation.CurrentId);
                    return Results.NotFound(new { message = "A faixa inicial não foi encontrada ou está indisponível no YouTube." });
                }
                if (found is null || !CatalogPlaybackReference.HasPlayableYouTubeReference(found))
                    return Results.NotFound(new { message = "Identificador de faixa inválido ou vídeo não encontrado." });
                var cleanFoundId = CatalogPlaybackReference.NormalizeExternalId(found.ExternalId);
                seed = found with
                {
                    Provider = CatalogPlaybackReference.YouTubeProviderName,
                    ExternalId = cleanFoundId,
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrlForSeed, found.Provider, cleanFoundId)
                };
            }

            var excluded = (exclude ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var seedArtistMbid = source?.Track.Artist.MusicBrainzArtistMbid;
            var seedResolution = listenBrainzOptions.Value.TrackRadioEnabled
                ? await seedArtistResolver.ResolveAsync(seed, seedArtistMbid, ct)
                : new MusicBrainzSeedResolution(seed, null, "feature-disabled");
            seed = seedResolution.Seed;
            seedArtistMbid = seedResolution.ArtistMbid;
            var seedTags = listenBrainzOptions.Value.TrackRadioEnabled
                ? await seedArtistResolver.ResolveSeedTagsAsync(seedResolution, ct)
                : Array.Empty<string>();
            var musicBrainzUnavailable = seedResolution.Reason == "musicbrainz-unavailable";
            var seedArtistName = seed.Artist;
            logger.LogInformation(
                "TrackRadio seed resolved correlation_id={CorrelationId} provider={Provider} externalId={ExternalId} title={Title} artist={Artist} catalogMatch={CatalogMatch} artistMbidPresent={ArtistMbidPresent} seedTagsCount={SeedTagsCount} identityReason={IdentityReason}",
                PerformanceCorrelation.CurrentId, provider, externalId, seed.Title, seed.Artist, source is not null,
                seedArtistMbid is not null, seedTags.Count, seedResolution.Reason);
            var candidates = await trackRadioPipeline.DiscoverAsync(
                userId,
                discoverySessionId,
                seed,
                seedArtistName,
                seedArtistMbid,
                baseUrl,
                normalizedLimit,
                excluded,
                seedTags,
                ct);
            var effectiveTemporarilyUnavailable = candidates.TemporarilyUnavailable || musicBrainzUnavailable;
            if (effectiveTemporarilyUnavailable && candidates.Candidates.Count == 0)
            {
                if (candidates.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
                    http.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "A descoberta está temporariamente indisponível.",
                    detail: musicBrainzUnavailable
                        ? "Não foi possível verificar temporariamente a identidade musical da faixa inicial."
                        : candidates.Reason == "youtube-rate-limited"
                            ? "O YouTube limitou temporariamente a resolução de recomendações."
                            : "Uma dependência externa da descoberta está temporariamente indisponível.");
            }
            if (effectiveTemporarilyUnavailable && candidates.RetryAfter is { } partialRetryAfter && partialRetryAfter > TimeSpan.Zero)
                http.Response.Headers.RetryAfter = Math.Ceiling(partialRetryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var (userSignals, playlistTrackKeys) = await LoadTrackRadioAffinityPoolsAsync(db, userId, ct);
            var ranked = recommender.RankTrackRadioCandidates(seed, candidates.Candidates, userSignals, playlistTrackKeys);
            var batch = trackRadioBatchSelector.Select(ranked, normalizedLimit, excluded);
            var tracks = batch.Candidates.Select(candidate => candidate.Track).ToArray();

            var sourceName = batch.Candidates.Count > 0 ? candidates.Reason : "none";
            var reason = seedArtistMbid is null && candidates.Candidates.Count == 0
                ? seedResolution.Reason
                : candidates.Reason;
            logger.LogInformation(
                "TrackRadio endpoint completed correlation_id={CorrelationId} source={Source} reason={Reason} discovered={Discovered} ranked={Ranked} returned={Returned} hasMore={HasMore}",
                PerformanceCorrelation.CurrentId, sourceName, reason, candidates.Candidates.Count, ranked.Count, tracks.Length, batch.HasMore);
            return Results.Ok(new TrackRadioResponse(seed, tracks, tracks.Length, batch.HasMore, sourceName, reason,
                discoverySessionId, candidates.HasMoreToProcess, effectiveTemporarilyUnavailable));
        });

        group.MapPost("/events", async (
            RecordListeningEventRequest request,
            ClaimsPrincipal principal,
            RecommendationService recommender,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            await recommender.RecordEventAsync(userId, request, ct);
            return Results.NoContent();
        });

        return app;
    }

    internal const int TrackRadioSignalPoolLimit = 250;
    internal const int TrackRadioPlaylistPoolLimit = 200;

    internal static async Task<(IReadOnlyList<UserTrackSignal> UserSignals, IReadOnlySet<string> PlaylistTrackKeys)>
        LoadTrackRadioAffinityPoolsAsync(
            ListenDbContext db,
            Guid userId,
            CancellationToken ct = default)
    {
        var userSignals = await LoadTrackRadioUserSignalsAsync(db, userId, ct);
        var playlistTrackKeys = await LoadTrackRadioPlaylistKeysAsync(db, userId, ct);
        return (userSignals, playlistTrackKeys);
    }

    internal static async Task<IReadOnlyList<UserTrackSignal>> LoadTrackRadioUserSignalsAsync(
        ListenDbContext db,
        Guid userId,
        CancellationToken ct = default)
    {
        var primarySignals = await BuildTrackRadioSignalPoolQuery(db, userId, playableYouTubeOnly: false)
            .ToListAsync(ct);
        if (primarySignals.Count < TrackRadioSignalPoolLimit)
            return primarySignals;

        var playableSignals = await BuildTrackRadioSignalPoolQuery(db, userId, playableYouTubeOnly: true)
            .ToListAsync(ct);
        return primarySignals
            .Concat(playableSignals)
            .DistinctBy(s => s.Id)
            .ToList();
    }

    internal static IQueryable<UserTrackSignal> BuildTrackRadioSignalPoolQuery(
        ListenDbContext db,
        Guid userId,
        bool playableYouTubeOnly)
    {
        IQueryable<UserTrackSignal> query = db.UserTrackSignals
            .AsNoTracking()
            .Where(s => s.UserId == userId);

        if (playableYouTubeOnly)
        {
            query = query.Where(s =>
                s.Provider.Trim().ToLower() == CatalogPlaybackReference.YouTubeProviderName
                && Regex.IsMatch(s.ExternalId.Trim(), CatalogPlaybackReference.YouTubeVideoIdPattern));
        }

        return query
            .OrderByDescending(s => s.LastInteractedAtUtc)
            .ThenByDescending(s => s.Id)
            .Take(TrackRadioSignalPoolLimit);
    }

    internal static async Task<IReadOnlySet<string>> LoadTrackRadioPlaylistKeysAsync(
        ListenDbContext db,
        Guid userId,
        CancellationToken ct = default)
    {
        var primaryTracks = await BuildTrackRadioPlaylistPoolQuery(db, userId, playableYouTubeOnly: false)
            .Select(t => new { t.Id, t.Artist, t.Title })
            .ToListAsync(ct);
        if (primaryTracks.Count >= TrackRadioPlaylistPoolLimit)
        {
            var playableTracks = await BuildTrackRadioPlaylistPoolQuery(db, userId, playableYouTubeOnly: true)
                .Select(t => new { t.Id, t.Artist, t.Title })
                .ToListAsync(ct);
            primaryTracks = primaryTracks
                .Concat(playableTracks)
                .DistinctBy(t => t.Id)
                .ToList();
        }

        return primaryTracks
            .Select(t => YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title))
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static IQueryable<PlaylistTrack> BuildTrackRadioPlaylistPoolQuery(
        ListenDbContext db,
        Guid userId,
        bool playableYouTubeOnly)
    {
        IQueryable<PlaylistTrack> query = db.Playlists
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .SelectMany(p => p.Tracks);

        if (playableYouTubeOnly)
        {
            query = query.Where(t =>
                t.Provider.Trim().ToLower() == CatalogPlaybackReference.YouTubeProviderName
                && Regex.IsMatch(t.ExternalId.Trim(), CatalogPlaybackReference.YouTubeVideoIdPattern));
        }

        // Most recently added tracks are prioritized; Id descending breaks ties deterministically.
        return query
            .OrderByDescending(t => t.AddedAtUtc)
            .ThenByDescending(t => t.Id)
            .Take(TrackRadioPlaylistPoolLimit);
    }

    internal static IResult? ValidateSeedReference(
        string? provider,
        string? externalId,
        out string normalizedProvider,
        out string normalizedExternalId)
    {
        normalizedProvider = CatalogPlaybackReference.NormalizeProvider(provider);
        normalizedExternalId = CatalogPlaybackReference.NormalizeExternalId(externalId);

        if (!string.Equals(normalizedProvider, CatalogPlaybackReference.YouTubeProviderName, StringComparison.Ordinal))
            return Results.NotFound(new { message = "A faixa inicial não está vinculada ao catálogo reproduzível." });

        if (!CatalogPlaybackReference.HasPlayableYouTubeReference(normalizedProvider, normalizedExternalId))
            return Results.NotFound(new { message = "Identificador de faixa inválido ou vídeo não encontrado." });

        return null;
    }

    internal static async Task<CatalogTrackSource?> FindEligibleCatalogSeedSourceAsync(
        ListenDbContext db,
        string? provider,
        string? externalId,
        CancellationToken ct = default)
    {
        if (!CatalogPlaybackReference.HasPlayableYouTubeReference(provider, externalId))
            return null;

        var cleanProvider = CatalogPlaybackReference.NormalizeProvider(provider);
        var cleanExternalId = CatalogPlaybackReference.NormalizeExternalId(externalId);

        var source = await db.CatalogTrackSources
            .AsNoTracking()
            .Include(s => s.Track).ThenInclude(t => t.Artist)
            .Include(s => s.Track).ThenInclude(t => t.Album)
            .FirstOrDefaultAsync(
                s => s.TrustLevel != OfficialTrustLevel.Rejected
                     && s.Provider.Trim().ToLower() == cleanProvider
                     && s.ProviderTrackId.Trim() == cleanExternalId,
                ct);

        return source is not null && CatalogPlaybackReference.HasPlayableYouTubeReference(source.Provider, source.ProviderTrackId)
            ? source
            : null;
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirstValue("sub");
        return Guid.TryParse(rawId, out userId);
    }
}

public sealed record RecommendationExposureItemRequest(
    string Provider,
    string ExternalId,
    string? EventType = "shown"
);

public sealed record RecordRecommendationExposuresRequest(
    string ShelfId,
    IReadOnlyList<RecommendationExposureItemRequest> Items,
    string? BatchId = null
);

public sealed record TrackRadioResponse(
    YouTubeCatalogTrack Seed,
    IReadOnlyList<YouTubeCatalogTrack> Recommendations,
    int Count,
    bool HasMore,
    string Source,
    string Reason,
    string SessionId,
    bool HasCandidatesToProcess = false,
    bool TemporarilyUnavailable = false
);
