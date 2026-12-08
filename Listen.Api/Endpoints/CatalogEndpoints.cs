using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Endpoints;

public static class CatalogEndpoints
{
    public static void MapCatalogEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/catalog");

        group.MapGet("/trending", async (
            HttpContext http,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await youtube.SearchAsync(
                query: "top music official audio",
                baseUrl: baseUrl,
                limit: 20,
                officialOnly: true,
                ct: ct);

            return Results.Ok(tracks);
        });

        group.MapGet("/search", async (
            string? q,
            HttpContext http,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.Ok(Array.Empty<YouTubeCatalogTrack>());

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await youtube.SearchAsync(
                query: q,
                baseUrl: baseUrl,
                limit: 25,
                officialOnly: true,
                ct: ct);

            return Results.Ok(tracks);
        });

        group.MapGet("/stream/{videoId}", async (
            string videoId,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var streamUrl = await youtube.GetAudioStreamUrlAsync(videoId, ct);
            if (string.IsNullOrWhiteSpace(streamUrl))
                return Results.NotFound(new { message = "Stream de áudio indisponível." });

            return Results.Redirect(streamUrl);
        });
    }
}