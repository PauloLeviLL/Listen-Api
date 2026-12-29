using System.Security.Claims;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Endpoints;

public static class PlaylistEndpoints
{
    public static IEndpointRouteBuilder MapPlaylistEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/playlists").RequireAuthorization();

        group.MapGet("/", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var playlists = await db.Playlists
                .Where(p => p.UserId == userId)
                .OrderByDescending(p => p.UpdatedAtUtc)
                .Select(p => new PlaylistSummaryResponse(
                    p.Id,
                    p.Name,
                    p.Description,
                    p.Tracks.Count,
                    p.Tracks
                        .OrderBy(t => t.Position)
                        .Select(t => t.ArtworkUrl)
                        .FirstOrDefault(),
                    p.UpdatedAtUtc
                ))
                .ToListAsync(ct);

            return Results.Ok(playlists);
        });

        group.MapPost("/", async (
            CreatePlaylistRequest request,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var name = request.Name.Trim();
            if (string.IsNullOrWhiteSpace(name))
                return Results.BadRequest(new { message = "Informe um nome para a playlist." });

            var playlist = new Playlist
            {
                UserId = userId,
                Name = name,
                Description = string.IsNullOrWhiteSpace(request.Description)
                    ? null
                    : request.Description.Trim(),
                IsPublic = request.IsPublic
            };

            db.Playlists.Add(playlist);
            await db.SaveChangesAsync(ct);

            var summary = new PlaylistSummaryResponse(
                playlist.Id,
                playlist.Name,
                playlist.Description,
                0,
                null,
                playlist.UpdatedAtUtc
            );

            return Results.Created($"/api/playlists/{playlist.Id}", summary);
        });

        group.MapGet("/{id:guid}", async (
            Guid id,
            ClaimsPrincipal principal,
            ListenDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var playlist = await db.Playlists
                .AsNoTracking()
                .Include(p => p.Tracks)
                .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);

            if (playlist is null)
                return Results.NotFound();

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            return Results.Ok(MapPlaylistDetail(playlist, baseUrl));
        });

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdatePlaylistRequest request,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var name = request.Name.Trim();
            if (string.IsNullOrWhiteSpace(name))
                return Results.BadRequest(new { message = "Informe um nome para a playlist." });

            var playlist = await db.Playlists
                .Include(p => p.Tracks)
                .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);

            if (playlist is null)
                return Results.NotFound();

            playlist.Name = name;
            playlist.Description = string.IsNullOrWhiteSpace(request.Description)
                ? null
                : request.Description.Trim();
            if (request.IsPublic is bool isPublic)
                playlist.IsPublic = isPublic;
            playlist.UpdatedAtUtc = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);

            var cover = playlist.Tracks
                .OrderBy(t => t.Position)
                .Select(t => t.ArtworkUrl)
                .FirstOrDefault();

            return Results.Ok(new PlaylistSummaryResponse(
                playlist.Id,
                playlist.Name,
                playlist.Description,
                playlist.Tracks.Count,
                cover,
                playlist.UpdatedAtUtc
            ));
        });

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var playlist = await db.Playlists
                .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);

            if (playlist is null)
                return Results.NotFound();

            db.Playlists.Remove(playlist);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/{id:guid}/tracks", async (
            Guid id,
            YouTubeCatalogTrack dto,
            ClaimsPrincipal principal,
            ListenDbContext db,
            RecommendationService recommender,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var playlist = await db.Playlists
                .Include(p => p.Tracks)
                .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);

            if (playlist is null)
                return Results.NotFound();

            var alreadyExists = playlist.Tracks.Any(
                t => t.Provider == dto.Provider && t.ExternalId == dto.ExternalId);

            if (alreadyExists)
                return Results.Conflict(new { message = "Esta faixa já está na playlist." });

            var nextPosition = playlist.Tracks.Count == 0
                ? 0
                : playlist.Tracks.Max(t => t.Position) + 1;

            db.PlaylistTracks.Add(new PlaylistTrack
            {
                PlaylistId = playlist.Id,
                Position = nextPosition,
                Provider = dto.Provider,
                ExternalId = dto.ExternalId,
                Title = dto.Title,
                Artist = dto.Artist,
                Album = dto.Album,
                DurationSeconds = dto.DurationSeconds,
                ArtworkUrl = dto.ArtworkUrl
            });

            playlist.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await recommender.SyncPlaylistAddSignalAsync(userId, dto, ct);

            return Results.Ok(new { playlistId = playlist.Id, externalId = dto.ExternalId });
        });

        group.MapPut("/{id:guid}/tracks/reorder", async (
            Guid id,
            ReorderPlaylistTracksRequest request,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var playlist = await db.Playlists
                .Include(p => p.Tracks)
                .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);

            if (playlist is null)
                return Results.NotFound();

            var positionMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < request.Tracks.Count; i++)
            {
                var key = $"{request.Tracks[i].Provider}:{request.Tracks[i].ExternalId}";
                positionMap.TryAdd(key, i);
            }

            var ordered = playlist.Tracks
                .OrderBy(t => positionMap.TryGetValue($"{t.Provider}:{t.ExternalId}", out var pos) ? pos : int.MaxValue)
                .ThenBy(t => t.Position)
                .ToList();

            for (var i = 0; i < ordered.Count; i++)
                ordered[i].Position = i;

            playlist.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapDelete("/{id:guid}/tracks/{provider}/{externalId}", async (
            Guid id,
            string provider,
            string externalId,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var playlist = await db.Playlists
                .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);

            if (playlist is null)
                return Results.NotFound();

            var item = await db.PlaylistTracks.FirstOrDefaultAsync(
                t => t.PlaylistId == id && t.Provider == provider && t.ExternalId == externalId,
                ct);

            if (item is null)
                return Results.NotFound();

            db.PlaylistTracks.Remove(item);
            playlist.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            return Results.NoContent();
        });

        return app;
    }

    internal static PlaylistDetailResponse MapPlaylistDetail(Playlist playlist, string baseUrl)
    {
        var tracks = playlist.Tracks
            .OrderBy(t => t.Position)
            .Select(t => new YouTubeCatalogTrack(
                t.Provider,
                t.ExternalId,
                t.Title,
                t.Artist,
                t.Album,
                t.DurationSeconds,
                t.ArtworkUrl ?? string.Empty,
                CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, t.Provider, t.ExternalId)
            ))
            .ToList();

        return new PlaylistDetailResponse(
            playlist.Id,
            playlist.Name,
            playlist.Description,
            playlist.UpdatedAtUtc,
            tracks
        );
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(rawId, out userId);
    }
}
