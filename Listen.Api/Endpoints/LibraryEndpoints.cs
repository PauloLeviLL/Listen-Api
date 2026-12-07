using System.Security.Claims;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Endpoints;

public static class LibraryEndpoints
{
    public static IEndpointRouteBuilder MapLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/library").RequireAuthorization();

        group.MapGet("/likes", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var likes = await db.TrackReferences
                .Where(t => t.UserId == userId)
                .OrderByDescending(t => t.Id)
                .Select(t => new YouTubeCatalogTrack(
                    t.Provider,
                    t.ExternalId,
                    t.Title,
                    t.Artist,
                    t.Album,
                    t.DurationSeconds,
                    t.ArtworkUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{t.ExternalId}"
                ))
                .ToListAsync(ct);

            return Results.Ok(likes);
        });

        group.MapPost("/likes", async (
            YouTubeCatalogTrack dto,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var existing = await db.TrackReferences.FirstOrDefaultAsync(
                t => t.UserId == userId && t.Provider == dto.Provider && t.ExternalId == dto.ExternalId,
                ct);

            if (existing is not null)
            {
                db.TrackReferences.Remove(existing);
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { externalId = dto.ExternalId, isLiked = false });
            }

            var entity = new TrackReference
            {
                UserId = userId,
                Provider = dto.Provider,
                ExternalId = dto.ExternalId,
                Title = dto.Title,
                Artist = dto.Artist,
                Album = dto.Album,
                DurationSeconds = dto.DurationSeconds,
                ArtworkUrl = dto.ArtworkUrl
            };

            db.TrackReferences.Add(entity);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { externalId = dto.ExternalId, isLiked = true });
        });

        return app;
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(rawId, out userId);
    }
}