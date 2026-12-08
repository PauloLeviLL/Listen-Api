using System.Security.Claims;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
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
            TrackRankingService ranker,
            CatalogRepositoryService catalogRepo,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var rawTracks = await youtube.SearchAsync("top hits brasil oficial topic", baseUrl, limit: 24, officialOnly: true, ct);
            var ranked = ranker.RankAndFilter(rawTracks, query: string.Empty, includeHighConfidence: true);

            try
            {
                await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CatalogTrendingPersistError] {ex.Message}");
            }

            var tracks = ranked.Count > 0
                ? ranked.Take(20).Select(r => r.Track).ToList()
                : rawTracks.Take(20).ToList();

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

                var rawTracks = await youtube.SearchAsync(q, baseUrl, limit: 24, officialOnly: true, ct);
                var ranked = ranker.RankAndFilter(rawTracks, q, includeHighConfidence: true);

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
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CatalogSearchError] {ex.Message}");
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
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
                var overview = await youtube.SearchOverviewAsync(q ?? string.Empty, baseUrl, ct);

                if (!string.IsNullOrWhiteSpace(q) && overview.Tracks.Count > 0)
                {
                    var ranked = ranker.RankAndFilter(overview.Tracks, q, includeHighConfidence: true);

                    try
                    {
                        await catalogRepo.PersistRankedCandidatesAsync(ranked, ct);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[CatalogOverviewPersistError] {ex.Message}");
                    }

                    var filteredTracks = ranked.Select(r => r.Track).ToList();
                    return Results.Ok(overview with { Tracks = filteredTracks });
                }

                return Results.Ok(overview);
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