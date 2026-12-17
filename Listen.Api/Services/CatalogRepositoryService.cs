using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Performance;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Services;

public sealed class CatalogRepositoryService(ListenDbContext db)
{
    public async Task<IReadOnlyList<ArtistCardDto>> SearchCatalogArtistsAsync(
        string query,
        int limit = 8,
        CancellationToken ct = default)
    {
        var normalizedQuery = NormalizeCatalogArtistName(query);
        if (normalizedQuery.Length < 2 || limit <= 0)
            return [];

        var queryTokens = normalizedQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length >= 2)
            .Take(12)
            .ToArray();
        var queryPhrases = BuildQueryPhrases(queryTokens);

        var matches = await db.CatalogArtists
            .AsNoTracking()
            .Where(artist => artist.NormalizedName == normalizedQuery
                || artist.NormalizedName.StartsWith(normalizedQuery)
                || artist.NormalizedName.Contains(normalizedQuery)
                || queryPhrases.Contains(artist.NormalizedName))
            .OrderByDescending(artist => artist.NormalizedName == normalizedQuery)
            .ThenByDescending(artist => artist.NormalizedName.StartsWith(normalizedQuery))
            .ThenByDescending(artist => artist.NormalizedName.Contains(normalizedQuery))
            .ThenByDescending(artist => queryPhrases.Contains(artist.NormalizedName))
            .ThenBy(artist => artist.NormalizedName)
            .Take(Math.Clamp(limit * 8, 32, 160))
            .Select(artist => new ArtistCardDto(
                $"catalog-artist-{artist.Id:N}",
                artist.Name,
                "Artista",
                artist.AvatarUrl ?? string.Empty))
            .ToListAsync(ct);

        return matches
            .Select(card => (Card: card, Relevance: GetArtistSearchRelevance(card.Name, query)))
            .Where(item => item.Relevance >= MinimumArtistRelevance)
            .OrderByDescending(item => item.Relevance)
            .ThenBy(item => item.Card.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(item => item.Card)
            .ToList();
    }

    public static IReadOnlyList<ArtistCardDto> MergeArtistSearchResults(
        string query,
        IEnumerable<ArtistCardDto> localArtists,
        IEnumerable<ArtistCardDto> externalArtists,
        int limit = 12)
    {
        if (limit <= 0)
            return [];

        var ranked = localArtists.Select(card => (Card: card, IsLocal: true))
            .Concat(externalArtists.Select(card => (Card: card, IsLocal: false)))
            .Select(item => (item.Card, item.IsLocal, Relevance: GetArtistSearchRelevance(item.Card.Name, query)))
            .Where(item => item.Relevance >= MinimumArtistRelevance)
            .GroupBy(item => NormalizeComparableArtistName(item.Card.Name), StringComparer.OrdinalIgnoreCase)
            .Select(group => MergeArtistCards(group.ToList()))
            .OrderByDescending(item => item.Relevance)
            .ThenBy(item => item.Card.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(item => item.Card)
            .ToList();

        return ranked;
    }

    internal static int GetArtistSearchRelevance(string artistName, string query)
    {
        var artist = NormalizeComparableArtistName(artistName);
        var normalizedQuery = NormalizeComparableArtistName(query);
        if (artist.Length < 2 || normalizedQuery.Length < 2)
            return 0;

        if (artist.Equals(normalizedQuery, StringComparison.Ordinal))
            return 1000;
        if (artist.StartsWith(normalizedQuery, StringComparison.Ordinal))
            return 900;
        if (artist.Contains(normalizedQuery, StringComparison.Ordinal))
            return 800;
        if (ContainsPhrase(normalizedQuery, artist))
            return 750;

        var queryTokens = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        var artistTokens = artist.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !ArtistNameStopWords.Contains(token))
            .ToArray();
        if (artistTokens.Length > 0 && artistTokens.All(queryTokens.Contains))
            return 650;

        return 0;
    }

    private const int MinimumArtistRelevance = 650;

    private static string[] BuildQueryPhrases(string[] tokens)
    {
        var phrases = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; start < tokens.Length; start++)
        {
            for (var length = 1; start + length <= tokens.Length; length++)
                phrases.Add(string.Join(' ', tokens.Skip(start).Take(length)));
        }

