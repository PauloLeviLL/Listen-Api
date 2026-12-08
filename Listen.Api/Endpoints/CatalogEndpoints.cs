using System.Security.Claims;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Endpoints;

public static class CatalogEndpoints
{
    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/catalog");

        group.MapGet("/trending", async (
            HttpContext http,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await youtube.SearchAsync("top hits brasil oficial topic", baseUrl, limit: 20, officialOnly: true, ct);
            return Results.Ok(tracks);
        });

        group.MapGet("/search", async (
            string q,
            HttpContext http,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.Ok(Array.Empty<YouTubeCatalogTrack>());

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await youtube.SearchAsync(q, baseUrl, limit: 24, officialOnly: true, ct);
            return Results.Ok(tracks);
        });

        group.MapGet("/search/overview", async (
            string q,
            HttpContext http,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var overview = await youtube.SearchOverviewAsync(q ?? string.Empty, baseUrl, ct);
            return Results.Ok(overview);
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

        group.MapGet("/stream/{videoId}", async (
            string videoId,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var streamUrl = await youtube.GetAudioStreamUrlAsync(videoId, ct);
            return string.IsNullOrWhiteSpace(streamUrl)
                ? Results.NotFound(new { message = "Stream não encontrado." })
                : Results.Redirect(streamUrl);
        });

        return app;
    }
}