using System.Security.Claims;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Endpoints;

public static class LibraryEndpoints
{
    private const int MaxHistoryItemsPerUser = 30;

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

            var tracks = await db.TrackReferences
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

            return Results.Ok(tracks);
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

            db.TrackReferences.Add(new TrackReference
            {
                UserId = userId,
                Provider = dto.Provider,
                ExternalId = dto.ExternalId,
                Title = dto.Title,
                Artist = dto.Artist,
                Album = dto.Album,
                DurationSeconds = dto.DurationSeconds,
                ArtworkUrl = dto.ArtworkUrl
            });

            await db.SaveChangesAsync(ct);
            return Results.Ok(new { externalId = dto.ExternalId, isLiked = true });
        });

        group.MapGet("/history", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";

            var tracks = await db.PlaybackHistory
                .Where(h => h.UserId == userId)
                .OrderByDescending(h => h.PlayedAtUtc)
                .Take(MaxHistoryItemsPerUser)
                .Select(h => new YouTubeCatalogTrack(
                    h.Provider,
                    h.ExternalId,
                    h.Title,
                    h.Artist,
                    h.Album,
                    h.DurationSeconds,
                    h.ArtworkUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{h.ExternalId}"
                ))
                .ToListAsync(ct);

            return Results.Ok(tracks);
        });

        group.MapPost("/history", async (
            YouTubeCatalogTrack dto,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(dto.ExternalId) || dto.Provider == "local")
                return Results.NoContent();

            var existing = await db.PlaybackHistory.FirstOrDefaultAsync(
                h => h.UserId == userId && h.Provider == dto.Provider && h.ExternalId == dto.ExternalId,
                ct);

            if (existing is not null)
            {
                existing.Title = dto.Title;
                existing.Artist = dto.Artist;
                existing.Album = dto.Album;
                existing.DurationSeconds = dto.DurationSeconds;
                existing.ArtworkUrl = dto.ArtworkUrl;
                existing.PlayedAtUtc = DateTime.UtcNow;
            }
            else
            {
                db.PlaybackHistory.Add(new PlaybackHistoryItem
                {
                    UserId = userId,
                    Provider = dto.Provider,
                    ExternalId = dto.ExternalId,
                    Title = dto.Title,
                    Artist = dto.Artist,
                    Album = dto.Album,
                    DurationSeconds = dto.DurationSeconds,
                    ArtworkUrl = dto.ArtworkUrl,
                    PlayedAtUtc = DateTime.UtcNow
                });
            }

            await db.SaveChangesAsync(ct);

            var overflow = await db.PlaybackHistory
                .Where(h => h.UserId == userId)
                .OrderByDescending(h => h.PlayedAtUtc)
                .Skip(MaxHistoryItemsPerUser)
                .ToListAsync(ct);

            if (overflow.Count > 0)
            {
                db.PlaybackHistory.RemoveRange(overflow);
                await db.SaveChangesAsync(ct);
            }

            return Results.NoContent();
        });

        group.MapDelete("/history", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var items = await db.PlaybackHistory
                .Where(h => h.UserId == userId)
                .ToListAsync(ct);

            if (items.Count > 0)
            {
                db.PlaybackHistory.RemoveRange(items);
                await db.SaveChangesAsync(ct);
            }

            return Results.NoContent();
        });

        return app;
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(rawId, out userId);
    }
}