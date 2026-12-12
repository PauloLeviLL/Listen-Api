using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Services;

public sealed class CatalogRepositoryService(ListenDbContext db)
{
    public async Task<IReadOnlyList<YouTubeCatalogTrack>> GetCachedTracksAsync(
        string query,
        string baseUrl,
        int limit = 24,
        CancellationToken ct = default)
    {
        var terms = (query ?? string.Empty)
            .ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2)
            .Distinct()
            .ToArray();

        if (terms.Length == 0)
            return [];

        var queryable = db.CatalogTrackSources
            .AsNoTracking()
            .Include(s => s.Track)
                .ThenInclude(t => t.Artist)
            .Include(s => s.Track)
                .ThenInclude(t => t.Album)
            .Where(s => s.TrustLevel != OfficialTrustLevel.Rejected);

        foreach (var rawTerm in terms)
        {
            var term = rawTerm.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            queryable = queryable.Where(s =>
                EF.Functions.ILike(s.Track.Title, $"%{term}%", "\\")
                || EF.Functions.ILike(s.Track.Artist.Name, $"%{term}%", "\\")
                || (s.Track.Album != null && EF.Functions.ILike(s.Track.Album.Title, $"%{term}%", "\\")));
        }

        var matched = await queryable
            .OrderByDescending(s => s.TrustLevel)
            .ThenByDescending(s => s.AuthenticityScore)
            .ThenByDescending(s => s.PopularityScore)
            .Take(limit)
            .Select(s => new YouTubeCatalogTrack(
                s.Provider,
                s.ProviderTrackId,
                s.Track.Title,
                s.Track.Artist.Name,
                s.Track.Album == null ? string.Empty : s.Track.Album.Title,
                s.Track.DurationSeconds,
                s.Track.CoverUrl ?? string.Empty,
                $"{baseUrl}/api/catalog/stream/{s.ProviderTrackId}"
            ))
            .ToListAsync(ct);

        return matched;
    }

    public async Task PersistRankedCandidatesAsync(
        IEnumerable<RankedCandidate> rankedCandidates,
        CancellationToken ct = default)
    {
        var list = rankedCandidates.Take(30).ToList();
        if (list.Count == 0)
            return;

        var nowUtc = DateTime.UtcNow;

        foreach (var item in list)
        {
            var trackDto = item.Track;
            if (string.IsNullOrWhiteSpace(trackDto.ExternalId) || string.IsNullOrWhiteSpace(trackDto.Title))
                continue;

            var artistName = string.IsNullOrWhiteSpace(trackDto.Artist) ? "Artista" : trackDto.Artist.Trim();
            var normArtist = artistName.ToLowerInvariant();

            var artist = await db.CatalogArtists
                .FirstOrDefaultAsync(a => a.NormalizedName == normArtist, ct);

            if (artist is null)
            {
                artist = new CatalogArtist
                {
                    Name = artistName,
                    NormalizedName = normArtist,
                    OfficialChannelId = string.IsNullOrWhiteSpace(item.ChannelId) ? null : item.ChannelId,
                    AvatarUrl = string.IsNullOrWhiteSpace(trackDto.ArtworkUrl) ? null : trackDto.ArtworkUrl,
                    Verified = item.TrustLevel == OfficialTrustLevel.ConfirmedOfficial,
                    UpdatedAtUtc = nowUtc
                };
                db.CatalogArtists.Add(artist);
            }
            else
            {
                if (item.TrustLevel == OfficialTrustLevel.ConfirmedOfficial)
                    artist.Verified = true;
                if (string.IsNullOrWhiteSpace(artist.OfficialChannelId) && !string.IsNullOrWhiteSpace(item.ChannelId))
                    artist.OfficialChannelId = item.ChannelId;
                if (string.IsNullOrWhiteSpace(artist.AvatarUrl) && !string.IsNullOrWhiteSpace(trackDto.ArtworkUrl))
                    artist.AvatarUrl = trackDto.ArtworkUrl;
                artist.UpdatedAtUtc = nowUtc;
            }

            CatalogAlbum? album = null;
            if (!string.IsNullOrWhiteSpace(trackDto.Album)
                && !trackDto.Album.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
            {
                var albumTitle = trackDto.Album.Trim();
                var normAlbum = albumTitle.ToLowerInvariant();

                album = await db.CatalogAlbums
                    .FirstOrDefaultAsync(al => al.ArtistId == artist.Id && al.NormalizedTitle == normAlbum, ct);

                if (album is null)
                {
                    album = new CatalogAlbum
                    {
                        Artist = artist,
                        Title = albumTitle,
                        NormalizedTitle = normAlbum,
                        CoverUrl = string.IsNullOrWhiteSpace(trackDto.ArtworkUrl) ? null : trackDto.ArtworkUrl,
                        UpdatedAtUtc = nowUtc
                    };
                    db.CatalogAlbums.Add(album);
                }
            }

            var catalogTrack = await db.CatalogTrackItems
                .FirstOrDefaultAsync(t => t.CanonicalKey == item.CanonicalKey, ct);

            if (catalogTrack is null)
            {
                catalogTrack = new CatalogTrackItem
                {
                    Artist = artist,
                    Album = album,
                    Title = trackDto.Title.Trim(),
                    CanonicalKey = item.CanonicalKey,
                    DurationSeconds = trackDto.DurationSeconds,
                    CoverUrl = string.IsNullOrWhiteSpace(trackDto.ArtworkUrl) ? null : trackDto.ArtworkUrl,
                    UpdatedAtUtc = nowUtc
                };
                db.CatalogTrackItems.Add(catalogTrack);
            }
            else
            {
                if (album is not null && catalogTrack.AlbumId is null)
                    catalogTrack.Album = album;
                if (string.IsNullOrWhiteSpace(catalogTrack.CoverUrl) && !string.IsNullOrWhiteSpace(trackDto.ArtworkUrl))
                    catalogTrack.CoverUrl = trackDto.ArtworkUrl;
                if (trackDto.DurationSeconds > 0)
                    catalogTrack.DurationSeconds = trackDto.DurationSeconds;
                catalogTrack.UpdatedAtUtc = nowUtc;
            }

            var source = await db.CatalogTrackSources
                .FirstOrDefaultAsync(s => s.Provider == trackDto.Provider && s.ProviderTrackId == trackDto.ExternalId, ct);

            if (source is null)
            {
                db.CatalogTrackSources.Add(new CatalogTrackSource
                {
                    Track = catalogTrack,
                    Provider = trackDto.Provider,
                    ProviderTrackId = trackDto.ExternalId,
                    ChannelId = item.ChannelId,
                    ChannelTitle = string.IsNullOrWhiteSpace(item.ChannelTitle) ? artistName : item.ChannelTitle,
                    TrustLevel = item.TrustLevel,
                    AuthenticityScore = item.AuthenticityScore,
                    PopularityScore = item.PopularityScore,
                    LastVerifiedAtUtc = nowUtc
                });
            }
            else
            {
                source.Track = catalogTrack;
                source.TrustLevel = item.TrustLevel;
                source.AuthenticityScore = item.AuthenticityScore;
                source.PopularityScore = item.PopularityScore;
                source.LastVerifiedAtUtc = nowUtc;
            }
        }

        await db.SaveChangesAsync(ct);
    }
}
