using System.Security.Claims;
using Listen.Api.Contracts;
using Listen.Api.Services;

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