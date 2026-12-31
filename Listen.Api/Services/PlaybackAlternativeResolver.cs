using System.Collections.Concurrent;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Services;

/// <summary>
/// Resolves alternative YouTube embed candidates on demand after the primary candidate
/// fails definitively in the client player. Never called from the normal <c>/resolve</c> path.
/// </summary>
public sealed class PlaybackAlternativeResolver
{
    public const int MaxMetadataLength = 200;
    public const int MaxAlreadyTriedIds = 50;
    private const int OnDemandSearchLimit = 18;
    public static readonly TimeSpan DefaultSearchTimeout = TimeSpan.FromSeconds(10);

    private readonly PlaybackEmbedCandidateCache _candidateCache;
    private readonly Func<string, string, int, CancellationToken, Task<IReadOnlyList<YouTubeSearchCandidate>>> _search;
    private readonly TimeSpan _searchTimeout;
    private readonly ILogger<PlaybackAlternativeResolver>? _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<YouTubeSearchCandidate>>>> _inFlightSearches =
        new(StringComparer.Ordinal);

    public PlaybackAlternativeResolver(
        YouTubeProvider youtube,
        PlaybackEmbedCandidateCache candidateCache,
        ILogger<PlaybackAlternativeResolver>? logger = null)
        : this(
            candidateCache,
            (query, baseUrl, limit, ct) => youtube.SearchDetailedAsync(query, baseUrl, limit: limit, officialOnly: true, ct),
            logger,
            DefaultSearchTimeout)
    {
    }

    internal PlaybackAlternativeResolver(
        PlaybackEmbedCandidateCache candidateCache,
        Func<string, string, int, CancellationToken, Task<IReadOnlyList<YouTubeSearchCandidate>>> search,
        ILogger<PlaybackAlternativeResolver>? logger = null,
        TimeSpan? searchTimeout = null)
    {
        _candidateCache = candidateCache;
        _search = search;
        _logger = logger;
        _searchTimeout = searchTimeout is { } t && t > TimeSpan.Zero ? t : DefaultSearchTimeout;
    }

    public static string? ValidateRequest(PlaybackResolveAlternativesRequest request)
    {
        if (request.Title is { } title && title.Trim().Length > MaxMetadataLength)
            return $"Title excede o limite máximo de {MaxMetadataLength} caracteres.";
        if (request.Artist is { } artist && artist.Trim().Length > MaxMetadataLength)
            return $"Artist excede o limite máximo de {MaxMetadataLength} caracteres.";
        if (request.Album is { } album && album.Trim().Length > MaxMetadataLength)
            return $"Album excede o limite máximo de {MaxMetadataLength} caracteres.";
        if (request.VideoIdsAlreadyTried is { Count: > MaxAlreadyTriedIds })
            return $"VideoIdsAlreadyTried excede o limite máximo de {MaxAlreadyTriedIds} itens.";
        return null;
    }

