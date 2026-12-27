using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Infrastructure.ListenBrainz;

public interface ITrackRadioCatalogLookup
{
    Task<YouTubeCatalogTrack?> FindPlayableMatchAsync(
        string artist,
        string title,
        long? lengthMs,
        string baseUrl,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TrackRadioDiscoveryCandidate>> FindFallbackCandidatesAsync(
        Guid userId,
        YouTubeCatalogTrack seed,
        string seedArtistName,
        IReadOnlySet<string> excludedIdentifiers,
        int limit,
        string baseUrl,
        CancellationToken cancellationToken = default);

    Task<YouTubeCatalogTrack?> FindSeedMetadataAsync(
        string provider,
        string externalId,
        string baseUrl,
        CancellationToken cancellationToken = default);
}

public sealed class EfTrackRadioCatalogLookup(ListenDbContext db) : ITrackRadioCatalogLookup
{
    public async Task<YouTubeCatalogTrack?> FindPlayableMatchAsync(
        string artist,
        string title,
        long? lengthMs,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            return null;

        var canonicalKey = YouTubeProvider.BuildCanonicalTrackKey(artist, title);
        if (string.IsNullOrWhiteSpace(canonicalKey))
            return null;

        var currentMatch = await FindPlayableMatchByKeyAsync(
            artist,
            title,
            lengthMs,
            baseUrl,
            canonicalKey,
            expectedCanonicalKey: null,
            cancellationToken);
        if (currentMatch is not null)
            return currentMatch;

        var legacyKey = YouTubeProvider.BuildLegacyCanonicalTrackKey(artist, title);
        if (string.Equals(legacyKey, canonicalKey, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(legacyKey))
            return null;

        return await FindPlayableMatchByKeyAsync(
            artist,
            title,
            lengthMs,
            baseUrl,
            legacyKey,
            expectedCanonicalKey: canonicalKey,
            cancellationToken);
    }

    private async Task<YouTubeCatalogTrack?> FindPlayableMatchByKeyAsync(
        string artist,
        string title,
        long? lengthMs,
        string baseUrl,
        string lookupCanonicalKey,
        string? expectedCanonicalKey,
        CancellationToken cancellationToken)
    {
        var matches = await db.CatalogTrackSources
            .AsNoTracking()
            .Include(s => s.Track).ThenInclude(t => t.Artist)
            .Include(s => s.Track).ThenInclude(t => t.Album)
            .Where(s => s.TrustLevel != OfficialTrustLevel.Rejected
                && s.Track.CanonicalKey == lookupCanonicalKey)
            .OrderByDescending(s => s.TrustLevel)
            .ThenByDescending(s => s.AuthenticityScore)
            .ThenByDescending(s => s.PopularityScore)
            .Take(10)
            .ToListAsync(cancellationToken);

        foreach (var source in matches)
        {
            if (expectedCanonicalKey is not null
                && !YouTubeProvider.MatchesCanonicalTrackKey(
                    source.Track.Artist.Name,
                    source.Track.Title,
                    expectedCanonicalKey))
            {
                continue;
            }

            if (lengthMs is > 0 && source.Track.DurationSeconds > 0
                && Math.Abs(source.Track.DurationSeconds - lengthMs.Value / 1000d) > 12)
                continue;

            var track = new YouTubeCatalogTrack(
                source.Provider,
                source.ProviderTrackId,
                title,
                artist,
                source.Track.Album?.Title ?? string.Empty,
                source.Track.DurationSeconds,
                source.Track.CoverUrl ?? string.Empty,
                $"{baseUrl}/api/catalog/stream/{source.ProviderTrackId}");

            if (TrackRadioProviderReference.HasValidShape(track))
                return track;
        }

        return null;
    }

    public async Task<IReadOnlyList<TrackRadioDiscoveryCandidate>> FindFallbackCandidatesAsync(
        Guid userId,
        YouTubeCatalogTrack seed,
        string seedArtistName,
        IReadOnlySet<string> excludedIdentifiers,
        int limit,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        var takeLimit = Math.Clamp(limit, 1, 50) * 3;
        var seedKey = YouTubeProvider.BuildCanonicalTrackKey(seed.Artist, seed.Title);
        var normalizedSeedArtist = YouTubeProvider.BuildCanonicalTrackKey(seedArtistName, string.Empty);
        var candidates = new List<TrackRadioDiscoveryCandidate>();
        var seenTrackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(YouTubeCatalogTrack track, string discoverySource)
        {
            if (!TrackRadioProviderReference.HasValidShape(track))
                return;
            if (YouTubeProvider.IsOfficialOrVariantNoise(track.Title, track.Artist, track.DurationSeconds, string.Empty))
                return;
            if (excludedIdentifiers.Contains($"{track.Provider}::{track.ExternalId}"))
                return;
            var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            if (string.IsNullOrWhiteSpace(key) || key == seedKey || !seenTrackKeys.Add(key))
                return;

            candidates.Add(new TrackRadioDiscoveryCandidate(
                track,
                TrackRadioCandidateSource.CatalogFallback,
                DiscoverySource: discoverySource));
        }

        if (!string.IsNullOrWhiteSpace(normalizedSeedArtist))
        {
            var sameArtistSources = await db.CatalogTrackSources
                .AsNoTracking()
                .Include(s => s.Track).ThenInclude(t => t.Artist)
                .Include(s => s.Track).ThenInclude(t => t.Album)
                .Where(s => s.TrustLevel != OfficialTrustLevel.Rejected
                    && s.Track.Artist.NormalizedName == normalizedSeedArtist)
                .OrderByDescending(s => s.TrustLevel)
                .ThenByDescending(s => s.PopularityScore)
                .Take(takeLimit)
                .ToListAsync(cancellationToken);

            foreach (var source in sameArtistSources)
            {
                TryAdd(new YouTubeCatalogTrack(
                    source.Provider,
                    source.ProviderTrackId,
                    source.Track.Title,
                    source.Track.Artist.Name,
                    source.Track.Album?.Title ?? string.Empty,
                    source.Track.DurationSeconds,
                    source.Track.CoverUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{source.ProviderTrackId}"),
                    "catalog-artist");
            }
        }

        if (userId != Guid.Empty && candidates.Count < takeLimit)
        {
            var signals = await db.UserTrackSignals
                .AsNoTracking()
                .Where(s => s.UserId == userId)
                .OrderByDescending(s => s.IsLiked)
                .ThenByDescending(s => s.CompletedCount)
                .ThenByDescending(s => s.LastInteractedAtUtc)
                .Take(takeLimit)
                .ToListAsync(cancellationToken);

            foreach (var signal in signals)
            {
                var listens = Math.Max(signal.PlayCount, signal.CompletedCount + signal.EarlySkipCount);
                var skipRate = listens > 0 ? (double)signal.EarlySkipCount / listens : 0.0;
                if (!signal.IsLiked && skipRate >= 0.65 && signal.CompletedCount == 0)
                    continue;

                TryAdd(new YouTubeCatalogTrack(
                    signal.Provider,
                    signal.ExternalId,
                    signal.Title,
                    signal.Artist,
                    signal.Album,
                    signal.DurationSeconds,
                    signal.ArtworkUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{signal.ExternalId}"),
                    "user-signals");
            }

            if (candidates.Count < takeLimit)
            {
                var playlistTracks = await db.Playlists
                    .AsNoTracking()
                    .Where(p => p.UserId == userId)
                    .SelectMany(p => p.Tracks)
                    .Take(takeLimit)
                    .ToListAsync(cancellationToken);

                foreach (var pt in playlistTracks)
                {
                    TryAdd(new YouTubeCatalogTrack(
                        pt.Provider,
                        pt.ExternalId,
                        pt.Title,
                        pt.Artist,
                        pt.Album,
                        pt.DurationSeconds,
                        pt.ArtworkUrl ?? string.Empty,
                        $"{baseUrl}/api/catalog/stream/{pt.ExternalId}"),
                        "user-playlist");
                }
            }
        }

        if (candidates.Count < takeLimit)
        {
            var catalogTracks = await db.CatalogTrackSources
                .AsNoTracking()
                .Include(s => s.Track).ThenInclude(t => t.Artist)
                .Include(s => s.Track).ThenInclude(t => t.Album)
                .Where(s => s.TrustLevel != OfficialTrustLevel.Rejected)
                .OrderByDescending(s => s.TrustLevel)
                .ThenByDescending(s => s.PopularityScore)
                .Take(takeLimit)
                .ToListAsync(cancellationToken);

            foreach (var source in catalogTracks)
            {
                TryAdd(new YouTubeCatalogTrack(
                    source.Provider,
                    source.ProviderTrackId,
                    source.Track.Title,
                    source.Track.Artist.Name,
                    source.Track.Album?.Title ?? string.Empty,
                    source.Track.DurationSeconds,
                    source.Track.CoverUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{source.ProviderTrackId}"),
                    "catalog-fallback");
            }
        }

        return candidates;
    }

    public async Task<YouTubeCatalogTrack?> FindSeedMetadataAsync(
        string provider,
        string externalId,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        var signal = await db.UserTrackSignals
            .AsNoTracking()
            .Where(s => s.Provider == provider && s.ExternalId == externalId)
            .OrderByDescending(s => s.LastInteractedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (signal is not null && !string.IsNullOrWhiteSpace(signal.Title) && !string.IsNullOrWhiteSpace(signal.Artist))
        {
            return new YouTubeCatalogTrack(
                signal.Provider,
                signal.ExternalId,
                signal.Title,
                signal.Artist,
                signal.Album,
                signal.DurationSeconds,
                signal.ArtworkUrl ?? string.Empty,
                $"{baseUrl}/api/catalog/stream/{signal.ExternalId}");
        }

        var playlistTrack = await db.PlaylistTracks
            .AsNoTracking()
            .Where(t => t.Provider == provider && t.ExternalId == externalId)
            .OrderByDescending(t => t.AddedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (playlistTrack is not null && !string.IsNullOrWhiteSpace(playlistTrack.Title) && !string.IsNullOrWhiteSpace(playlistTrack.Artist))
        {
            return new YouTubeCatalogTrack(
                playlistTrack.Provider,
                playlistTrack.ExternalId,
                playlistTrack.Title,
                playlistTrack.Artist,
                playlistTrack.Album,
                playlistTrack.DurationSeconds,
                playlistTrack.ArtworkUrl ?? string.Empty,
                $"{baseUrl}/api/catalog/stream/{playlistTrack.ExternalId}");
        }

        return null;
    }
}
