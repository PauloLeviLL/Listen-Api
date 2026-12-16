using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Services;

public sealed class PublicProfileContentService(ListenDbContext db)
{
    public const int DefaultLimit = 20;
    public const int MaximumLimit = 50;

    public Task<PublicProfilePage<PublicProfileTrackResponse>?> GetTopTracksAsync(
        string username, int offset, int limit, CancellationToken ct) =>
        GetTrackPageAsync(username, offset, limit, likedOnly: false, ct);

    public Task<PublicProfilePage<PublicProfileTrackResponse>?> GetLikedTracksAsync(
        string username, int offset, int limit, CancellationToken ct) =>
        GetTrackPageAsync(username, offset, limit, likedOnly: true, ct);

    public async Task<PublicProfilePage<PublicProfilePlaylistResponse>?> GetPlaylistsAsync(
        string username, int offset, int limit, CancellationToken ct)
    {
        var userId = await db.Users.AsNoTracking()
            .Where(user => user.Username == UsernameRules.Normalize(username))
            .Select(user => (Guid?)user.Id)
            .FirstOrDefaultAsync(ct);
        if (userId is null)
            return null;

        limit = Math.Min(limit, MaximumLimit);
        var query = db.Playlists.AsNoTracking()
            .Where(playlist => playlist.UserId == userId && playlist.IsPublic);
        var totalCount = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(playlist => playlist.UpdatedAtUtc)
            .ThenBy(playlist => playlist.Id)
            .Skip(offset)
            .Take(limit)
            .Select(playlist => new PublicProfilePlaylistResponse(
                playlist.Id,
                playlist.Name,
                playlist.Description,
                playlist.Tracks.Count,
                playlist.Tracks.OrderBy(track => track.Position)
                    .Select(track => track.ArtworkUrl).FirstOrDefault(),
                playlist.UpdatedAtUtc))
            .ToListAsync(ct);

        return new PublicProfilePage<PublicProfilePlaylistResponse>(items, offset, limit, totalCount);
    }

    private async Task<PublicProfilePage<PublicProfileTrackResponse>?> GetTrackPageAsync(
        string username, int offset, int limit, bool likedOnly, CancellationToken ct)
    {
        var userId = await db.Users.AsNoTracking()
            .Where(user => user.Username == UsernameRules.Normalize(username))
            .Select(user => (Guid?)user.Id)
            .FirstOrDefaultAsync(ct);
        if (userId is null)
            return null;

        limit = Math.Min(limit, MaximumLimit);
        if (likedOnly)
        {
            var query = db.TrackReferences.AsNoTracking()
                .Where(track => track.UserId == userId);
            var totalCount = await query.CountAsync(ct);
            var items = await query
                .OrderByDescending(track => track.CreatedAtUtc)
                .ThenByDescending(track => track.Id)
                .Skip(offset)
                .Take(limit)
                .Select(track => new PublicProfileTrackResponse(
                    track.Provider, track.ExternalId, track.Title, track.Artist,
                    track.Album, track.DurationSeconds, track.ArtworkUrl))
                .ToListAsync(ct);
            return new PublicProfilePage<PublicProfileTrackResponse>(items, offset, limit, totalCount);
        }

        var topTracksQuery = db.UserTrackSignals.AsNoTracking()
            .Where(track => track.UserId == userId && track.PlayCount > 0);
        var topTracksCount = await topTracksQuery.CountAsync(ct);
        var topTracks = await topTracksQuery
            .OrderByDescending(track => track.PlayCount)
            .ThenByDescending(track => track.LastInteractedAtUtc)
            .ThenBy(track => track.Provider)
            .ThenBy(track => track.ExternalId)
            .Skip(offset)
            .Take(limit)
            .Select(track => new PublicProfileTrackResponse(
                track.Provider, track.ExternalId, track.Title, track.Artist,
                track.Album, track.DurationSeconds, track.ArtworkUrl))
            .ToListAsync(ct);
        return new PublicProfilePage<PublicProfileTrackResponse>(topTracks, offset, limit, topTracksCount);
    }
}
