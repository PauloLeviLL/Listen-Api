using System.Security.Claims;
using Listen.Api.Contracts;
using Listen.Api.Services;

namespace Listen.Api.Endpoints;

public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users");

        app.MapGet("/api/social/tracks/{provider}/{externalId}/followed-likers", async (
            string provider,
            string externalId,
            ClaimsPrincipal principal,
            UserFollowService follows,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var followerUserId))
                return Results.Unauthorized();

            var result = await follows.GetFollowedTrackLikersAsync(
                followerUserId,
                provider,
                externalId,
                ct);
            return Results.Ok(result);
        }).RequireAuthorization();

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

        group.MapGet("/me", async (
            ClaimsPrincipal principal,
            UserDirectoryService users,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var user = await users.GetByIdAsync(userId, ct);
            return user is null ? Results.NotFound() : Results.Ok(user);
        }).RequireAuthorization();

        group.MapGet("/{username}", async (
            string username,
            UserDirectoryService users,
            CancellationToken ct) =>
        {
            var user = await users.GetByUsernameAsync(username, ct);
            return user is null ? Results.NotFound() : Results.Ok(user);
        });

        group.MapGet("/{username}/top-tracks", async (
            string username, int? offset, int? limit,
            PublicProfileContentService profiles, CancellationToken ct) =>
        {
            if (!TryGetPage(offset, limit, out var pageOffset, out var pageLimit))
                return Results.BadRequest(new { message = "A paginação informada é inválida." });
            var page = await profiles.GetTopTracksAsync(username, pageOffset, pageLimit, ct);
            return page is null ? Results.NotFound() : Results.Ok(page);
        });

        group.MapGet("/{username}/likes", async (
            string username, int? offset, int? limit,
            PublicProfileContentService profiles, CancellationToken ct) =>
        {
            if (!TryGetPage(offset, limit, out var pageOffset, out var pageLimit))
                return Results.BadRequest(new { message = "A paginação informada é inválida." });
            var page = await profiles.GetLikedTracksAsync(username, pageOffset, pageLimit, ct);
            return page is null ? Results.NotFound() : Results.Ok(page);
        });

        group.MapGet("/{username}/playlists", async (
            string username, int? offset, int? limit,
            PublicProfileContentService profiles, CancellationToken ct) =>
        {
            if (!TryGetPage(offset, limit, out var pageOffset, out var pageLimit))
                return Results.BadRequest(new { message = "A paginação informada é inválida." });
            var page = await profiles.GetPlaylistsAsync(username, pageOffset, pageLimit, ct);
            return page is null ? Results.NotFound() : Results.Ok(page);
        });

        group.MapGet("/{username}/followers", async (
            string username,
            int? offset,
            int? limit,
            UserFollowService follows,
            CancellationToken ct) =>
        {
            var pageOffset = offset ?? 0;
            var pageLimit = limit ?? UserFollowService.DefaultLimit;
            if (pageOffset < 0 || pageLimit < 1)
                return Results.BadRequest(new { message = "A paginação informada é inválida." });

            var result = await follows.GetFollowersAsync(
                username,
                pageOffset,
                Math.Min(pageLimit, UserFollowService.MaximumLimit),
                ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        group.MapGet("/{username}/following", async (
            string username,
            int? offset,
            int? limit,
            UserFollowService follows,
            CancellationToken ct) =>
        {
            var pageOffset = offset ?? 0;
            var pageLimit = limit ?? UserFollowService.DefaultLimit;
            if (pageOffset < 0 || pageLimit < 1)
                return Results.BadRequest(new { message = "A paginação informada é inválida." });

            var result = await follows.GetFollowingAsync(
                username,
                pageOffset,
                Math.Min(pageLimit, UserFollowService.MaximumLimit),
                ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        group.MapGet("/{username}/follow", async (
            string username,
            ClaimsPrincipal principal,
            UserFollowService follows,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var followerUserId))
                return Results.Unauthorized();

            var isFollowing = await follows.IsFollowingAsync(followerUserId, username, ct);
            return isFollowing is null
                ? Results.NotFound()
                : Results.Ok(new UserFollowStatusResponse(isFollowing.Value));
        }).RequireAuthorization();

        group.MapPost("/{username}/follow", async (
            string username,
            ClaimsPrincipal principal,
            UserFollowService follows,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var followerUserId))
                return Results.Unauthorized();

            var result = await follows.FollowAsync(followerUserId, username, ct);
            return result switch
            {
                UserFollowResult.TargetNotFound => Results.NotFound(),
                UserFollowResult.CannotFollowSelf => Results.BadRequest(new { message = "Não é permitido seguir a si mesmo." }),
                _ => Results.NoContent()
            };
        }).RequireAuthorization();

        group.MapDelete("/{username}/follow", async (
            string username,
            ClaimsPrincipal principal,
            UserFollowService follows,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var followerUserId))
                return Results.Unauthorized();

            var result = await follows.UnfollowAsync(followerUserId, username, ct);
            return result switch
            {
                UserFollowResult.TargetNotFound => Results.NotFound(),
                UserFollowResult.CannotFollowSelf => Results.BadRequest(new { message = "Não é permitido deixar de seguir a si mesmo." }),
                _ => Results.NoContent()
            };
        }).RequireAuthorization();

        return app;
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(rawId, out userId);
    }

    private static bool TryGetPage(int? offset, int? limit, out int pageOffset, out int pageLimit)
    {
        pageOffset = offset ?? 0;
        pageLimit = limit ?? PublicProfileContentService.DefaultLimit;
        return pageOffset >= 0 && pageLimit >= 1;
    }
}
