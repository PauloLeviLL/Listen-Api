using System.Security.Claims;
using System.Text.Json;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Infrastructure.Storage;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Listen.Api.Endpoints;

public static class LibraryEndpoints
{
    private const int MaxHistoryItemsPerUser = 30;
    private const int MaxHistoryPlaylistsPerUser = 20;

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
            ILoggerFactory loggerFactory,
            CancellationToken ct) => ToggleLikeAsync(dto, principal, db, recommender, loggerFactory.CreateLogger("Listen.Api.Likes"), ct);

        libraryGroup.MapPost("/likes", ToggleLikeHandler);
        libraryGroup.MapPost("/likes/toggle", ToggleLikeHandler);

        libraryGroup.MapGet("/likes/albums", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var albums = await GetLikedAlbumsAsync(db, userId, ct);
            return Results.Ok(albums);
        });

        libraryGroup.MapPost("/likes/albums", async (
            RecommendedAlbumResponse dto,
            ClaimsPrincipal principal,
            ListenDbContext db,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
            await ToggleLikedAlbumAsync(dto, principal, db, loggerFactory.CreateLogger("Listen.Api.Likes"), ct));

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

        libraryGroup.MapGet("/history/playlists", async (
            ClaimsPrincipal principal,
            ListenDbContext db,
            IPlaylistCoverStorage coverStorage,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var playlists = await GetPlayedPlaylistsAsync(db, coverStorage, userId, ct);
            return Results.Ok(playlists);
        });

        libraryGroup.MapPost("/history/playlists/{playlistId:guid}", async (
            Guid playlistId,
            ClaimsPrincipal principal,
            ListenDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
                return Results.Unauthorized();

            var recorded = await RecordPlaylistPlayAsync(db, userId, playlistId, ct);
            return recorded ? Results.NoContent() : Results.NotFound();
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

    internal static YouTubeCatalogTrack NormalizeLikeTrack(YouTubeCatalogTrack dto)
    {
        static string Clamp(string? value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;
            var trimmed = value.Trim();
            return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
        }

        return dto with
        {
            Provider = CatalogPlaybackReference.NormalizeProvider(dto.Provider),
            ExternalId = CatalogPlaybackReference.NormalizeExternalId(dto.ExternalId),
            Title = Clamp(dto.Title, 300),
            Artist = Clamp(dto.Artist, 200),
            Album = Clamp(dto.Album, 200),
            ArtworkUrl = Clamp(dto.ArtworkUrl, 512),
            DurationSeconds = Math.Max(0, dto.DurationSeconds)
        };
    }

    internal static async Task<IResult> ToggleLikeAsync(
        YouTubeCatalogTrack dto,
        ClaimsPrincipal principal,
        ListenDbContext db,
        RecommendationService recommender,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (!TryGetUserId(principal, out var userId))
            return Results.Unauthorized();

        var normalized = NormalizeLikeTrack(dto);
        if (string.IsNullOrEmpty(normalized.Provider)
            || string.IsNullOrEmpty(normalized.ExternalId)
            || normalized.Provider.Length > 40
            || normalized.ExternalId.Length > 128)
        {
            return Results.BadRequest(new { message = "Referência da faixa inválida." });
        }

        try
        {
            var existing = await db.TrackReferences.FirstOrDefaultAsync(
                t => t.UserId == userId && t.Provider == normalized.Provider && t.ExternalId == normalized.ExternalId,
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
                    Provider = normalized.Provider,
                    ExternalId = normalized.ExternalId,
                    Title = normalized.Title,
                    Artist = normalized.Artist,
                    Album = normalized.Album,
                    DurationSeconds = normalized.DurationSeconds,
                    ArtworkUrl = normalized.ArtworkUrl
                });
                isLiked = true;
            }

            await recommender.StageLikeSignalAsync(userId, normalized, isLiked, ct);
            await db.SaveChangesAsync(ct);
            recommender.InvalidateUserRecommendations(userId);

            return Results.Ok(new { externalId = normalized.ExternalId, isLiked });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var pg = ex.GetBaseException() as PostgresException;
            logger?.LogError(
                ex,
                "Likes.ToggleFailed user_id={UserId} provider={Provider} external_id_len={ExternalIdLen} title_len={TitleLen} artist_len={ArtistLen} album_len={AlbumLen} artwork_len={ArtworkLen} sql_state={SqlState} constraint={Constraint}",
                userId,
                normalized.Provider,
                normalized.ExternalId.Length,
                normalized.Title.Length,
                normalized.Artist.Length,
                normalized.Album.Length,
                normalized.ArtworkUrl.Length,
                pg?.SqlState,
                pg?.ConstraintName);
            throw;
        }
    }

    internal static (string Provider, string ExternalId, string Title, string Artist, string ArtworkUrl, int TrackCount) NormalizeLikedAlbum(
        RecommendedAlbumResponse dto)
    {
        static string Clamp(string? value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;
            var trimmed = value.Trim();
            return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
        }

        var provider = CatalogPlaybackReference.NormalizeProvider(dto.SourceProvider);
        if (string.IsNullOrEmpty(provider))
            provider = "listen";

        var externalId = CatalogPlaybackReference.NormalizeExternalId(dto.SourceAlbumId);
        if (string.IsNullOrEmpty(externalId))
            externalId = CatalogPlaybackReference.NormalizeExternalId(dto.Id);

        return (
            provider,
            externalId,
            Clamp(dto.Title, 250),
            Clamp(dto.Artist, 200),
            Clamp(dto.ArtworkUrl, 512),
            Math.Max(0, dto.TrackCount));
    }

    internal static async Task<List<RecommendedAlbumResponse>> GetLikedAlbumsAsync(
        ListenDbContext db,
        Guid userId,
        CancellationToken ct = default)
    {
        var rows = await db.LikedAlbums
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .ToListAsync(ct);

        return rows
            .Select(a => new RecommendedAlbumResponse(
                $"{a.Provider}:{a.ExternalId}",
                a.Title,
                a.Artist,
                a.ArtworkUrl ?? string.Empty,
                a.TrackCount,
                [],
                a.Provider == "listen" ? null : a.Provider,
                a.Provider == "listen" ? null : a.ExternalId,
                TracksLoaded: false))
            .ToList();
    }

    internal static async Task<IResult> ToggleLikedAlbumAsync(
        RecommendedAlbumResponse dto,
        ClaimsPrincipal principal,
        ListenDbContext db,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (!TryGetUserId(principal, out var userId))
            return Results.Unauthorized();

        var (provider, externalId, title, artist, artworkUrl, trackCount) = NormalizeLikedAlbum(dto);
        if (string.IsNullOrEmpty(provider)
            || string.IsNullOrEmpty(externalId)
            || provider.Length > 40
            || externalId.Length > 128)
        {
            return Results.BadRequest(new { message = "Referência do álbum inválida." });
        }

        try
        {
            var existing = await db.LikedAlbums.FirstOrDefaultAsync(
                a => a.UserId == userId && a.Provider == provider && a.ExternalId == externalId,
                ct);

            bool isLiked;
            if (existing is not null)
            {
                db.LikedAlbums.Remove(existing);
                isLiked = false;
            }
            else
            {
                db.LikedAlbums.Add(new LikedAlbum
                {
                    UserId = userId,
                    Provider = provider,
                    ExternalId = externalId,
                    Title = title,
                    Artist = artist,
                    ArtworkUrl = artworkUrl,
                    TrackCount = trackCount,
                    CreatedAtUtc = DateTime.UtcNow
                });
                isLiked = true;
            }

            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                id = $"{provider}:{externalId}",
                provider,
                externalId,
                isLiked
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var pg = ex.GetBaseException() as PostgresException;
            logger?.LogError(
                ex,
                "Likes.AlbumToggleFailed user_id={UserId} provider={Provider} external_id_len={ExternalIdLen} title_len={TitleLen} artist_len={ArtistLen} artwork_len={ArtworkLen} sql_state={SqlState} constraint={Constraint}",
                userId,
                provider,
                externalId.Length,
                title.Length,
                artist.Length,
                artworkUrl.Length,
                pg?.SqlState,
                pg?.ConstraintName);
            throw;
        }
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

    internal static async Task<List<PlayedPlaylistResponse>> GetPlayedPlaylistsAsync(
        ListenDbContext db,
        IPlaylistCoverStorage coverStorage,
        Guid userId,
        CancellationToken ct = default)
    {
        var rows = await db.UserPlaylistPlays
            .AsNoTracking()
            .Where(h => h.UserId == userId && h.Playlist.UserId != userId)
            .OrderByDescending(h => h.LastPlayedAtUtc)
            .ThenByDescending(h => h.Id)
            .Take(MaxHistoryPlaylistsPerUser)
            .Select(h => new
            {
                h.Playlist.Id,
                h.Playlist.Name,
                h.Playlist.Description,
                TrackCount = h.Playlist.Tracks.Count,
                h.Playlist.CustomCoverKey,
                FirstTrackArtwork = h.Playlist.Tracks
                    .OrderBy(t => t.Position)
                    .Select(t => t.ArtworkUrl)
                    .FirstOrDefault(url => url != null && url != ""),
                CreatorName = h.Playlist.User.Name,
                CreatorUsername = h.Playlist.User.Username,
                h.LastPlayedAtUtc
            })
            .ToListAsync(ct);

        return rows
            .Select(r =>
            {
                var customCoverUrl = coverStorage.GetPublicUrl(r.CustomCoverKey);
                var creatorDisplay = !string.IsNullOrWhiteSpace(r.CreatorName)
                    ? r.CreatorName.Trim()
                    : r.CreatorUsername;
                return new PlayedPlaylistResponse(
                    r.Id,
                    r.Name,
                    r.Description,
                    r.TrackCount,
                    customCoverUrl ?? r.FirstTrackArtwork,
                    customCoverUrl,
                    creatorDisplay,
                    r.CreatorUsername,
                    r.LastPlayedAtUtc
                );
            })
            .ToList();
    }

    internal static async Task<bool> RecordPlaylistPlayAsync(
        ListenDbContext db,
        Guid userId,
        Guid playlistId,
        CancellationToken ct = default)
    {
        var playlist = await db.Playlists
            .AsNoTracking()
            .Where(p => p.Id == playlistId)
            .Select(p => new { p.Id, p.UserId })
            .FirstOrDefaultAsync(ct);

        if (playlist is null)
            return false;

        // Playlists próprias não entram no histórico de descoberta da comunidade.
        if (playlist.UserId == userId)
            return true;

        var now = DateTime.UtcNow;
        var existing = await db.UserPlaylistPlays.FirstOrDefaultAsync(
            h => h.UserId == userId && h.PlaylistId == playlistId,
            ct);

        if (existing is not null)
        {
            existing.LastPlayedAtUtc = now;
            await db.SaveChangesAsync(ct);
            return true;
        }

        db.UserPlaylistPlays.Add(new UserPlaylistPlay
        {
            UserId = userId,
            PlaylistId = playlistId,
            LastPlayedAtUtc = now
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            var concurrent = await db.UserPlaylistPlays.FirstOrDefaultAsync(
                h => h.UserId == userId && h.PlaylistId == playlistId,
                ct);
            if (concurrent is not null)
            {
                concurrent.LastPlayedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }

        return true;
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(rawId, out userId);
    }
}

public sealed record PlayedPlaylistResponse(
    Guid Id,
    string Name,
    string? Description,
    int TrackCount,
    string? CoverUrl,
    string? CustomCoverUrl,
    string CreatorName,
    string CreatorUsername,
    DateTime LastPlayedAtUtc
);

public sealed record SearchQueryLogRequest(string Query);