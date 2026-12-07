using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Endpoints;

public static class CatalogEndpoints
{
    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/catalog");

        group.MapGet("/trending", async (
            YouTubeProvider youtube,
            HttpContext http,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await youtube.SearchAsync("official audio hits rock mpb", baseUrl, limit: 25, ct);
            return Results.Ok(tracks);
        });

        group.MapGet("/search", async (
            string? q,
            YouTubeProvider youtube,
            HttpContext http,
            CancellationToken ct) =>
        {
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await youtube.SearchAsync(q ?? string.Empty, baseUrl, limit: 25, ct);
            return Results.Ok(tracks);
        });

        group.MapGet("/stream/{id}", async (
            string id,
            YouTubeProvider youtube,
            CancellationToken ct) =>
        {
            var audioUrl = await youtube.GetAudioStreamUrlAsync(id, ct);
            return string.IsNullOrWhiteSpace(audioUrl)
                ? Results.NotFound("Stream de áudio não encontrado.")
                : Results.Redirect(audioUrl);
        });

        return app;
    }
}