    public async Task<PlaybackResolveAlternativesResponse> ResolveAsync(
        PlaybackResolveAlternativesRequest request,
        string baseUrl,
        CancellationToken ct = default)
    {
        var provider = (request.Provider ?? string.Empty).Trim();
        var externalId = (request.ExternalId ?? string.Empty).Trim();

        var primaryVideoId = PlaybackResolutionEndpoints.ExtractYouTubeVideoId(provider, externalId);
        if (string.IsNullOrEmpty(primaryVideoId))
        {
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        var excludedIds = BuildExclusionSet(primaryVideoId, request.VideoIdsAlreadyTried);
        var title = request.Title?.Trim();
        var artist = request.Artist?.Trim();
        var durationSeconds = request.DurationSeconds is { } d && d > 0 ? (int)Math.Round(d) : 0;

        // 1. Check shared C2 cache first (no external call on hit).
        var cached = _candidateCache.GetAlternatives(
            primaryVideoId,
            title,
            artist,
            request.DurationSeconds);

        var filteredCached = FilterAndRank(cached, excludedIds);
        if (filteredCached.Count > 0)
        {
            return new PlaybackResolveAlternativesResponse(provider, externalId, filteredCached);
        }

        // 2. Without title and artist, avoid running a blind external search.
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        var identityKey = PlaybackEmbedCandidateCache.BuildIdentityKey(artist, title);
        if (string.IsNullOrWhiteSpace(identityKey))
        {
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        // 3. Single-flight on-demand external search for this musical identity.
        IReadOnlyList<YouTubeSearchCandidate> searchResults;
        try
        {
            var query = $"{artist} {title}";
            searchResults = await RunSingleFlightSearchAsync(identityKey, query, baseUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                "On-demand embed alternative search failed. identity={IdentityKey} error_type={ErrorType}",
                identityKey,
                ex.GetType().Name);
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        // 4. Re-check cache first (populated by SearchDetailedCoreAsync before dedup on real YouTubeProvider).
        var afterSearchCached = _candidateCache.GetAlternatives(
            primaryVideoId,
            title,
            artist,
            request.DurationSeconds);

        var fromCache = FilterAndRank(afterSearchCached, excludedIds);
        if (fromCache.Count > 0)
        {
            return new PlaybackResolveAlternativesResponse(provider, externalId, fromCache);
        }

        // 5. Validate direct search results strictly against the requested recording identity.
        var compatible = new List<YouTubeSearchCandidate>();
        var seenVideoIds = new HashSet<string>(excludedIds, StringComparer.Ordinal);

        foreach (var candidate in searchResults)
        {
            var track = candidate?.Track;
            if (track is null || !CatalogPlaybackReference.HasPlayableYouTubeReference(track))
                continue;

            var videoId = CatalogPlaybackReference.NormalizeExternalId(track.ExternalId);
            if (!seenVideoIds.Add(videoId))
                continue;

            if (TrackRankingService.ContainsRejectedKeyword(track.Title, candidate!.ChannelTitle))
                continue;

            if (!PlaybackEmbedCandidateCache.AreCompatibleRecordings(
                referenceTitle: title,
                referenceArtist: artist,
                referenceDurationSeconds: durationSeconds,
                candidateTitle: track.Title,
                candidateArtist: track.Artist,
                candidateDurationSeconds: track.DurationSeconds))
            {
                continue;
            }

            compatible.Add(candidate);
            if (compatible.Count >= PlaybackEmbedCandidateCache.MaxAlternatives)
                break;
        }

        if (compatible.Count == 0)
        {
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        // Feed the shared C2 cache with the primary anchor + validated compatible alternatives.
        var seedCandidate = new YouTubeSearchCandidate(
            Track: new YouTubeCatalogTrack(
                Provider: CatalogPlaybackReference.YouTubeProviderName,
                ExternalId: primaryVideoId,
                Title: title,
                Artist: artist,
                Album: request.Album?.Trim() ?? string.Empty,
                DurationSeconds: durationSeconds,
                ArtworkUrl: string.Empty,
                StreamUrl: string.Empty),
            ChannelId: string.Empty,
            ChannelTitle: artist,
            Description: string.Empty,
            ViewCount: 0);

        _candidateCache.StoreCandidates([seedCandidate, .. compatible]);

        var responseCandidates = compatible
            .Select((c, index) => new PlaybackEmbedCandidateDto(
                VideoId: CatalogPlaybackReference.NormalizeExternalId(c.Track.ExternalId),
                Rank: index + 1,
                Embeddable: null))
            .ToList();

        return new PlaybackResolveAlternativesResponse(provider, externalId, responseCandidates);
    }

    internal Task? GetInFlightTaskForTest(string artist, string title)
    {
        var key = PlaybackEmbedCandidateCache.BuildIdentityKey(artist, title);
        return _inFlightSearches.TryGetValue(key, out var lazy) && lazy.IsValueCreated ? lazy.Value : null;
    }

    private async Task<IReadOnlyList<YouTubeSearchCandidate>> RunSingleFlightSearchAsync(
        string identityKey,
        string query,
        string baseUrl,
        CancellationToken ct)
    {
        while (true)
        {
            Lazy<Task<IReadOnlyList<YouTubeSearchCandidate>>>? self = null;
            var candidate = new Lazy<Task<IReadOnlyList<YouTubeSearchCandidate>>>(
                async () =>
                {
                    using var sharedCts = new CancellationTokenSource(_searchTimeout);
                    try
                    {
                        return await _search(query, baseUrl, OnDemandSearchLimit, sharedCts.Token);
                    }
                    finally
                    {
                        _inFlightSearches.TryRemove(
                            new KeyValuePair<string, Lazy<Task<IReadOnlyList<YouTubeSearchCandidate>>>>(identityKey, self!));
                    }
                },
                LazyThreadSafetyMode.ExecutionAndPublication);
            self = candidate;

            var lazy = _inFlightSearches.GetOrAdd(identityKey, candidate);
            if (!ReferenceEquals(lazy, candidate) && lazy.IsValueCreated && lazy.Value.IsCompleted)
            {
                _inFlightSearches.TryRemove(
                    new KeyValuePair<string, Lazy<Task<IReadOnlyList<YouTubeSearchCandidate>>>>(identityKey, lazy));
                continue;
            }

            return await lazy.Value.WaitAsync(ct);
        }
    }

    private static HashSet<string> BuildExclusionSet(
        string primaryVideoId,
        IReadOnlyList<string>? alreadyTried)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal) { primaryVideoId };
        if (alreadyTried is null)
            return excluded;

        var processed = 0;
        foreach (var raw in alreadyTried)
        {
            if (processed >= MaxAlreadyTriedIds)
                break;
            processed++;

            var trimmed = raw?.Trim();
            if (!string.IsNullOrEmpty(trimmed) &&
                CatalogPlaybackReference.HasPlayableYouTubeReference(CatalogPlaybackReference.YouTubeProviderName, trimmed))
            {
                excluded.Add(trimmed);
            }
        }

        return excluded;
    }

    private static List<PlaybackEmbedCandidateDto> FilterAndRank(
        IReadOnlyList<PlaybackEmbedCandidateDto> candidates,
        HashSet<string> excludedIds)
    {
        if (candidates.Count == 0)
            return [];

        var seen = new HashSet<string>(excludedIds, StringComparer.Ordinal);
        var result = new List<PlaybackEmbedCandidateDto>();

        foreach (var candidate in candidates)
        {
            var videoId = candidate.VideoId?.Trim();
            if (string.IsNullOrEmpty(videoId) || !seen.Add(videoId))
                continue;

            result.Add(new PlaybackEmbedCandidateDto(
                VideoId: videoId,
                Rank: result.Count + 1,
                Embeddable: candidate.Embeddable));

            if (result.Count >= PlaybackEmbedCandidateCache.MaxAlternatives)
                break;
        }

        return result;
    }
}