        return phrases.ToArray();
    }

    private static (ArtistCardDto Card, int Relevance) MergeArtistCards(
        IReadOnlyList<(ArtistCardDto Card, bool IsLocal, int Relevance)> group)
    {
        var local = group.FirstOrDefault(item => item.IsLocal).Card;
        var external = group.FirstOrDefault(item => !item.IsLocal).Card;
        var preferred = local ?? external ?? group[0].Card;
        var mostCompleteName = group.Select(item => item.Card.Name)
            .OrderByDescending(name => name.Length)
            .First();
        var avatar = group.OrderBy(item => item.IsLocal)
            .Select(item => item.Card.AvatarUrl)
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)) ?? string.Empty;
        var subtitle = group.Select(item => item.Card.Subtitle)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .OrderByDescending(value => value.Length)
            .FirstOrDefault() ?? "Artista";

        return (preferred with { Name = mostCompleteName, Subtitle = subtitle, AvatarUrl = avatar },
            group.Max(item => item.Relevance));
    }

    private static readonly HashSet<string> ArtistNameStopWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "and", "of", "da", "de", "do", "das", "dos", "e"
    };

    private static bool ContainsPhrase(string text, string phrase) =>
        text.Equals(phrase, StringComparison.Ordinal)
        || text.StartsWith(phrase + " ", StringComparison.Ordinal)
        || text.EndsWith(" " + phrase, StringComparison.Ordinal)
        || text.Contains(" " + phrase + " ", StringComparison.Ordinal);

    private static string NormalizeCatalogArtistName(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant();

    private static string NormalizeComparableArtistName(string? value)
    {
        var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append(character);
        }

        return Regex.Replace(builder.ToString().ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();
    }

    public async Task<IReadOnlyList<YouTubeCatalogTrack>> GetCachedTracksAsync(
        string query,
        string baseUrl,
        int limit = 24,
        CancellationToken ct = default) =>
        (await GetCachedRankedTracksAsync(query, baseUrl, new TrackRankingService(), limit, ct))
        .Select(candidate => candidate.Track)
        .ToList();

    public async Task<IReadOnlyList<RankedCandidate>> GetCachedRankedTracksAsync(
        string query,
        string baseUrl,
        TrackRankingService rankingService,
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

        var normalizedQuery = (query ?? string.Empty).ToLowerInvariant().Trim();
        var escapedQuery = normalizedQuery.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        IOrderedQueryable<CatalogTrackSource> orderedQuery = queryable
            .OrderByDescending(s => EF.Functions.ILike(s.Track.Title, escapedQuery, "\\"))
            .ThenByDescending(s => EF.Functions.ILike(s.Track.Artist.Name, escapedQuery, "\\"))
            .ThenByDescending(s => EF.Functions.ILike(s.Track.Title, $"{escapedQuery}%", "\\"))
            .ThenByDescending(s => EF.Functions.ILike(s.Track.Artist.Name, $"{escapedQuery}%", "\\"));

        foreach (var term in terms)
        {
            var escapedTerm = term.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            orderedQuery = orderedQuery
                .ThenByDescending(s => EF.Functions.ILike(s.Track.Title, $"%{escapedTerm}%", "\\"))
                .ThenByDescending(s => EF.Functions.ILike(s.Track.Artist.Name, $"%{escapedTerm}%", "\\"))
                .ThenByDescending(s => s.Track.Album != null
                    && EF.Functions.ILike(s.Track.Album.Title, $"%{escapedTerm}%", "\\"));
        }

        var candidatePoolLimit = Math.Clamp(limit * 8, 48, 200);
        var matched = await orderedQuery
            .ThenByDescending(s => s.AuthenticityScore)
            .ThenByDescending(s => s.PopularityScore)
            .Take(candidatePoolLimit)
            .Select(s => new RankedCandidate(
                new YouTubeCatalogTrack(
                    s.Provider,
                    s.ProviderTrackId,
                    s.Track.Title,
                    s.Track.Artist.Name,
                    s.Track.Album == null ? string.Empty : s.Track.Album.Title,
                    s.Track.DurationSeconds,
                    s.Track.CoverUrl ?? string.Empty,
                    $"{baseUrl}/api/catalog/stream/{s.ProviderTrackId}"),
                s.TrustLevel,
                s.AuthenticityScore,
                s.PopularityScore,
                s.Track.CanonicalKey,
                s.ChannelId,
                s.ChannelTitle))
            .ToListAsync(ct);

        return rankingService.RankCatalogCandidates(matched, normalizedQuery).Take(limit).ToList();
    }

    public async Task PersistRankedCandidatesAsync(
        IEnumerable<RankedCandidate> rankedCandidates,
        CancellationToken ct = default)
    {
        var seenSources = new HashSet<(string Provider, string ExternalId)>();
        var list = rankedCandidates
            .Take(30)
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Track.ExternalId)
                && !string.IsNullOrWhiteSpace(candidate.Track.Title))
            .Where(candidate => seenSources.Add((candidate.Track.Provider, candidate.Track.ExternalId)))
            .ToList();
        if (list.Count == 0)
            return;

        await PersistBatchAsync(list, allowUniqueConflictRetry: true, ct);
    }

    private async Task PersistBatchAsync(
        IReadOnlyList<RankedCandidate> list,
        bool allowUniqueConflictRetry,
        CancellationToken ct)
    {
        try
        {
            await PersistBatchCoreAsync(list, ct);
        }
        catch (DbUpdateException ex) when (allowUniqueConflictRetry
            && CatalogPersistenceDiagnostics.IsCatalogUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            await PersistBatchAsync(list, allowUniqueConflictRetry: false, ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task PersistBatchCoreAsync(IReadOnlyList<RankedCandidate> list, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var artistsByName = new Dictionary<string, CatalogArtist>(StringComparer.Ordinal);
        var albumsByArtistAndTitle = new Dictionary<(Guid ArtistId, string NormalizedTitle), CatalogAlbum>();
        var tracksByCanonicalKey = new Dictionary<string, CatalogTrackItem>(StringComparer.Ordinal);
        var sourcesByProviderAndId = new Dictionary<(string Provider, string ExternalId), CatalogTrackSource>();

        foreach (var item in list)
        {
            var trackDto = item.Track;
            if (string.IsNullOrWhiteSpace(trackDto.ExternalId) || string.IsNullOrWhiteSpace(trackDto.Title))
                continue;

            var artistName = string.IsNullOrWhiteSpace(trackDto.Artist) ? "Artista" : trackDto.Artist.Trim();
            var normArtist = artistName.ToLowerInvariant();

            if (!artistsByName.TryGetValue(normArtist, out var artist))
            {
                artist = await db.CatalogArtists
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

                artistsByName.Add(normArtist, artist);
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
                var albumKey = (artist.Id, normAlbum);

                if (!albumsByArtistAndTitle.TryGetValue(albumKey, out album))
                {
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

                    albumsByArtistAndTitle.Add(albumKey, album);
                }
            }

            if (!tracksByCanonicalKey.TryGetValue(item.CanonicalKey, out var catalogTrack))
            {
                catalogTrack = await db.CatalogTrackItems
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

                tracksByCanonicalKey.Add(item.CanonicalKey, catalogTrack);
            }

            var sourceKey = (trackDto.Provider, trackDto.ExternalId);
            if (!sourcesByProviderAndId.TryGetValue(sourceKey, out var source))
            {
                source = await db.CatalogTrackSources
                    .FirstOrDefaultAsync(s => s.Provider == trackDto.Provider && s.ProviderTrackId == trackDto.ExternalId, ct);

                if (source is null)
                {
                    source = new CatalogTrackSource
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
                    };
                    db.CatalogTrackSources.Add(source);
                }
                else
                {
                    source.Track = catalogTrack;
                    source.TrustLevel = item.TrustLevel;
                    source.AuthenticityScore = item.AuthenticityScore;
                    source.PopularityScore = item.PopularityScore;
                    source.LastVerifiedAtUtc = nowUtc;
                }

                sourcesByProviderAndId.Add(sourceKey, source);
            }
        }

        await db.SaveChangesAsync(ct);
    }
}

internal static class CatalogArtistSearchFlow
{
    public static async Task<IReadOnlyList<ArtistCardDto>> StreamAsync(
        string query,
        Task<IReadOnlyList<ArtistCardDto>> localArtistsTask,
        Func<Task<IReadOnlyList<ArtistCardDto>>> externalArtistsFactory,
        Func<IReadOnlyList<ArtistCardDto>, Task> emit,
        ILogger logger,
        CancellationToken ct)
    {
        IReadOnlyList<ArtistCardDto> localArtists = [];
        try
        {
            localArtists = await localArtistsTask;
            if (localArtists.Count > 0)
                await emit(localArtists);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Perf.CatalogArtistSearch correlation_id={CorrelationId} outcome=local_failed error_type={ErrorType}",
                PerformanceCorrelation.CurrentId, ex.GetType().Name);
        }

        IReadOnlyList<ArtistCardDto> externalArtists = [];
        try
        {
            externalArtists = await externalArtistsFactory();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Perf.CatalogArtistSearch correlation_id={CorrelationId} outcome=external_failed error_type={ErrorType}",
                PerformanceCorrelation.CurrentId, ex.GetType().Name);
        }

        var merged = CatalogRepositoryService.MergeArtistSearchResults(
            query, localArtists, externalArtists, limit: 12);
        await emit(merged);
        return merged;
    }
}
