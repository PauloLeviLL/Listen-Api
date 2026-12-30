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
        var normalizedQuery = ArtistNameNormalizer.NormalizeKey(query);
        if (normalizedQuery.Length < 2 || limit <= 0)
            return [];

        var queryTokens = normalizedQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length >= 2)
            .Take(12)
            .ToArray();
        var queryPhrases = BuildQueryPhrases(queryTokens);
        var fuzzyPrefix = normalizedQuery.Length >= ArtistNameNormalizer.MinimumFuzzyLength
            ? normalizedQuery[..1]
            : string.Empty;
        var candidatePoolLimit = Math.Clamp(limit * 8, 32, 160);

        var matches = await db.CatalogArtists
            .AsNoTracking()
            .Where(artist => artist.SearchNormalizedName == normalizedQuery
                || artist.SearchNormalizedName.StartsWith(normalizedQuery)
                || artist.SearchNormalizedName.Contains(normalizedQuery)
                || queryPhrases.Contains(artist.SearchNormalizedName)
                || (fuzzyPrefix != string.Empty && artist.SearchNormalizedName.StartsWith(fuzzyPrefix)))
            .OrderByDescending(artist => artist.SearchNormalizedName == normalizedQuery)
            .ThenByDescending(artist => artist.SearchNormalizedName.StartsWith(normalizedQuery))
            .ThenByDescending(artist => artist.SearchNormalizedName.Contains(normalizedQuery))
            .ThenByDescending(artist => queryPhrases.Contains(artist.SearchNormalizedName))
            .ThenByDescending(artist => fuzzyPrefix != string.Empty && artist.SearchNormalizedName.StartsWith(fuzzyPrefix))
            .ThenBy(artist => artist.SearchNormalizedName)
            .ThenBy(artist => artist.Id)
            .Take(candidatePoolLimit)
            .Select(artist => new ArtistCardDto(
                $"catalog-artist-{artist.Id:N}",
                artist.Name,
                "Artista",
                artist.AvatarUrl ?? string.Empty))
            .ToListAsync(ct);

        return matches
            .Select(card => (Card: card, Relevance: GetArtistSearchRelevance(card.Name, query)))
            .Where(item => IsAcceptedArtistRelevance(item.Relevance))
            .OrderByDescending(item => item.Relevance)
            .ThenBy(item => item.Card.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Card.Id, StringComparer.Ordinal)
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

        var ranked = new List<(ArtistCardDto Card, int Relevance)>();
        var groups = localArtists.Select(card => (Card: card, IsLocal: true))
            .Concat(externalArtists.Select(card => (Card: card, IsLocal: false)))
            .Select(item => (item.Card, item.IsLocal, Relevance: GetArtistSearchRelevance(item.Card.Name, query)))
            .Where(item => IsAcceptedArtistRelevance(item.Relevance))
            .GroupBy(item => ArtistNameNormalizer.NormalizeKey(item.Card.Name), StringComparer.Ordinal);

        foreach (var group in groups)
            ranked.AddRange(MergeArtistGroup(group.ToList()));

        return ranked
            .OrderByDescending(item => item.Relevance)
            .ThenBy(item => item.Card.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Card.Id, StringComparer.Ordinal)
            .Take(limit)
            .Select(item => item.Card)
            .ToList();
    }

    internal static int GetArtistSearchRelevance(string artistName, string query)
    {
        var artist = ArtistNameNormalizer.NormalizeKey(artistName);
        var normalizedQuery = ArtistNameNormalizer.NormalizeKey(query);
        if (artist.Length < 2 || normalizedQuery.Length < 2)
            return 0;

        if (artist.Equals(normalizedQuery, StringComparison.Ordinal))
            return ExactArtistRelevance;
        if (artist.StartsWith(normalizedQuery, StringComparison.Ordinal))
            return PrefixArtistRelevance;
        if (artist.Contains(normalizedQuery, StringComparison.Ordinal))
            return ContainsArtistRelevance;
        if (ContainsPhrase(normalizedQuery, artist))
            return PhraseArtistRelevance;

        var queryTokens = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        var artistTokens = artist.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !ArtistNameStopWords.Contains(token))
            .ToArray();
        if (artistTokens.Length > 0 && artistTokens.All(queryTokens.Contains))
            return TokensArtistRelevance;

        if (ArtistNameNormalizer.IsFuzzyMatch(artist, normalizedQuery))
            return FuzzyArtistRelevance;

        return 0;
    }

    internal const int ExactArtistRelevance = 1000;
    internal const int PrefixArtistRelevance = 900;
    internal const int ContainsArtistRelevance = 800;
    internal const int PhraseArtistRelevance = 750;
    internal const int TokensArtistRelevance = 650;
    internal const int FuzzyArtistRelevance = 500;
    private const int MinimumArtistRelevance = TokensArtistRelevance;

    private static bool IsAcceptedArtistRelevance(int relevance) =>
        relevance >= MinimumArtistRelevance || relevance == FuzzyArtistRelevance;

    private enum ArtistSourceKind
    {
        Local,
        Deezer,
        Synthetic,
        External
    }

    private readonly record struct ArtistMergeEntry(
        ArtistCardDto Card,
        bool IsLocal,
        int Relevance,
        ArtistSourceKind Kind);

    private static IReadOnlyList<(ArtistCardDto Card, int Relevance)> MergeArtistGroup(
        IReadOnlyList<(ArtistCardDto Card, bool IsLocal, int Relevance)> group)
    {
        var identities = group
            .GroupBy(item => (Kind: ClassifyArtistSource(item.Card, item.IsLocal), item.Card.Id))
            .Select(identityGroup => CombineIdentity(
                identityGroup.Key.Kind,
                identityGroup.Key.Id,
                identityGroup.ToList()))
            .ToList();

        var results = new List<(ArtistCardDto Card, int Relevance)>();
        var locals = identities.Where(item => item.Kind == ArtistSourceKind.Local)
            .OrderBy(item => item.Card.Id, StringComparer.Ordinal)
            .ToList();
        var deezers = identities.Where(item => item.Kind == ArtistSourceKind.Deezer)
            .OrderBy(item => item.Card.Id, StringComparer.Ordinal)
            .ToList();
        var synthetics = identities.Where(item => item.Kind == ArtistSourceKind.Synthetic)
            .OrderBy(item => item.Card.Id, StringComparer.Ordinal)
            .ToList();
        var external = identities.Where(item => item.Kind == ArtistSourceKind.External)
            .OrderBy(item => item.Card.Id, StringComparer.Ordinal)
            .ToList();

        if (locals.Count > 0)
        {
            var hasSingleLocal = locals.Count == 1;
            var localBase = locals[0];
            var mergedEntries = new List<ArtistMergeEntry> { localBase };
            if (hasSingleLocal && deezers.Count == 1) mergedEntries.Add(deezers[0]);
            if (hasSingleLocal && synthetics.Count == 1) mergedEntries.Add(synthetics[0]);
            if (hasSingleLocal && external.Count == 1) mergedEntries.Add(external[0]);

            results.Add((BuildMergedCard(localBase.Card.Id, mergedEntries),
                mergedEntries.Max(item => item.Relevance)));
            AddSeparate(results, locals.Skip(1));
            if (deezers.Count != 1 || !hasSingleLocal) AddSeparate(results, deezers);
            if (synthetics.Count != 1 || !hasSingleLocal) AddSeparate(results, synthetics);
            if (external.Count != 1 || !hasSingleLocal) AddSeparate(results, external);
            return results;
        }

        if (deezers.Count > 0)
        {
            var deezerBase = deezers[0];
            var mergedEntries = new List<ArtistMergeEntry> { deezerBase };
            if (synthetics.Count == 1) mergedEntries.Add(synthetics[0]);

            results.Add((BuildMergedCard(deezerBase.Card.Id, mergedEntries),
                mergedEntries.Max(item => item.Relevance)));
            AddSeparate(results, deezers.Skip(1));
            if (synthetics.Count != 1) AddSeparate(results, synthetics);
            AddSeparate(results, external);
            return results;
        }

        AddSeparate(results, synthetics);
        AddSeparate(results, external);
        return results;
    }

    private static void AddSeparate(
        List<(ArtistCardDto Card, int Relevance)> results,
        IEnumerable<ArtistMergeEntry> entries)
    {
        foreach (var entry in entries)
            results.Add((entry.Card, entry.Relevance));
    }

    private static ArtistMergeEntry CombineIdentity(
        ArtistSourceKind kind,
        string id,
        IReadOnlyList<(ArtistCardDto Card, bool IsLocal, int Relevance)> entries)
    {
        var mergeEntries = entries
            .Select(item => new ArtistMergeEntry(item.Card, item.IsLocal, item.Relevance, kind))
            .ToList();
        return new ArtistMergeEntry(
            BuildMergedCard(id, mergeEntries),
            kind == ArtistSourceKind.Local,
            entries.Max(item => item.Relevance),
            kind);
    }

    private static ArtistCardDto BuildMergedCard(string id, IReadOnlyList<ArtistMergeEntry> entries)
    {
        var name = entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Card.Name))
            .OrderByDescending(entry => entry.Card.Name.Length)
            .ThenBy(entry => entry.IsLocal ? 0 : 1)
            .ThenBy(entry => entry.Card.Name, StringComparer.Ordinal)
            .ThenBy(entry => entry.Card.Id, StringComparer.Ordinal)
            .Select(entry => entry.Card.Name)
            .FirstOrDefault() ?? entries[0].Card.Name;

        var avatar = entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Card.AvatarUrl))
            .OrderBy(entry => GetAvatarPriority(entry.Card, entry.IsLocal))
            .ThenBy(entry => entry.Card.Id, StringComparer.Ordinal)
            .ThenBy(entry => entry.Card.AvatarUrl, StringComparer.Ordinal)
            .Select(entry => entry.Card.AvatarUrl)
            .FirstOrDefault() ?? string.Empty;

        var subtitle = entries
            .Select(entry => entry.Card.Subtitle)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .OrderByDescending(value => value.Length)
            .ThenBy(value => value, StringComparer.Ordinal)
            .FirstOrDefault() ?? "Artista";

        return new ArtistCardDto(id, name, subtitle, avatar);
    }

    private static int GetAvatarPriority(ArtistCardDto card, bool isLocal)
    {
        if (isLocal)
            return 3;

        return ClassifyArtistSource(card, false) switch
        {
            ArtistSourceKind.Deezer => 0,
            ArtistSourceKind.Synthetic => 1,
            _ => 2
        };
    }

    private static ArtistSourceKind ClassifyArtistSource(ArtistCardDto card, bool isLocal)
    {
        if (isLocal)
            return ArtistSourceKind.Local;

        var id = card.Id ?? string.Empty;
        if (id.StartsWith("deezer-artist-", StringComparison.OrdinalIgnoreCase))
            return ArtistSourceKind.Deezer;
        if (id.StartsWith("artist-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("related-", StringComparison.OrdinalIgnoreCase))
            return ArtistSourceKind.Synthetic;
        return ArtistSourceKind.External;
    }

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

    private static readonly HashSet<string> ArtistNameStopWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "and", "of", "da", "de", "do", "das", "dos", "e"
    };

    private static bool ContainsPhrase(string text, string phrase) =>
        text.Equals(phrase, StringComparison.Ordinal)
        || text.StartsWith(phrase + " ", StringComparison.Ordinal)
        || text.EndsWith(" " + phrase, StringComparison.Ordinal)
        || text.Contains(" " + phrase + " ", StringComparison.Ordinal);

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

        if (terms.Length == 0 || limit <= 0)
            return [];

        var normalizedQuery = (query ?? string.Empty).ToLowerInvariant().Trim();
        var candidatePoolLimit = Math.Clamp(limit * 8, 48, 200);
        var sourceQuery = BuildPlayableCachedSourcesQuery(
            terms,
            normalizedQuery,
            candidatePoolLimit,
            useNpgsqlILike: db.Database.IsNpgsql());

        var rows = await sourceQuery
            .Select(s => new
            {
                s.Provider,
                s.ProviderTrackId,
                s.Track.Title,
                ArtistName = s.Track.Artist.Name,
                AlbumTitle = s.Track.Album == null ? string.Empty : s.Track.Album.Title,
                s.Track.DurationSeconds,
                CoverUrl = s.Track.CoverUrl ?? string.Empty,
                s.TrustLevel,
                s.AuthenticityScore,
                s.PopularityScore,
                s.Track.CanonicalKey,
                s.ChannelId,
                s.ChannelTitle
            })
            .ToListAsync(ct);

        var matched = new List<RankedCandidate>(rows.Count);
        foreach (var row in rows)
        {
            if (!CatalogPlaybackReference.HasPlayableYouTubeReference(row.Provider, row.ProviderTrackId))
                continue;

            var cleanId = CatalogPlaybackReference.NormalizeExternalId(row.ProviderTrackId);
            var streamUrl = CatalogPlaybackReference.BuildCatalogStreamUrl(baseUrl, row.Provider, cleanId);
            if (string.IsNullOrEmpty(streamUrl))
                continue;

            matched.Add(new RankedCandidate(
                new YouTubeCatalogTrack(
                    CatalogPlaybackReference.YouTubeProviderName,
                    cleanId,
                    row.Title,
                    row.ArtistName,
                    row.AlbumTitle,
                    row.DurationSeconds,
                    row.CoverUrl,
                    streamUrl),
                row.TrustLevel,
                row.AuthenticityScore,
                row.PopularityScore,
                row.CanonicalKey,
                row.ChannelId,
                row.ChannelTitle));
        }

        return rankingService.RankCatalogCandidates(matched, normalizedQuery).Take(limit).ToList();
    }

    private static string EscapeLikePattern(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    internal IQueryable<CatalogTrackSource> BuildPlayableCachedSourcesQuery(
        string[] terms,
        string normalizedQuery,
        int candidatePoolLimit,
        bool useNpgsqlILike)
    {
        var queryable = db.CatalogTrackSources
            .AsNoTracking()
            .Where(s => s.TrustLevel != OfficialTrustLevel.Rejected
                && s.Provider.Trim().ToLower() == CatalogPlaybackReference.YouTubeProviderName
                && Regex.IsMatch(s.ProviderTrackId.Trim(), CatalogPlaybackReference.YouTubeVideoIdPattern));

        if (useNpgsqlILike)
        {
            var escapedTerms = terms.Select(EscapeLikePattern).ToArray();
            foreach (var term in escapedTerms)
            {
                queryable = queryable.Where(s =>
                    EF.Functions.ILike(s.Track.Title, $"%{term}%", "\\")
                    || EF.Functions.ILike(s.Track.Artist.Name, $"%{term}%", "\\")
                    || (s.Track.Album != null && EF.Functions.ILike(s.Track.Album.Title, $"%{term}%", "\\")));
            }

            var escapedQuery = EscapeLikePattern(normalizedQuery);
            IOrderedQueryable<CatalogTrackSource> orderedNpgsql = queryable
                .OrderByDescending(s => EF.Functions.ILike(s.Track.Title, escapedQuery, "\\"))
                .ThenByDescending(s => EF.Functions.ILike(s.Track.Artist.Name, escapedQuery, "\\"))
                .ThenByDescending(s => EF.Functions.ILike(s.Track.Title, $"{escapedQuery}%", "\\"))
                .ThenByDescending(s => EF.Functions.ILike(s.Track.Artist.Name, $"{escapedQuery}%", "\\"));

            foreach (var escapedTerm in escapedTerms)
            {
                orderedNpgsql = orderedNpgsql
                    .ThenByDescending(s => EF.Functions.ILike(s.Track.Title, $"%{escapedTerm}%", "\\"))
                    .ThenByDescending(s => EF.Functions.ILike(s.Track.Artist.Name, $"%{escapedTerm}%", "\\"))
                    .ThenByDescending(s => s.Track.Album != null
                        && EF.Functions.ILike(s.Track.Album.Title, $"%{escapedTerm}%", "\\"));
            }

            return orderedNpgsql
                .ThenByDescending(s => s.AuthenticityScore)
                .ThenByDescending(s => s.PopularityScore)
                .Take(candidatePoolLimit);
        }

        // Fallback exclusivo para providers de teste não-Npgsql (ex.: EF Core InMemory), sem materializar a tabela.
        foreach (var rawTerm in terms)
        {
            var term = rawTerm;
            queryable = queryable.Where(s =>
                s.Track.Title.ToLower().Contains(term)
                || s.Track.Artist.Name.ToLower().Contains(term)
                || (s.Track.Album != null && s.Track.Album.Title.ToLower().Contains(term)));
        }

        IOrderedQueryable<CatalogTrackSource> orderedFallback = queryable
            .OrderByDescending(s => s.Track.Title.ToLower() == normalizedQuery)
            .ThenByDescending(s => s.Track.Artist.Name.ToLower() == normalizedQuery)
            .ThenByDescending(s => s.Track.Title.ToLower().StartsWith(normalizedQuery))
            .ThenByDescending(s => s.Track.Artist.Name.ToLower().StartsWith(normalizedQuery));

        foreach (var rawTerm in terms)
        {
            var term = rawTerm;
            orderedFallback = orderedFallback
                .ThenByDescending(s => s.Track.Title.ToLower().Contains(term))
                .ThenByDescending(s => s.Track.Artist.Name.ToLower().Contains(term))
                .ThenByDescending(s => s.Track.Album != null && s.Track.Album.Title.ToLower().Contains(term));
        }

        return orderedFallback
            .ThenByDescending(s => s.AuthenticityScore)
            .ThenByDescending(s => s.PopularityScore)
            .Take(candidatePoolLimit);
    }

    public async Task PersistRankedCandidatesAsync(
        IEnumerable<RankedCandidate> rankedCandidates,
        CancellationToken ct = default)
    {
        var seenSources = new HashSet<(string Provider, string ExternalId)>();
        var list = rankedCandidates
            .Take(30)
            .Where(candidate => !string.IsNullOrWhiteSpace(CatalogPlaybackReference.NormalizeProvider(candidate.Track.Provider))
                && !string.IsNullOrWhiteSpace(CatalogPlaybackReference.NormalizeExternalId(candidate.Track.ExternalId))
                && !string.IsNullOrWhiteSpace(candidate.Track.Title))
            .Where(candidate => seenSources.Add((
                CatalogPlaybackReference.NormalizeProvider(candidate.Track.Provider),
                CatalogPlaybackReference.NormalizeExternalId(candidate.Track.ExternalId))))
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

    private readonly record struct PreparedPersistCandidate(
        RankedCandidate Item,
        string NormalizedProvider,
        string NormalizedExternalId,
        string ArtistName,
        string NormArtist,
        string SearchNormArtist,
        string? AlbumTitle,
        string? NormAlbum,
        string ExpectedCanonicalKey,
        string RequestedCanonicalKey,
        string? LegacyKey);

    private async Task PersistBatchCoreAsync(IReadOnlyList<RankedCandidate> list, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;

        // 1. Preparação e normalização em memória (0 consultas ao banco).
        var prepared = new List<PreparedPersistCandidate>(list.Count);
        var artistNamesSet = new HashSet<string>(StringComparer.Ordinal);
        var albumTitlesSet = new HashSet<string>(StringComparer.Ordinal);
        var trackKeysSet = new HashSet<string>(StringComparer.Ordinal);
        var providersSet = new HashSet<string>(StringComparer.Ordinal);
        var externalIdsSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in list)
        {
            ct.ThrowIfCancellationRequested();

            var trackDto = item.Track;
            var normalizedProvider = CatalogPlaybackReference.NormalizeProvider(trackDto.Provider);
            var normalizedExternalId = CatalogPlaybackReference.NormalizeExternalId(trackDto.ExternalId);
            if (string.IsNullOrEmpty(normalizedProvider)
                || string.IsNullOrEmpty(normalizedExternalId)
                || string.IsNullOrWhiteSpace(trackDto.Title))
                continue;

            var artistName = string.IsNullOrWhiteSpace(trackDto.Artist) ? "Artista" : trackDto.Artist.Trim();
            var normArtist = artistName.ToLowerInvariant();
            var searchNormArtist = ArtistNameNormalizer.NormalizeKey(artistName);

            string? albumTitle = null;
            string? normAlbum = null;
            if (!string.IsNullOrWhiteSpace(trackDto.Album)
                && !trackDto.Album.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
            {
                albumTitle = trackDto.Album.Trim();
                normAlbum = albumTitle.ToLowerInvariant();
                albumTitlesSet.Add(normAlbum);
            }

            var expectedCanonicalKey = YouTubeProvider.BuildCanonicalTrackKey(artistName, trackDto.Title);
            var requestedCanonicalKey = string.IsNullOrWhiteSpace(item.CanonicalKey)
                ? expectedCanonicalKey
                : item.CanonicalKey;
            var legacyKey = YouTubeProvider.BuildLegacyCanonicalTrackKey(artistName, trackDto.Title);
            if (string.IsNullOrWhiteSpace(legacyKey)
                || string.Equals(legacyKey, requestedCanonicalKey, StringComparison.Ordinal)
                || string.Equals(legacyKey, expectedCanonicalKey, StringComparison.Ordinal))
            {
                legacyKey = null;
            }

            artistNamesSet.Add(normArtist);
            trackKeysSet.Add(expectedCanonicalKey);
            trackKeysSet.Add(requestedCanonicalKey);
            if (legacyKey is not null)
                trackKeysSet.Add(legacyKey);
            providersSet.Add(normalizedProvider);
            externalIdsSet.Add(normalizedExternalId);

            prepared.Add(new PreparedPersistCandidate(
                item,
                normalizedProvider,
                normalizedExternalId,
                artistName,
                normArtist,
                searchNormArtist,
                albumTitle,
                normAlbum,
                expectedCanonicalKey,
                requestedCanonicalKey,
                legacyKey));
        }

        if (prepared.Count == 0)
            return;

        // 2. Pré-carregamento em lote (número fixo de consultas, independente de list.Count).
        var artistNames = artistNamesSet.ToArray();
        var existingArtists = await db.CatalogArtists
            .Where(a => artistNames.Contains(a.NormalizedName))
            .ToListAsync(ct);

        var artistsByName = new Dictionary<string, CatalogArtist>(existingArtists.Count, StringComparer.Ordinal);
        foreach (var existingArtist in existingArtists)
            artistsByName.TryAdd(existingArtist.NormalizedName, existingArtist);

        var albumsByArtistAndTitle = new Dictionary<(Guid ArtistId, string NormalizedTitle), CatalogAlbum>();
        if (existingArtists.Count > 0 && albumTitlesSet.Count > 0)
        {
            var existingArtistIds = existingArtists.Select(a => a.Id).Distinct().ToArray();
            var albumNormTitles = albumTitlesSet.ToArray();
            var existingAlbums = await db.CatalogAlbums
                .Where(al => existingArtistIds.Contains(al.ArtistId) && albumNormTitles.Contains(al.NormalizedTitle))
                .ToListAsync(ct);

            foreach (var existingAlbum in existingAlbums)
                albumsByArtistAndTitle.TryAdd((existingAlbum.ArtistId, existingAlbum.NormalizedTitle), existingAlbum);
        }

        var trackKeys = trackKeysSet.ToArray();
        var existingTracks = await db.CatalogTrackItems
            .Include(t => t.Artist)
            .Where(t => trackKeys.Contains(t.CanonicalKey))
            .ToListAsync(ct);

        var existingTracksByKey = new Dictionary<string, CatalogTrackItem>(existingTracks.Count, StringComparer.Ordinal);
        foreach (var existingTrack in existingTracks)
            existingTracksByKey.TryAdd(existingTrack.CanonicalKey, existingTrack);

        var providers = providersSet.ToArray();
        var externalIds = externalIdsSet.ToArray();
        var existingSources = await db.CatalogTrackSources
            .Where(s => providers.Contains(s.Provider.Trim().ToLower())
                        && externalIds.Contains(s.ProviderTrackId.Trim()))
            .ToListAsync(ct);

        var existingSourcesByKey = existingSources
            .GroupBy(s => (
                Provider: CatalogPlaybackReference.NormalizeProvider(s.Provider),
                ExternalId: CatalogPlaybackReference.NormalizeExternalId(s.ProviderTrackId)))
            .ToDictionary(
                g => g.Key,
                g => g
                    .OrderByDescending(s => s.Provider == g.Key.Provider
                        && s.ProviderTrackId == g.Key.ExternalId)
                    .ThenBy(s => s.Provider)
                    .ThenBy(s => s.ProviderTrackId)
                    .ThenBy(s => s.Id)
                    .ToList());

        var tracksByCanonicalKey = new Dictionary<string, CatalogTrackItem>(StringComparer.Ordinal);
        var sourcesByProviderAndId = new Dictionary<(string Provider, string ExternalId), CatalogTrackSource>();

        // 3. Resolução e merge inteiramente em memória (0 consultas dentro do loop).
        foreach (var p in prepared)
        {
            var item = p.Item;
            var trackDto = item.Track;

            if (!artistsByName.TryGetValue(p.NormArtist, out var artist))
            {
                artist = new CatalogArtist
                {
                    Name = p.ArtistName,
                    NormalizedName = p.NormArtist,
                    SearchNormalizedName = p.SearchNormArtist,
                    OfficialChannelId = string.IsNullOrWhiteSpace(item.ChannelId) ? null : item.ChannelId,
                    AvatarUrl = string.IsNullOrWhiteSpace(trackDto.ArtworkUrl) ? null : trackDto.ArtworkUrl,
                    Verified = item.TrustLevel == OfficialTrustLevel.ConfirmedOfficial,
                    UpdatedAtUtc = nowUtc
                };
                db.CatalogArtists.Add(artist);
                artistsByName.Add(p.NormArtist, artist);
            }
            else
            {
                if (item.TrustLevel == OfficialTrustLevel.ConfirmedOfficial)
                    artist.Verified = true;
                if (string.IsNullOrWhiteSpace(artist.OfficialChannelId) && !string.IsNullOrWhiteSpace(item.ChannelId))
                    artist.OfficialChannelId = item.ChannelId;
                if (string.IsNullOrWhiteSpace(artist.AvatarUrl) && !string.IsNullOrWhiteSpace(trackDto.ArtworkUrl))
                    artist.AvatarUrl = trackDto.ArtworkUrl;
                if (!string.Equals(artist.SearchNormalizedName, p.SearchNormArtist, StringComparison.Ordinal))
                    artist.SearchNormalizedName = p.SearchNormArtist;
                artist.UpdatedAtUtc = nowUtc;
            }

            CatalogAlbum? album = null;
            if (p.AlbumTitle is not null && p.NormAlbum is not null)
            {
                var albumKey = (artist.Id, p.NormAlbum);
                if (!albumsByArtistAndTitle.TryGetValue(albumKey, out album))
                {
                    album = new CatalogAlbum
                    {
                        Artist = artist,
                        Title = p.AlbumTitle,
                        NormalizedTitle = p.NormAlbum,
                        CoverUrl = string.IsNullOrWhiteSpace(trackDto.ArtworkUrl) ? null : trackDto.ArtworkUrl,
                        UpdatedAtUtc = nowUtc
                    };
                    db.CatalogAlbums.Add(album);
                    albumsByArtistAndTitle.Add(albumKey, album);
                }
            }

            var hasRequestedTrack = tracksByCanonicalKey.TryGetValue(p.RequestedCanonicalKey, out var catalogTrack);
            if (!hasRequestedTrack
                && !string.Equals(p.ExpectedCanonicalKey, p.RequestedCanonicalKey, StringComparison.Ordinal))
            {
                catalogTrack = tracksByCanonicalKey.GetValueOrDefault(p.ExpectedCanonicalKey);
            }

            if (catalogTrack is null)
            {
                if (!string.Equals(p.RequestedCanonicalKey, p.ExpectedCanonicalKey, StringComparison.Ordinal)
                    && existingTracksByKey.TryGetValue(p.RequestedCanonicalKey, out var requestedCandidate)
                    && YouTubeProvider.MatchesCanonicalTrackKey(
                        requestedCandidate.Artist.Name,
                        requestedCandidate.Title,
                        p.ExpectedCanonicalKey))
                {
                    catalogTrack = requestedCandidate;
                }

                if (catalogTrack is null)
                {
                    existingTracksByKey.TryGetValue(p.ExpectedCanonicalKey, out catalogTrack);
                }

                if (catalogTrack is null
                    && p.LegacyKey is not null
                    && existingTracksByKey.TryGetValue(p.LegacyKey, out var legacyCandidate)
                    && YouTubeProvider.MatchesCanonicalTrackKey(
                        legacyCandidate.Artist.Name,
                        legacyCandidate.Title,
                        p.ExpectedCanonicalKey))
                {
                    catalogTrack = legacyCandidate;
                }

                if (catalogTrack is null)
                {
                    catalogTrack = new CatalogTrackItem
                    {
                        Artist = artist,
                        Album = album,
                        Title = trackDto.Title.Trim(),
                        CanonicalKey = p.ExpectedCanonicalKey,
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

                tracksByCanonicalKey.TryAdd(p.RequestedCanonicalKey, catalogTrack);
                tracksByCanonicalKey.TryAdd(p.ExpectedCanonicalKey, catalogTrack);
            }

            var sourceKey = (p.NormalizedProvider, p.NormalizedExternalId);
            if (!sourcesByProviderAndId.TryGetValue(sourceKey, out var source))
            {
                var equivalentSources = existingSourcesByKey.GetValueOrDefault(sourceKey);
                source = equivalentSources?.FirstOrDefault();

                if (source is null)
                {
                    source = new CatalogTrackSource
                    {
                        Track = catalogTrack,
                        Provider = p.NormalizedProvider,
                        ProviderTrackId = p.NormalizedExternalId,
                        ChannelId = item.ChannelId,
                        ChannelTitle = string.IsNullOrWhiteSpace(item.ChannelTitle) ? p.ArtistName : item.ChannelTitle,
                        TrustLevel = item.TrustLevel,
                        AuthenticityScore = item.AuthenticityScore,
                        PopularityScore = item.PopularityScore,
                        LastVerifiedAtUtc = nowUtc
                    };
                    db.CatalogTrackSources.Add(source);
                }
                else
                {
                    var mergeDuplicates = equivalentSources!
                        .Skip(1)
                        .Where(duplicate => duplicate.TrackId == catalogTrack.Id)
                        .ToList();

                    foreach (var duplicate in mergeDuplicates)
                        MergeSourceMetadata(source, duplicate);

                    source.Track = catalogTrack;
                    source.Provider = p.NormalizedProvider;
                    source.ProviderTrackId = p.NormalizedExternalId;
                    if (mergeDuplicates.Count > 0)
                    {
                        source.TrustLevel = (OfficialTrustLevel)Math.Max((int)source.TrustLevel, (int)item.TrustLevel);
                        source.AuthenticityScore = Math.Max(source.AuthenticityScore, item.AuthenticityScore);
                        source.PopularityScore = Math.Max(source.PopularityScore, item.PopularityScore);
                    }
                    else
                    {
                        source.TrustLevel = item.TrustLevel;
                        source.AuthenticityScore = item.AuthenticityScore;
                        source.PopularityScore = item.PopularityScore;
                    }
                    if (source.LastVerifiedAtUtc < nowUtc)
                        source.LastVerifiedAtUtc = nowUtc;

                    foreach (var duplicate in mergeDuplicates)
                        db.CatalogTrackSources.Remove(duplicate);
                }

                sourcesByProviderAndId.Add(sourceKey, source);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static void MergeSourceMetadata(CatalogTrackSource target, CatalogTrackSource duplicate)
    {
        if (duplicate.TrustLevel > target.TrustLevel)
            target.TrustLevel = duplicate.TrustLevel;
        if (duplicate.AuthenticityScore > target.AuthenticityScore)
            target.AuthenticityScore = duplicate.AuthenticityScore;
        if (duplicate.PopularityScore > target.PopularityScore)
            target.PopularityScore = duplicate.PopularityScore;
        if (string.IsNullOrWhiteSpace(target.ChannelId) && !string.IsNullOrWhiteSpace(duplicate.ChannelId))
            target.ChannelId = duplicate.ChannelId;
        if (string.IsNullOrWhiteSpace(target.ChannelTitle) && !string.IsNullOrWhiteSpace(duplicate.ChannelTitle))
            target.ChannelTitle = duplicate.ChannelTitle;
        if (duplicate.LastVerifiedAtUtc > target.LastVerifiedAtUtc)
            target.LastVerifiedAtUtc = duplicate.LastVerifiedAtUtc;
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

    public static async Task<IReadOnlyList<ArtistCardDto>> StreamProgressiveAsync(
        string query,
        Task<IReadOnlyList<ArtistCardDto>> localArtistsTask,
        Func<Task<IReadOnlyList<ArtistCardDto>>> independentExternalFactory,
        Func<Task<IReadOnlyList<ArtistCardDto>>> trackDependentExternalFactory,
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

        var independentArtists = await AwaitExternalArtistsAsync(
            independentExternalFactory, "external_failed", logger, ct);
        var afterIndependent = CatalogRepositoryService.MergeArtistSearchResults(
            query, localArtists, independentArtists, limit: 12);
        var independentEmitted = false;
        if (independentArtists.Count > 0)
        {
            await emit(afterIndependent);
            independentEmitted = true;
        }

        var trackArtists = await AwaitExternalArtistsAsync(
            trackDependentExternalFactory, "track_external_failed", logger, ct);
        var merged = CatalogRepositoryService.MergeArtistSearchResults(
            query, localArtists, independentArtists.Concat(trackArtists), limit: 12);
        if (!independentEmitted || trackArtists.Count > 0)
            await emit(merged);
        return merged;
    }

    private static async Task<IReadOnlyList<ArtistCardDto>> AwaitExternalArtistsAsync(
        Func<Task<IReadOnlyList<ArtistCardDto>>> factory,
        string outcome,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            return await factory();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Perf.CatalogArtistSearch correlation_id={CorrelationId} outcome={Outcome} error_type={ErrorType}",
                PerformanceCorrelation.CurrentId, outcome, ex.GetType().Name);
            return [];
        }
    }
}
