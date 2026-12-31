using System.Text.RegularExpressions;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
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
                && s.Track.CanonicalKey == lookupCanonicalKey
                && s.Provider.Trim().ToLower() == CatalogPlaybackReference.YouTubeProviderName
                && Regex.IsMatch(s.ProviderTrackId.Trim(), CatalogPlaybackReference.YouTubeVideoIdPattern))
            .OrderByDescending(s => s.TrustLevel)
            .ThenByDescending(s => s.AuthenticityScore)
            .ThenByDescending(s => s.PopularityScore)
            .Take(10)
            .ToListAsync(cancellationToken);

        foreach (var source in matches)
        {
            if (!CatalogPlaybackReference.HasPlayableYouTubeReference(source.Provider, source.ProviderTrackId))
                continue;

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

            var cleanId = CatalogPlaybackReference.NormalizeExternalId(source.ProviderTrackId);
            var streamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, source.Provider, cleanId);
            if (string.IsNullOrEmpty(streamUrl))
                continue;

            var track = new YouTubeCatalogTrack(
                CatalogPlaybackReference.YouTubeProviderName,
                cleanId,
                title,
                artist,
                source.Track.Album?.Title ?? string.Empty,
                source.Track.DurationSeconds,
                source.Track.CoverUrl ?? string.Empty,
                streamUrl);

            if (TrackRadioProviderReference.HasValidShape(track))
                return track;
        }

        return null;
    }

    internal const int MaxCatalogArtistFallbackCandidates = 3;

    public async Task<IReadOnlyList<TrackRadioDiscoveryCandidate>> FindFallbackCandidatesAsync(
        Guid userId,
        YouTubeCatalogTrack seed,
        string seedArtistName,
        IReadOnlySet<string> excludedIdentifiers,
        int limit,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        var maxResults = Math.Clamp(limit, 1, MaxCatalogArtistFallbackCandidates);
        var normalizedSeedArtist = ArtistNameNormalizer.NormalizeKey(seedArtistName);
        var legacyNormalizedSeedArtist = seedArtistName.Trim().ToLowerInvariant();
        var canonicalSeedArtist = RecommendationService.BuildCanonicalArtistKey(seedArtistName);
        if (string.IsNullOrWhiteSpace(normalizedSeedArtist) || string.IsNullOrWhiteSpace(canonicalSeedArtist))
            return [];

        var seedKey = YouTubeProvider.BuildCanonicalTrackKey(seed.Artist, seed.Title);
        var seedBaseSongKey = RecommendationService.BuildBaseSongIdentityKey(seed);
        var candidates = new List<TrackRadioDiscoveryCandidate>(maxResults);
        var seenTrackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenBaseSongKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var sameArtistSources = await db.CatalogTrackSources
            .AsNoTracking()
            .Include(s => s.Track).ThenInclude(t => t.Artist)
            .Include(s => s.Track).ThenInclude(t => t.Album)
            .Where(s => s.TrustLevel != OfficialTrustLevel.Rejected
                && (s.Track.Artist.SearchNormalizedName == normalizedSeedArtist
                    || s.Track.Artist.NormalizedName == legacyNormalizedSeedArtist)
                && s.Provider.Trim().ToLower() == CatalogPlaybackReference.YouTubeProviderName
                && Regex.IsMatch(s.ProviderTrackId.Trim(), CatalogPlaybackReference.YouTubeVideoIdPattern))
            .OrderByDescending(s => s.TrustLevel)
            .ThenByDescending(s => s.PopularityScore)
            .ThenBy(s => s.ProviderTrackId)
            .Take(maxResults * 6)
            .ToListAsync(cancellationToken);

        foreach (var source in sameArtistSources)
        {
            if (candidates.Count >= maxResults)
                break;

            var artistName = source.Track.Artist.Name;
            if (!string.Equals(
                    RecommendationService.BuildCanonicalArtistKey(artistName),
                    canonicalSeedArtist,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!CatalogPlaybackReference.HasPlayableYouTubeReference(source.Provider, source.ProviderTrackId))
                continue;

            var cleanId = CatalogPlaybackReference.NormalizeExternalId(source.ProviderTrackId);
            var streamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, source.Provider, cleanId);
            if (string.IsNullOrEmpty(streamUrl))
                continue;

            var track = new YouTubeCatalogTrack(
                CatalogPlaybackReference.YouTubeProviderName,
                cleanId,
                source.Track.Title,
                artistName,
                source.Track.Album?.Title ?? string.Empty,
                source.Track.DurationSeconds,
                source.Track.CoverUrl ?? string.Empty,
                streamUrl);

            if (!TrackRadioProviderReference.HasValidShape(track))
                continue;
            if (YouTubeProvider.IsOfficialOrVariantNoise(track.Title, track.Artist, track.DurationSeconds, string.Empty))
                continue;
            if (excludedIdentifiers.Contains($"{track.Provider}::{track.ExternalId}"))
                continue;

            var key = YouTubeProvider.BuildCanonicalTrackKey(track.Artist, track.Title);
            var baseSongKey = RecommendationService.BuildBaseSongIdentityKey(track);
            if (string.IsNullOrWhiteSpace(key) || key == seedKey || baseSongKey == seedBaseSongKey)
                continue;
            if (!seenTrackKeys.Add(key) || !seenBaseSongKeys.Add(baseSongKey))
                continue;

            candidates.Add(new TrackRadioDiscoveryCandidate(
                track,
                TrackRadioCandidateSource.CatalogFallback,
                DiscoverySource: "catalog-artist"));
        }

        return candidates;
    }

    public async Task<YouTubeCatalogTrack?> FindSeedMetadataAsync(
        string provider,
        string externalId,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        if (!CatalogPlaybackReference.HasPlayableYouTubeReference(provider, externalId))
            return null;

        var cleanProvider = CatalogPlaybackReference.YouTubeProviderName;
        var cleanId = CatalogPlaybackReference.NormalizeExternalId(externalId);
        var streamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, cleanProvider, cleanId);
        if (string.IsNullOrEmpty(streamUrl))
            return null;

        var signal = await db.UserTrackSignals
            .AsNoTracking()
            .Where(s => s.Provider.Trim().ToLower() == cleanProvider && s.ExternalId.Trim() == cleanId)
            .OrderByDescending(s => s.LastInteractedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (signal is not null && !string.IsNullOrWhiteSpace(signal.Title) && !string.IsNullOrWhiteSpace(signal.Artist))
        {
            return new YouTubeCatalogTrack(
                cleanProvider,
                cleanId,
                signal.Title,
                signal.Artist,
                signal.Album,
                signal.DurationSeconds,
                signal.ArtworkUrl ?? string.Empty,
                streamUrl);
        }

        var playlistTrack = await db.PlaylistTracks
            .AsNoTracking()
            .Where(t => t.Provider.Trim().ToLower() == cleanProvider && t.ExternalId.Trim() == cleanId)
            .OrderByDescending(t => t.AddedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (playlistTrack is not null && !string.IsNullOrWhiteSpace(playlistTrack.Title) && !string.IsNullOrWhiteSpace(playlistTrack.Artist))
        {
            return new YouTubeCatalogTrack(
                cleanProvider,
                cleanId,
                playlistTrack.Title,
                playlistTrack.Artist,
                playlistTrack.Album,
                playlistTrack.DurationSeconds,
                playlistTrack.ArtworkUrl ?? string.Empty,
                streamUrl);
        }

        return null;
    }
}
