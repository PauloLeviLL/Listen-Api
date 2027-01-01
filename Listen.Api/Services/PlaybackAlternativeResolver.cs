using System.Collections.Concurrent;
using System.Diagnostics;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Services;

/// <summary>
/// Resolves alternative YouTube embed candidates on demand after the primary candidate
/// fails definitively in the client player. Never called from the normal <c>/resolve</c> path.
/// </summary>
public sealed class PlaybackAlternativeResolver
{
    public const int MaxMetadataLength = 200;
    public const int MaxAlreadyTriedIds = 50;
    public const int MaxSearchRoundsPerTrack = 2;
    private const int OnDemandSearchLimit = 18;
    /// <summary>
    /// Total budget for a single shared on-demand search: Data API phase plus fallback.
    /// The Data API phase receives half of this budget and the fallback uses the remainder,
    /// so a Data API timeout always leaves usable time without exceeding this total budget.
    /// </summary>
    public static readonly TimeSpan DefaultSearchTimeout = TimeSpan.FromSeconds(10);

    private readonly PlaybackEmbedCandidateCache _candidateCache;
    private readonly YouTubeDataApiSearchClient? _dataApiClient;
    private readonly Func<string, string?, string, int, CancellationToken, Task<IReadOnlyList<YouTubeSearchCandidate>>> _fallbackSearch;
    private readonly TimeSpan _searchTimeout;
    private readonly ILogger<PlaybackAlternativeResolver>? _logger;
    private readonly TrackRankingService _ranker = new();
    private readonly IMemoryCache? _roundCache;
    private readonly object _roundLock = new();
    private readonly object _inFlightLock = new();
    private readonly Dictionary<string, InFlightSearch> _inFlightSearches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HashSet<string>> _fallbackRoundTracker =
        new(StringComparer.OrdinalIgnoreCase);

    public PlaybackAlternativeResolver(
        YouTubeProvider youtube,
        PlaybackEmbedCandidateCache candidateCache,
        YouTubeDataApiSearchClient? dataApiClient = null,
        IMemoryCache? memoryCache = null,
        ILogger<PlaybackAlternativeResolver>? logger = null)
        : this(
            candidateCache,
            (query, expectedArtist, baseUrl, limit, ct) =>
                youtube.SearchEmbedAlternativesAsync(query, expectedArtist, baseUrl, limit: limit, ct),
            logger,
            DefaultSearchTimeout,
            dataApiClient,
            memoryCache)
    {
    }

    internal PlaybackAlternativeResolver(
        PlaybackEmbedCandidateCache candidateCache,
        Func<string, string, int, CancellationToken, Task<IReadOnlyList<YouTubeSearchCandidate>>> search,
        ILogger<PlaybackAlternativeResolver>? logger = null,
        TimeSpan? searchTimeout = null,
        YouTubeDataApiSearchClient? dataApiClient = null,
        IMemoryCache? memoryCache = null)
        : this(
            candidateCache,
            (query, _, baseUrl, limit, ct) => search(query, baseUrl, limit, ct),
            logger,
            searchTimeout,
            dataApiClient,
            memoryCache)
    {
    }

