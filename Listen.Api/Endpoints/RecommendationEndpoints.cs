using System.Security.Claims;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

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
            ListenDbContext db,
            IYouTubeProvider youtube,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(externalId))
                return Results.BadRequest(new { message = "provider e externalId são obrigatórios." });

            var normalizedLimit = Math.Clamp(limit ?? 20, 1, 50);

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
                // Fallback: try youtube search by externalId
                var found = (await youtube.SearchAsync(externalId, $"{http.Request.Scheme}://{http.Request.Host}", limit: 1, officialOnly: false, ct)).FirstOrDefault();
                if (found is null)
                    return Results.NotFound(new { message = "Faixa inicial não encontrada." });
                seed = found;
            }

            var excluded = (exclude ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var candidates = await recommender.DiscoverTrackRadioCandidatesAsync(seed, $"{http.Request.Scheme}://{http.Request.Host}", normalizedLimit * 3, ct);
            var ranked = recommender.RankTrackRadioCandidates(seed, candidates);

            // filter excluded
            ranked = ranked.Where(t => !excluded.Contains($"{t.Provider}::{t.ExternalId}")).ToList();

            // filter playable via resolver delegate (metadata-based: licensed stream or youtube embed id)
            var playable = await recommender.FilterPlayableTrackRadioCandidatesAsync(
                ranked,
                (t, ctk) => Task.FromResult(!string.IsNullOrWhiteSpace(t.ExternalId) && t.ExternalId.Length == 11),
                4,
                ct);

            var result = playable.Take(normalizedLimit).ToList();

            return Results.Ok(new TrackRadioResponse(seed, result, result.Count, result.Count >= normalizedLimit));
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
    bool HasMore
);