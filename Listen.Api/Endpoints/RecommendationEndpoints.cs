using System.Security.Claims;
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

            // Resolve seed track metadata from catalog
            var source = await db.CatalogTrackSources
                .AsNoTracking()
                .Include(s => s.Track).ThenInclude(t => t.Artist)
                .Include(s => s.Track).ThenInclude(t => t.Album)
                .FirstOrDefaultAsync(s => s.Provider == provider && s.ProviderTrackId == externalId, ct);

            YouTubeCatalogTrack seed;
            if (source is not null)
            {
                seed = new YouTubeCatalogTrack(
                    source.Provider,
                    source.ProviderTrackId,
                    source.Track.Title,
                    source.Track.Artist.Name,
                    source.Track.Album?.Title ?? string.Empty,
                    source.Track.DurationSeconds,
                    source.Track.CoverUrl ?? string.Empty,
                    $"{http.Request.Scheme}://{http.Request.Host}/api/catalog/stream/{source.ProviderTrackId}");
            }
            else
            {
                // A YouTube provider ID is an identifier, not a text query. Resolve its metadata
                // directly so MusicBrainz receives the actual track identity for every UI source.
                if (!string.Equals(provider, "youtube", StringComparison.OrdinalIgnoreCase))
                    return Results.NotFound(new { message = "A faixa inicial não está vinculada ao catálogo reproduzível." });
                YouTubeCatalogTrack? found = null;
                var baseUrlForSeed = $"{http.Request.Scheme}://{http.Request.Host}";
                try
                {
                    found = await youtube.GetTrackByIdAsync(externalId, baseUrlForSeed, ct);
                }
                catch (YouTubeTemporarilyUnavailableException ex)
                {
                    logger.LogWarning(ex, "TrackRadio seed metadata temporarily unavailable correlation_id={CorrelationId}", PerformanceCorrelation.CurrentId);
                    found = await catalogLookup.FindSeedMetadataAsync(provider, externalId, baseUrlForSeed, ct);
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
                    found = await catalogLookup.FindSeedMetadataAsync(provider, externalId, baseUrlForSeed, ct);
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
                if (found is null)
                    return Results.NotFound(new { message = "Identificador de faixa inválido ou vídeo não encontrado." });
                seed = found;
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
            var musicBrainzUnavailable = seedResolution.Reason == "musicbrainz-unavailable";
            var seedArtistName = seed.Artist;
            logger.LogInformation(
                "TrackRadio seed resolved correlation_id={CorrelationId} provider={Provider} externalId={ExternalId} title={Title} artist={Artist} catalogMatch={CatalogMatch} artistMbidPresent={ArtistMbidPresent} identityReason={IdentityReason}",
                PerformanceCorrelation.CurrentId, provider, externalId, seed.Title, seed.Artist, source is not null,
                seedArtistMbid is not null, seedResolution.Reason);
            var candidates = await trackRadioPipeline.DiscoverAsync(
                userId,
                discoverySessionId,
                seed,
                seedArtistName,
                seedArtistMbid,
                baseUrl,
                normalizedLimit,
                excluded,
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
            var userSignals = await db.UserTrackSignals
                .AsNoTracking()
                .Where(s => s.UserId == userId)
                .OrderByDescending(s => s.LastInteractedAtUtc)
                .Take(250)
                .ToListAsync(ct);
            var playlistTrackKeys = (await db.Playlists
                .AsNoTracking()
                .Where(p => p.UserId == userId)
                .SelectMany(p => p.Tracks)
                .Select(t => new { t.Artist, t.Title })
                .Take(200)
                .ToListAsync(ct))
                .Select(t => YouTubeProvider.BuildCanonicalTrackKey(t.Artist, t.Title))
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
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

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirstValue("sub");
        return Guid.TryParse(rawId, out userId);
    }
}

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
