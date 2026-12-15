using Listen.Api.Services;

namespace Listen.Api.Endpoints;

public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users");

        group.MapGet("/search", async (
            string? q,
            int? offset,
            int? limit,
            UserDirectoryService users,
            CancellationToken ct) =>
        {
            var result = await users.SearchAsync(
                q,
                offset ?? 0,
                limit ?? UserDirectoryService.DefaultLimit,
                ct);

            return result is null
                ? Results.BadRequest(new { message = "Informe uma busca com pelo menos 2 caracteres e paginação válida." })
                : Results.Ok(result);
        });

        group.MapGet("/{username}", async (
            string username,
            UserDirectoryService users,
            CancellationToken ct) =>
        {
            var user = await users.GetByUsernameAsync(username, ct);
            return user is null ? Results.NotFound() : Results.Ok(user);
        });

        return app;
    }
}
