using System.Security.Claims;
using Listen.Api.Contracts;
using Listen.Api.Services;

namespace Listen.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapPost("/register", async (
            RegisterRequest request,
            AuthService authService,
            CancellationToken ct) =>
        {
            var (response, error) = await authService.RegisterAsync(request, ct);
            return error is not null
                ? Results.BadRequest(new { message = error })
                : Results.Ok(response);
        });

        group.MapPost("/login", async (
            LoginRequest request,
            AuthService authService,
            CancellationToken ct) =>
        {
            var (response, error) = await authService.LoginAsync(request, ct);
            return error is not null
                ? Results.Unauthorized()
                : Results.Ok(response);
        });

        group.MapPost("/google", async (
            GoogleLoginRequest request,
            AuthService authService,
            CancellationToken ct) =>
        {
            var (response, error) = await authService.LoginWithGoogleAsync(request, ct);
            return error is not null
                ? Results.BadRequest(new { message = error })
                : Results.Ok(response);
        });

        group.MapGet("/me", async (
            ClaimsPrincipal principal,
            AuthService authService,
            CancellationToken ct) =>
        {
            var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(rawId, out var userId))
                return Results.Unauthorized();

            var profile = await authService.GetProfileAsync(userId, ct);
            return profile is null ? Results.NotFound() : Results.Ok(profile);
        }).RequireAuthorization();

        return app;
    }
}