    internal PlaybackAlternativeResolver(
        PlaybackEmbedCandidateCache candidateCache,
        Func<string, string?, string, int, CancellationToken, Task<IReadOnlyList<YouTubeSearchCandidate>>> search,
        ILogger<PlaybackAlternativeResolver>? logger = null,
        TimeSpan? searchTimeout = null,
        YouTubeDataApiSearchClient? dataApiClient = null,
        IMemoryCache? memoryCache = null)
    {
        _candidateCache = candidateCache;
        _fallbackSearch = search;
        _logger = logger;
        _searchTimeout = searchTimeout is { } t && t > TimeSpan.Zero ? t : DefaultSearchTimeout;
        _dataApiClient = dataApiClient;
        _roundCache = memoryCache;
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
        var timer = Stopwatch.StartNew();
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
        var album = request.Album?.Trim();
        var durationSeconds = request.DurationSeconds is { } d && d > 0 ? (int)Math.Round(d) : 0;
        var hasDataApi = _dataApiClient?.IsConfigured == true;

        _logger?.LogInformation(
            "EmbedFailover event=embed_alternatives_request_started video_id={VideoId} tried_count={TriedCount} data_api_configured={DataApiConfigured}",
            primaryVideoId,
            excludedIds.Count,
            hasDataApi);

        // 1. Check shared C2 cache first (no external call on hit).
        var cached = _candidateCache.GetAlternatives(
            primaryVideoId,
            title,
            artist,
            request.DurationSeconds);

        var filteredCached = FilterAndRank(cached, excludedIds);
        if (filteredCached.Count > 0)
        {
            timer.Stop();
            _logger?.LogInformation(
                "EmbedFailover event=embed_alternatives_response_received video_id={VideoId} source=cache tried_count={TriedCount} received_count={ReceivedCount} elapsed_ms={ElapsedMs:F1}",
                primaryVideoId,
                excludedIds.Count,
                filteredCached.Count,
                timer.Elapsed.TotalMilliseconds);
            return new PlaybackResolveAlternativesResponse(provider, externalId, filteredCached);
        }

        // 2. Without title and artist, avoid running a blind external search.
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            timer.Stop();
            _logger?.LogInformation(
                "EmbedFailover event=embed_alternatives_empty video_id={VideoId} reason=missing_metadata tried_count={TriedCount} elapsed_ms={ElapsedMs:F1}",
                primaryVideoId,
                excludedIds.Count,
                timer.Elapsed.TotalMilliseconds);
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        var (effectiveRefArtist, effectiveRefTitle) = NormalizeReferenceArtistAndTitle(artist, title);
        var identityKey = PlaybackEmbedCandidateCache.BuildIdentityKey(effectiveRefArtist, effectiveRefTitle);
        if (string.IsNullOrWhiteSpace(identityKey))
        {
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        var plannedQueries = BuildControlledQueries(effectiveRefArtist, effectiveRefTitle, album);
        var compatible = new List<YouTubeSearchCandidate>();
        var seenVideoIds = new HashSet<string>(excludedIds, StringComparer.Ordinal);
        var roundsExecuted = 0;
        var activeSource = hasDataApi ? "youtube_data_api" : "youtube_explode";

        foreach (var query in plannedQueries)
        {
            if (!CanExecuteSearchRound(identityKey, query))
                continue;

            roundsExecuted++;
            IReadOnlyList<YouTubeSearchCandidate> searchResults;
            try
            {
                var flightKey = $"{identityKey}::q::{query}";
                var sharedResult = await RunSingleFlightSearchAsync(flightKey, query, effectiveRefArtist, baseUrl, ct);
                searchResults = sharedResult.Candidates;
                if (!sharedResult.IsCompleted)
                {
                    // Recoverable source failure with no candidates: keep this round retryable.
                    break;
                }

                RecordCompletedSearchRound(identityKey, query);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    "EmbedFailover event=embed_alternatives_search_error video_id={VideoId} round={Round} error_type={ErrorType}",
                    primaryVideoId,
                    roundsExecuted,
                    ex.GetType().Name);
                break;
            }

            // Re-check shared cache first if populated by underlying provider.
            var afterSearchCached = _candidateCache.GetAlternatives(
                primaryVideoId,
                title,
                artist,
                request.DurationSeconds);

            var fromCache = FilterAndRank(afterSearchCached, excludedIds);
            if (fromCache.Count > 0 && searchResults.Count == 0)
            {
                timer.Stop();
                _logger?.LogInformation(
                    "EmbedFailover event=embed_alternatives_response_received video_id={VideoId} source=provider_cache round={Round} tried_count={TriedCount} received_count={ReceivedCount} elapsed_ms={ElapsedMs:F1}",
                    primaryVideoId,
                    roundsExecuted,
                    excludedIds.Count,
                    fromCache.Count,
                    timer.Elapsed.TotalMilliseconds);
                return new PlaybackResolveAlternativesResponse(provider, externalId, fromCache);
            }

            CollectCompatibleCandidates(
                searchResults,
                effectiveRefTitle,
                effectiveRefArtist,
                album,
                durationSeconds,
                seenVideoIds,
                compatible);

            if (compatible.Count > 0)
                break;
        }

        if (compatible.Count == 0)
        {
            // Even if all rounds for this window were previously claimed, re-check cache once more in case remaining items exist.
            var fallbackCached = FilterAndRank(
                _candidateCache.GetAlternatives(primaryVideoId, title, artist, request.DurationSeconds),
                excludedIds);
            if (fallbackCached.Count > 0)
            {
                timer.Stop();
                _logger?.LogInformation(
                    "EmbedFailover event=embed_alternatives_response_received video_id={VideoId} source=cache_after_rounds tried_count={TriedCount} received_count={ReceivedCount} elapsed_ms={ElapsedMs:F1}",
                    primaryVideoId,
                    excludedIds.Count,
                    fallbackCached.Count,
                    timer.Elapsed.TotalMilliseconds);
                return new PlaybackResolveAlternativesResponse(provider, externalId, fallbackCached);
            }

            timer.Stop();
            _logger?.LogInformation(
                "EmbedFailover event=embed_alternatives_empty video_id={VideoId} source={Source} rounds={Rounds} tried_count={TriedCount} elapsed_ms={ElapsedMs:F1}",
                primaryVideoId,
                activeSource,
                roundsExecuted,
                excludedIds.Count,
                timer.Elapsed.TotalMilliseconds);
            return new PlaybackResolveAlternativesResponse(provider, externalId, []);
        }

        var rankedCompatible = RankCompatibleCandidates(
            compatible,
            effectiveRefTitle,
            effectiveRefArtist,
            album,
            durationSeconds);

        // Feed shared C2 cache with candidates strictly matching the reference version.
        var strictCacheable = rankedCompatible
            .Where(c => PlaybackEmbedCandidateCache.AreCompatibleRecordings(
                effectiveRefTitle,
                effectiveRefArtist,
                durationSeconds,
                c.Track.Title,
                c.Track.Artist,
                c.Track.DurationSeconds,
                allowStudioOriginalForRemasterReference: false))
            .ToList();

        if (strictCacheable.Count > 0)
        {
            var seedCandidate = new YouTubeSearchCandidate(
                Track: new YouTubeCatalogTrack(
                    Provider: CatalogPlaybackReference.YouTubeProviderName,
                    ExternalId: primaryVideoId,
                    Title: effectiveRefTitle,
                    Artist: effectiveRefArtist,
                    Album: album ?? string.Empty,
                    DurationSeconds: durationSeconds,
                    ArtworkUrl: string.Empty,
                    StreamUrl: string.Empty),
                ChannelId: string.Empty,
                ChannelTitle: effectiveRefArtist,
                Description: string.Empty,
                ViewCount: 0);

            _candidateCache.StoreCandidates([seedCandidate, .. strictCacheable]);
        }

        var responseCandidates = rankedCompatible
            .Take(PlaybackEmbedCandidateCache.MaxAlternatives)
            .Select((c, index) => new PlaybackEmbedCandidateDto(
                VideoId: CatalogPlaybackReference.NormalizeExternalId(c.Track.ExternalId),
                Rank: index + 1,
                Embeddable: null))
            .ToList();

        timer.Stop();
        _logger?.LogInformation(
            "EmbedFailover event=embed_alternatives_response_received video_id={VideoId} source={Source} round={Round} tried_count={TriedCount} received_count={ReceivedCount} elapsed_ms={ElapsedMs:F1}",
            primaryVideoId,
            activeSource,
            roundsExecuted,
            excludedIds.Count,
            responseCandidates.Count,
            timer.Elapsed.TotalMilliseconds);

        return new PlaybackResolveAlternativesResponse(provider, externalId, responseCandidates);
    }

