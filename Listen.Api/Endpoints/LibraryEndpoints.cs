using System.Security.Claims;
using System.Text.Json;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Endpoints;

public static class LibraryEndpoints
{
    private const int MaxHistoryItemsPerUser = 30;

    public static IEndpointRouteBuilder MapLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var libraryGroup = app.MapGroup("/api/library").RequireAuthorization();
        var playbackGroup = app.MapGroup("/api/playback").RequireAuthorization();

        libraryGroup.MapGet("/likes", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await GetLikedTracksAsync(db, userId, baseUrl, ct);

            return Results.Ok(tracks);
        });

        Task<IResult> ToggleLikeHandler(
            YouTubeCatalogTrack dto,
            ClaimsPrincipal principal,
            ListenDbContext db,
            RecommendationService recommender,
            CancellationToken ct) => ToggleLikeAsync(dto, principal, db, recommender, ct);

        libraryGroup.MapPost("/likes", ToggleLikeHandler);
        libraryGroup.MapPost("/likes/toggle", ToggleLikeHandler);

        libraryGroup.MapGet("/history", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var tracks = await GetHistoryTracksAsync(db, userId, baseUrl, ct);

            return Results.Ok(tracks);
        });

        libraryGroup.MapPost("/history", async (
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

            await TrimUserHistoryOverflowAsync(db, userId, ct);

            return Results.NoContent();
        });

        libraryGroup.MapDelete("/history", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            await ClearUserHistoryAsync(db, userId, ct);
            return Results.NoContent();
        });

        libraryGroup.MapPost("/searches", async (
            SearchQueryLogRequest dto,
            ClaimsPrincipal principal,
            RecommendationService recommender,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            await recommender.RecordSearchQueryAsync(userId, dto.Query, ct);
            return Results.NoContent();
        });

        Task<IResult> GetSessionHandler(
            ClaimsPrincipal principal,
            ListenDbContext db,
            HttpContext http,
            CancellationToken ct) => GetSessionAsync(principal, db, http, ct);

        Task<IResult> SaveSessionHandler(
            PlaybackSessionDto dto,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) => SaveSessionAsync(dto, principal, db, ct);

        libraryGroup.MapGet("/session", GetSessionHandler);
        libraryGroup.MapPut("/session", SaveSessionHandler);
        playbackGroup.MapGet("/session", GetSessionHandler);
        playbackGroup.MapPut("/session", SaveSessionHandler);

        return app;
    }

    private static async Task<IResult> GetSessionAsync(
        ClaimsPrincipal principal,
        ListenDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        if (!TryGetUserId(principal, out var userId))
            return Results.Unauthorized();

        var session = await db.UserPlaybackSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.UserId == userId, ct);

        var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
        return Results.Ok(BuildPlaybackSessionDto(session, baseUrl));
    }

    internal static async Task<List<YouTubeCatalogTrack>> GetLikedTracksAsync(
        ListenDbContext db,
        Guid userId,
        string baseUrl,
        CancellationToken ct = default)
    {
        var rows = await db.TrackReferences
            .AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.Id)
            .Select(t => new
            {
                t.Provider,
                t.ExternalId,
                t.Title,
                t.Artist,
                t.Album,
                t.DurationSeconds,
                t.ArtworkUrl
            })
            .ToListAsync(ct);

        return rows
            .Select(t => new YouTubeCatalogTrack(
                t.Provider,
                t.ExternalId,
                t.Title,
                t.Artist,
                t.Album,
                t.DurationSeconds,
                t.ArtworkUrl ?? string.Empty,
                CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, t.Provider, t.ExternalId)))
            .ToList();
    }

    internal static async Task<List<YouTubeCatalogTrack>> GetHistoryTracksAsync(
        ListenDbContext db,
        Guid userId,
        string baseUrl,
        CancellationToken ct = default)
    {
        var rows = await db.PlaybackHistory
            .AsNoTracking()
            .Where(h => h.UserId == userId)
            .OrderByDescending(h => h.PlayedAtUtc)
            .Take(MaxHistoryItemsPerUser)
            .Select(h => new
            {
                h.Provider,
                h.ExternalId,
                h.Title,
                h.Artist,
                h.Album,
                h.DurationSeconds,
                h.ArtworkUrl
            })
            .ToListAsync(ct);

        return rows
            .Select(h => new YouTubeCatalogTrack(
                h.Provider,
                h.ExternalId,
                h.Title,
                h.Artist,
                h.Album,
                h.DurationSeconds,
                h.ArtworkUrl ?? string.Empty,
                CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, h.Provider, h.ExternalId)))
            .ToList();
    }

    internal static PlaybackSessionDto BuildPlaybackSessionDto(
        UserPlaybackSession? session,
        string baseUrl)
    {
        if (session is null)
            return new PlaybackSessionDto(null, 0, false, "off", []);

        YouTubeCatalogTrack? current = null;
        if (!string.IsNullOrWhiteSpace(session.CurrentTrackJson))
        {
            var parsed = JsonSerializer.Deserialize<YouTubeCatalogTrack>(session.CurrentTrackJson);
            if (parsed is not null)
            {
                current = parsed with
                {
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, parsed.Provider, parsed.ExternalId)
                };
            }
        }

        var queue = new List<YouTubeCatalogTrack>();
        if (!string.IsNullOrWhiteSpace(session.QueueJson))
        {
            var parsedQueue = JsonSerializer.Deserialize<List<YouTubeCatalogTrack>>(session.QueueJson) ?? [];
            queue = parsedQueue
                .Take(50)
                .Select(t => t with
                {
                    StreamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, t.Provider, t.ExternalId)
                })
                .ToList();
        }

        return new PlaybackSessionDto(
            current,
            session.PositionSeconds,
            session.Shuffle,
            session.RepeatMode,
            queue
        );
    }

    private static async Task<IResult> SaveSessionAsync(
        PlaybackSessionDto dto,
        ClaimsPrincipal principal,
        ListenDbContext db,
        CancellationToken ct)
    {
        if (!TryGetUserId(principal, out var userId))
            return Results.Unauthorized();

        var safeQueue = (dto.Queue ?? [])
            .Where(t => t.Provider != "local")
            .Take(50)
            .ToList();

        var safeCurrent = dto.CurrentTrack is { Provider: not "local" } ? dto.CurrentTrack : null;

        var session = await db.UserPlaybackSessions.FirstOrDefaultAsync(s => s.UserId == userId, ct);
        if (session is null)
        {
            session = new UserPlaybackSession { UserId = userId };
            db.UserPlaybackSessions.Add(session);
        }

        session.CurrentTrackJson = safeCurrent is null ? null : JsonSerializer.Serialize(safeCurrent);
        session.PositionSeconds = Math.Max(0, dto.PositionSeconds);
        session.Shuffle = dto.Shuffle;
        session.RepeatMode = string.IsNullOrWhiteSpace(dto.RepeatMode) ? "off" : dto.RepeatMode;
        session.QueueJson = JsonSerializer.Serialize(safeQueue);
        session.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ToggleLikeAsync(
        YouTubeCatalogTrack dto,
        ClaimsPrincipal principal,
        ListenDbContext db,
        RecommendationService recommender,
        CancellationToken ct)
    {
        if (!TryGetUserId(principal, out var userId))
            return Results.Unauthorized();

        var existing = await db.TrackReferences.FirstOrDefaultAsync(
            t => t.UserId == userId && t.Provider == dto.Provider && t.ExternalId == dto.ExternalId,
            ct);

        bool isLiked;
        if (existing is not null)
        {
            db.TrackReferences.Remove(existing);
            isLiked = false;
        }
        else
        {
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
            isLiked = true;
        }

        await db.SaveChangesAsync(ct);
        await recommender.SyncLikeSignalAsync(userId, dto, isLiked, ct);

        return Results.Ok(new { externalId = dto.ExternalId, isLiked });
    }

    internal static async Task TrimUserHistoryOverflowAsync(
        ListenDbContext db,
        Guid userId,
        CancellationToken ct = default)
    {
        var overflowIds = await db.PlaybackHistory
            .Where(h => h.UserId == userId)
            .OrderByDescending(h => h.PlayedAtUtc)
            .ThenByDescending(h => h.Id)
            .Skip(MaxHistoryItemsPerUser)
            .Select(h => h.Id)
            .ToListAsync(ct);

        if (overflowIds.Count == 0)
            return;

        var deleteQuery = db.PlaybackHistory
            .Where(h => h.UserId == userId && overflowIds.Contains(h.Id));

        if (db.Database.IsRelational())
        {
            await deleteQuery.ExecuteDeleteAsync(ct);
            return;
        }

        // Fallback exclusivo para providers de teste não-relacionais (ex.: EF Core InMemory).
        var items = await deleteQuery.ToListAsync(ct);
        if (items.Count > 0)
        {
            db.PlaybackHistory.RemoveRange(items);
            await db.SaveChangesAsync(ct);
        }
    }

    internal static async Task ClearUserHistoryAsync(
        ListenDbContext db,
        Guid userId,
        CancellationToken ct = default)
    {
        var query = db.PlaybackHistory.Where(h => h.UserId == userId);
        if (db.Database.IsRelational())
        {
            await query.ExecuteDeleteAsync(ct);
            return;
        }

        // Fallback exclusivo para providers de teste não-relacionais (ex.: EF Core InMemory).
        var items = await query.ToListAsync(ct);
        if (items.Count > 0)
        {
            db.PlaybackHistory.RemoveRange(items);
            await db.SaveChangesAsync(ct);
        }
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(rawId, out userId);
    }
}

public sealed record SearchQueryLogRequest(string Query);