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
            ClaimsPrincipal principal,
            RecommendationService recommender,
            TrackRadioDiscoveryPipeline trackRadioPipeline,
            MusicBrainzSeedArtistResolver seedArtistResolver,
            TrackRadioBatchSelector trackRadioBatchSelector,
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
                var found = await youtube.GetTrackByIdAsync(externalId, $"{http.Request.Scheme}://{http.Request.Host}", ct);
                if (found is null)
                    return Results.NotFound(new { message = "Faixa inicial não encontrada." });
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
            var seedArtistName = seed.Artist;
            logger.LogInformation(
                "TrackRadio seed resolved correlation_id={CorrelationId} provider={Provider} externalId={ExternalId} title={Title} artist={Artist} catalogMatch={CatalogMatch} artistMbidPresent={ArtistMbidPresent} identityReason={IdentityReason}",
                PerformanceCorrelation.CurrentId, provider, externalId, seed.Title, seed.Artist, source is not null,
                seedArtistMbid is not null, seedResolution.Reason);
            var candidates = await trackRadioPipeline.DiscoverAsync(
                seed,
                seedArtistName,
                seedArtistMbid,
                baseUrl,
                normalizedLimit,
                excluded,
                ct);
            var ranked = recommender.RankTrackRadioCandidates(seed, candidates.Candidates);
            var batch = trackRadioBatchSelector.Select(ranked, normalizedLimit, excluded);
            var tracks = batch.Candidates.Select(candidate => candidate.Track).ToArray();

            var sourceName = batch.Candidates.Count > 0 ? "listenbrainz-lb-radio" : "none";
            var reason = seedArtistMbid is null && candidates.Candidates.Count == 0
                ? seedResolution.Reason
                : candidates.Reason;
            logger.LogInformation(
                "TrackRadio endpoint completed correlation_id={CorrelationId} source={Source} reason={Reason} discovered={Discovered} ranked={Ranked} returned={Returned} hasMore={HasMore}",
                PerformanceCorrelation.CurrentId, sourceName, reason, candidates.Candidates.Count, ranked.Count, tracks.Length, batch.HasMore);
            return Results.Ok(new TrackRadioResponse(seed, tracks, tracks.Length, batch.HasMore, sourceName, reason));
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
    string Reason
);