    internal static (string Artist, string Title) NormalizeReferenceArtistAndTitle(
        string artist,
        string title)
    {
        var cleanArtist = artist.Trim();
        var cleanTitle = title.Trim();

        if (cleanArtist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase) ||
            cleanArtist.Contains("vevo", StringComparison.OrdinalIgnoreCase))
        {
            return (cleanArtist, cleanTitle);
        }

        string[] separators = [" - ", " – ", " — "];
        foreach (var sep in separators)
        {
            var idx = cleanTitle.IndexOf(sep, StringComparison.Ordinal);
            if (idx <= 0)
                continue;

            // Only split when there is a single dash separator.
            if (cleanTitle.IndexOf(sep, idx + sep.Length, StringComparison.Ordinal) >= 0)
                continue;

            var prefix = cleanTitle[..idx].Trim();
            var suffix = cleanTitle[(idx + sep.Length)..].Trim();
            if (prefix.Length < 2 || suffix.Length < 2)
                continue;

            if (prefix.Equals(cleanArtist, StringComparison.OrdinalIgnoreCase))
                return (cleanArtist, suffix);

            var strippedSuffix = PlaybackEmbedCandidateCache.StripRemasterAndPresentationLabels(suffix);
            if (strippedSuffix.Length < 2 || IsStandaloneVariantLabel(strippedSuffix))
                continue;

            if (!cleanTitle.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase))
                return (prefix, suffix);
        }

        return (cleanArtist, cleanTitle);
    }

    private static bool IsStandaloneVariantLabel(string value)
    {
        var lower = value.Trim().ToLowerInvariant();
        return lower is "live" or "ao vivo" or "en vivo" or "acoustic" or "acústico" or "acustico"
            or "remix" or "demo" or "radio edit" or "edit" or "extended" or "instrumental"
            or "unplugged" or "cover" or "karaoke";
    }

    internal static IReadOnlyList<string> BuildControlledQueries(
        string artist,
        string title,
        string? album)
    {
        var queries = new List<string>(MaxSearchRoundsPerTrack);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string raw)
        {
            var clean = raw.Trim();
            if (clean.Length >= 2 && queries.Count < MaxSearchRoundsPerTrack && seen.Add(clean))
                queries.Add(clean);
        }

        TryAdd($"{artist} {title}");

        var baseTitle = PlaybackEmbedCandidateCache.StripRemasterAndPresentationLabels(title);
        if (string.IsNullOrWhiteSpace(baseTitle))
            baseTitle = title;

        if (!string.Equals(baseTitle, title, StringComparison.OrdinalIgnoreCase))
        {
            TryAdd($"{artist} {baseTitle}");
        }
        else if (!string.IsNullOrWhiteSpace(album) &&
                 !string.Equals(album, baseTitle, StringComparison.OrdinalIgnoreCase))
        {
            TryAdd($"{artist} {baseTitle} {album}");
        }
        else
        {
            TryAdd($"{artist} {baseTitle} official audio");
        }

        return queries;
    }

    private HashSet<string> GetCompletedQueriesSet(string identityKey)
    {
        const string prefix = "yt:embed-alts:rounds:";
        if (_roundCache is not null)
        {
            return _roundCache.GetOrCreate(prefix + identityKey, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = PlaybackEmbedCandidateCache.DefaultTtl;
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            })!;
        }

        if (_fallbackRoundTracker.Count > 2000)
            _fallbackRoundTracker.Clear();

        return _fallbackRoundTracker.GetOrAdd(
            identityKey,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private bool CanExecuteSearchRound(string identityKey, string query)
    {
        lock (_roundLock)
        {
            var completed = GetCompletedQueriesSet(identityKey);
            return !completed.Contains(query) && completed.Count < MaxSearchRoundsPerTrack;
        }
    }

    private void RecordCompletedSearchRound(string identityKey, string query)
    {
        lock (_roundLock)
        {
            var completed = GetCompletedQueriesSet(identityKey);
            if (completed.Count < MaxSearchRoundsPerTrack)
                completed.Add(query);
        }
    }

    private void CollectCompatibleCandidates(
        IReadOnlyList<YouTubeSearchCandidate> searchResults,
        string referenceTitle,
        string referenceArtist,
        string? referenceAlbum,
        int referenceDurationSeconds,
        HashSet<string> seenVideoIds,
        List<YouTubeSearchCandidate> compatible)
    {
        foreach (var candidate in searchResults)
        {
            var track = candidate?.Track;
            if (track is null || !CatalogPlaybackReference.HasPlayableYouTubeReference(track))
            {
                continue;
            }

            var videoId = CatalogPlaybackReference.NormalizeExternalId(track.ExternalId);
            if (!seenVideoIds.Add(videoId))
            {
                _logger?.LogDebug("EmbedFailover event=embed_candidate_discarded video_id={VideoId} reason=already_tried_or_duplicate", videoId);
                continue;
            }

            if (TrackRankingService.ContainsRejectedKeyword(track.Title, candidate!.ChannelTitle))
            {
                _logger?.LogDebug("EmbedFailover event=embed_candidate_discarded video_id={VideoId} reason=rejected_keyword", videoId);
                continue;
            }

            // Re-split title if the candidate came with "Artist - Title" unsplit on a third-party channel.
            var (effectiveArtist, effectiveTitle) = YouTubeProvider.SplitArtistAndTitle(
                track.Title,
                string.IsNullOrWhiteSpace(track.Artist) ? candidate.ChannelTitle : track.Artist,
                referenceArtist);

            var normalizedTrack = (effectiveArtist != track.Artist || effectiveTitle != track.Title)
                ? track with { Artist = effectiveArtist, Title = effectiveTitle }
                : track;

            if (!string.IsNullOrWhiteSpace(referenceAlbum) &&
                !string.IsNullOrWhiteSpace(normalizedTrack.Album) &&
                !AlbumsCompatible(referenceAlbum, normalizedTrack.Album))
            {
                _logger?.LogDebug("EmbedFailover event=embed_candidate_discarded video_id={VideoId} reason=incompatible_album", videoId);
                continue;
            }

            var incompatibility = PlaybackEmbedCandidateCache.ExplainIncompatibility(
                referenceTitle: referenceTitle,
                referenceArtist: referenceArtist,
                referenceDurationSeconds: referenceDurationSeconds,
                candidateTitle: normalizedTrack.Title,
                candidateArtist: normalizedTrack.Artist,
                candidateDurationSeconds: normalizedTrack.DurationSeconds,
                allowStudioOriginalForRemasterReference: true);

            if (incompatibility is not null)
            {
                _logger?.LogDebug(
                    "EmbedFailover event=embed_candidate_discarded video_id={VideoId} reason={Reason}",
                    videoId,
                    incompatibility);
                continue;
            }

            compatible.Add(candidate with { Track = normalizedTrack });
        }
    }

    private List<YouTubeSearchCandidate> RankCompatibleCandidates(
        IReadOnlyList<YouTubeSearchCandidate> candidates,
        string referenceTitle,
        string referenceArtist,
        string? referenceAlbum,
        int referenceDurationSeconds)
    {
        var query = $"{referenceArtist} {PlaybackEmbedCandidateCache.StripRemasterAndPresentationLabels(referenceTitle)}".Trim();

        return candidates
            .Select((candidate, index) =>
            {
                var exactVersion = YouTubeProvider.VersionsMatchForAlbum(candidate.Track.Title, referenceTitle);
                var isTopic = candidate.ChannelTitle.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase);
                var isVevo = candidate.ChannelTitle.Contains("vevo", StringComparison.OrdinalIgnoreCase);
                var textScore = _ranker.GetTextRelevanceScore(candidate.Track.Title, candidate.Track.Artist, query);
                var durationDiff = referenceDurationSeconds > 0 && candidate.Track.DurationSeconds > 0
                    ? Math.Abs(candidate.Track.DurationSeconds - referenceDurationSeconds)
                    : 30;
                var albumBonus = !string.IsNullOrWhiteSpace(referenceAlbum) &&
                                 !string.IsNullOrWhiteSpace(candidate.Track.Album) &&
                                 AlbumsCompatible(referenceAlbum, candidate.Track.Album)
                    ? 15
                    : 0;

                var totalScore =
                    (exactVersion ? 40 : 0) +
                    (isTopic ? 25 : 0) +
                    (isVevo ? 20 : 0) +
                    albumBonus +
                    textScore -
                    durationDiff;

                return (Candidate: candidate, TotalScore: totalScore, OriginalIndex: index);
            })
            .OrderByDescending(x => x.TotalScore)
            .ThenBy(x => x.OriginalIndex)
            .ThenBy(x => x.Candidate.Track.ExternalId, StringComparer.Ordinal)
            .Select(x => x.Candidate)
            .ToList();
    }

    private static bool AlbumsCompatible(string referenceAlbum, string candidateAlbum)
    {
        var normRef = PlaybackEmbedCandidateCache.StripRemasterAndPresentationLabels(referenceAlbum);
        var normCand = PlaybackEmbedCandidateCache.StripRemasterAndPresentationLabels(candidateAlbum);
        if (string.IsNullOrWhiteSpace(normRef) || string.IsNullOrWhiteSpace(normCand))
            return true;

        return normRef.Contains(normCand, StringComparison.OrdinalIgnoreCase) ||
               normCand.Contains(normRef, StringComparison.OrdinalIgnoreCase);
    }

    internal Task? GetInFlightTaskForTest(string artist, string title)
    {
        var identityKey = PlaybackEmbedCandidateCache.BuildIdentityKey(artist, title);
        var primaryFlightKey = $"{identityKey}::q::{artist} {title}";
        lock (_inFlightLock)
        {
            if (_inFlightSearches.TryGetValue(primaryFlightKey, out var entry))
                return entry.Completion.Task;
            return _inFlightSearches.TryGetValue(identityKey, out var legacy)
                ? legacy.Completion.Task
                : null;
        }
    }

    private async Task<SharedSearchResult> RunSingleFlightSearchAsync(
        string flightKey,
        string query,
        string expectedArtist,
        string baseUrl,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        InFlightSearch entry;
        var isOwner = false;
        lock (_inFlightLock)
        {
            if (!_inFlightSearches.TryGetValue(flightKey, out entry!))
            {
                entry = new InFlightSearch(flightKey);
                _inFlightSearches[flightKey] = entry;
                entry.Token.Register(() => OnSharedSearchTimedOut(entry));
                entry.ArmTimeout(_searchTimeout);
                isOwner = true;
            }

            entry.Participants++;
        }

        if (isOwner)
            _ = StartSharedSearchAsync(entry, query, expectedArtist, baseUrl);

        try
        {
            return await entry.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseParticipant(entry);
        }
    }

    private void OnSharedSearchTimedOut(InFlightSearch entry)
    {
        bool finalized;
        lock (_inFlightLock)
        {
            finalized = entry.TryClaimTimeoutFinalization();
            if (finalized &&
                _inFlightSearches.TryGetValue(entry.Key, out var current) &&
                ReferenceEquals(current, entry))
            {
                _inFlightSearches.Remove(entry.Key);
            }
        }

        if (finalized)
            entry.Completion.TrySetCanceled();
    }

    private async Task StartSharedSearchAsync(
        InFlightSearch entry,
        string query,
        string expectedArtist,
        string baseUrl)
    {
        try
        {
            var results = await ExecuteSharedSearchAsync(entry, query, expectedArtist, baseUrl).ConfigureAwait(false);
            CompleteInFlightSearch(entry);
            entry.Completion.TrySetResult(results);
        }
        catch (OperationCanceledException)
        {
            CompleteInFlightSearch(entry);
            entry.Completion.TrySetCanceled();
        }
        catch (Exception ex)
        {
            CompleteInFlightSearch(entry);
            entry.Completion.TrySetException(ex);
        }
    }

    private async Task<SharedSearchResult> ExecuteSharedSearchAsync(
        InFlightSearch entry,
        string query,
        string expectedArtist,
        string baseUrl)
    {
        var sharedToken = entry.Token;
        sharedToken.ThrowIfCancellationRequested();

        var dataApiRecoverableFailure = false;

        if (_dataApiClient?.IsConfigured == true)
        {
            using var dataApiCts = CancellationTokenSource.CreateLinkedTokenSource(sharedToken);
            dataApiCts.CancelAfter(GetDataApiPhaseTimeout());
            try
            {
                var officialResult = await _dataApiClient.SearchEmbeddableVideosAsync(
                    query,
                    expectedArtist,
                    baseUrl,
                    maxResults: YouTubeDataApiSearchClient.MaxResultsPerSearch,
                    ct: dataApiCts.Token).ConfigureAwait(false);

                if (officialResult.Candidates.Count > 0)
                    return new SharedSearchResult(officialResult.Candidates, IsCompleted: true);

                if (officialResult.IsRecoverableFailure)
                {
                    dataApiRecoverableFailure = true;
                    _logger?.LogWarning(
                        "EmbedFailover event=youtube_data_api_search_recoverable_failure status={Status}",
                        officialResult.Status);
                }
            }
            catch (OperationCanceledException) when (sharedToken.IsCancellationRequested)
            {
                _logger?.LogInformation(
                    "EmbedFailover event=youtube_data_api_search_cancelled reason=shared_operation_cancelled");
                throw;
            }
            catch (OperationCanceledException ex) when (!sharedToken.IsCancellationRequested)
            {
                dataApiRecoverableFailure = true;
                var timedOut = dataApiCts.IsCancellationRequested || ex.InnerException is TimeoutException;
                _logger?.LogWarning(
                    "EmbedFailover event=youtube_data_api_search_exception error_type={ErrorType} timed_out={TimedOut}",
                    ex.GetType().Name,
                    timedOut);
            }
            catch (Exception ex)
            {
                _logger?.LogError(
                    "EmbedFailover event=youtube_data_api_search_unexpected_exception error_type={ErrorType}",
                    ex.GetType().Name);
                throw;
            }
        }

        if (sharedToken.IsCancellationRequested)
            sharedToken.ThrowIfCancellationRequested();

        var fallbackResults = await _fallbackSearch(
            query,
            expectedArtist,
            baseUrl,
            OnDemandSearchLimit,
            sharedToken).ConfigureAwait(false);

        var isCompleted = !(dataApiRecoverableFailure && fallbackResults.Count == 0);
        return new SharedSearchResult(fallbackResults, isCompleted);
    }

    private TimeSpan GetDataApiPhaseTimeout()
    {
        var halfTicks = _searchTimeout.Ticks / 2;
        return halfTicks > 0 ? TimeSpan.FromTicks(halfTicks) : TimeSpan.FromTicks(1);
    }

    private void CompleteInFlightSearch(InFlightSearch entry)
    {
        CancellationTokenSource? toDispose;
        lock (_inFlightLock)
        {
            if (_inFlightSearches.TryGetValue(entry.Key, out var current) &&
                ReferenceEquals(current, entry))
            {
                _inFlightSearches.Remove(entry.Key);
            }

            toDispose = entry.MarkOperationFinished();
        }

        toDispose?.Dispose();
    }

    private void ReleaseParticipant(InFlightSearch entry)
    {
        var shouldCancel = false;
        lock (_inFlightLock)
        {
            entry.Participants--;
            if (entry.Participants <= 0 && !entry.IsFinalized)
            {
                if (_inFlightSearches.TryGetValue(entry.Key, out var current) &&
                    ReferenceEquals(current, entry))
                {
                    _inFlightSearches.Remove(entry.Key);
                }

                shouldCancel = true;
            }
        }

        if (shouldCancel)
            entry.CancelAbandonedSearch();
    }

    private sealed record SharedSearchResult(
        IReadOnlyList<YouTubeSearchCandidate> Candidates,
        bool IsCompleted);

    private sealed class InFlightSearch
    {
        private readonly object _stateLock = new();
        private CancellationTokenSource? _cts;
        private bool _finalized;
        private bool _operationFinished;
        private bool _cancelInProgress;

        public InFlightSearch(string key)
        {
            Key = key;
            _cts = new CancellationTokenSource();
            Token = _cts.Token;
            Completion = new TaskCompletionSource<SharedSearchResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public string Key { get; }
        public CancellationToken Token { get; }
        public TaskCompletionSource<SharedSearchResult> Completion { get; }
        public int Participants { get; set; }

        public bool IsFinalized
        {
            get
            {
                lock (_stateLock)
                    return _finalized;
            }
        }

        public void ArmTimeout(TimeSpan timeout)
        {
            CancellationTokenSource? cts;
            lock (_stateLock)
            {
                if (_cts is null || _finalized || _operationFinished)
                    return;
                cts = _cts;
            }

            try
            {
                cts.CancelAfter(timeout);
            }
            catch (ObjectDisposedException)
            {
                // Operation completed before the timeout could be armed.
            }
        }

        public bool TryClaimTimeoutFinalization()
        {
            lock (_stateLock)
            {
                if (_finalized || _operationFinished)
                    return false;
                _finalized = true;
                return true;
            }
        }

        public CancellationTokenSource? MarkOperationFinished()
        {
            CancellationTokenSource? toDispose = null;
            lock (_stateLock)
            {
                _operationFinished = true;
                _finalized = true;
                if (_cts is not null && !_cancelInProgress)
                {
                    toDispose = _cts;
                    _cts = null;
                }
            }

            return toDispose;
        }

        public void CancelAbandonedSearch()
        {
            CancellationTokenSource? cts;
            lock (_stateLock)
            {
                if (_cts is null || _finalized || _operationFinished || _cancelInProgress)
                    return;
                _finalized = true;
                _cancelInProgress = true;
                cts = _cts;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Completion already disposed the source; nothing left to cancel.
            }
            catch (AggregateException)
            {
                // Cancellation state is already set; a failing callback must not mask caller cancellation.
            }
            finally
            {
                CancellationTokenSource? toDispose = null;
                lock (_stateLock)
                {
                    _cancelInProgress = false;
                    if (_operationFinished && _cts is not null)
                    {
                        toDispose = _cts;
                        _cts = null;
                    }
                }

                toDispose?.Dispose();
            }

            Completion.TrySetCanceled();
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
