using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Services;

public sealed record DiscoveryRadarCandidate(
    YouTubeCatalogTrack Track,
    string SourceTag,
    string RecordingMbid,
    string? ArtistMbid,
    double Percent,
    int TagCount);

public sealed record DiscoveryRadarExclusions(
    IReadOnlySet<string>? IdentityKeys = null,
    IReadOnlySet<string>? MusicalKeys = null,
    IReadOnlySet<string>? BaseSongKeys = null,
    IReadOnlySet<string>? ArtistKeys = null,
    IReadOnlySet<string>? ArtistMbids = null)
{
    public static DiscoveryRadarExclusions Empty { get; } = new();
}

public sealed record DiscoveryRadarDiagnostics(
    int TagsQueried,
    int TagsSucceeded,
    int TagsFailed,
    int RawTagCandidates,
    int UniqueRecordings,
    int ResolvedPlayable,
    int ExcludedSeedOrCaller,
    int SelectedCount);

public sealed record DiscoveryRadarResult(
    IReadOnlyList<DiscoveryRadarCandidate> Candidates,
    IReadOnlyList<DiscoveryRadarSeedArtist> SeedArtists,
    IReadOnlyList<DiscoveryRadarWeightedTag> SelectedTags,
    bool TemporarilyUnavailable,
    bool CacheHit,
    string Reason,
    DiscoveryRadarDiagnostics Diagnostics)
{
    public static DiscoveryRadarResult Empty(string reason) =>
        new([], [], [], false, false, reason, new DiscoveryRadarDiagnostics(0, 0, 0, 0, 0, 0, 0, 0));
}

/// <summary>
/// Serviço independente de descoberta de candidatos do Radar (<c>discovery-weekly</c>)
/// baseado nas tags reais do usuário e em <c>GET /1/lb-radio/tags</c> do ListenBrainz.
/// Não depende do <see cref="TrackRadioDiscoveryPipeline"/> e não realiza buscas no YouTube.
/// </summary>
public sealed class DiscoveryRadarService(
    DiscoveryRadarTagSelector tagSelector,
    IListenBrainzClient listenBrainz,
    ITrackRadioCatalogLookup catalogLookup,
    IMemoryCache cache,
    ILogger<DiscoveryRadarService> logger)
{
    public const string CacheKeyVersion = "v2";
    public const int DefaultLimit = 12;
    public const int DefaultPoolLimit = 40;
    public const int DefaultMaxPoolPerTag = 10;
    public const int DefaultCandidatesPerTag = 25;
    public const int DefaultPopularityBegin = 20;
    public const int DefaultPopularityEnd = 90;
    public const int MaxPerArtist = 1;
    public const int MaxPerAlbum = 1;
    public const int MaxPerTag = 4;
    internal const int MetadataBatchSize = 50;

    internal static readonly TimeSpan TimeBucketDuration = TimeSpan.FromHours(6);
    internal static readonly TimeSpan SuccessCacheDuration = TimeSpan.FromHours(6);
    internal static readonly TimeSpan DegradedCacheDuration = TimeSpan.FromMinutes(2);

    public Task<DiscoveryRadarResult> DiscoverPoolAsync(
        IReadOnlyDictionary<string, double> artistScores,
        string baseUrl,
        int limit = DefaultPoolLimit,
        int maxPerTag = DefaultMaxPoolPerTag,
        DiscoveryRadarExclusions? exclusions = null,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default) =>
        DiscoverCoreAsync(
            artistScores,
            baseUrl,
            limit: Math.Clamp(limit, 1, 100),
            maxPerTag: Math.Clamp(maxPerTag, 1, 50),
            maxPerArtist: int.MaxValue,
            maxPerAlbum: int.MaxValue,
            exclusions: exclusions,
            nowUtc: nowUtc,
            cancellationToken: cancellationToken);

    public Task<DiscoveryRadarResult> DiscoverAsync(
        IReadOnlyDictionary<string, double> artistScores,
        string baseUrl,
        int limit = DefaultLimit,
        DiscoveryRadarExclusions? exclusions = null,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default) =>
        DiscoverCoreAsync(
            artistScores,
            baseUrl,
            limit: Math.Clamp(limit, 1, 50),
            maxPerTag: MaxPerTag,
            maxPerArtist: MaxPerArtist,
            maxPerAlbum: MaxPerAlbum,
            exclusions: exclusions,
            nowUtc: nowUtc,
            cancellationToken: cancellationToken);

    private async Task<DiscoveryRadarResult> DiscoverCoreAsync(
        IReadOnlyDictionary<string, double> artistScores,
        string baseUrl,
        int limit,
        int maxPerTag,
        int maxPerArtist,
        int maxPerAlbum,
        DiscoveryRadarExclusions? exclusions,
        DateTimeOffset? nowUtc,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = limit;
        var effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;
        var effectiveExclusions = exclusions ?? DiscoveryRadarExclusions.Empty;

        var tagSelection = await tagSelector.SelectTagsAsync(artistScores, cancellationToken);
        if (tagSelection.SeedArtists.Count == 0 || tagSelection.Tags.Count == 0)
            return DiscoveryRadarResult.Empty(
                tagSelection.SeedArtists.Count == 0 ? "no-seed-artists-with-mbid" : "no-musicbrainz-tags");

        var tags = tagSelection.Tags;
        var tagNames = tags.Select(t => t.Tag).ToArray();
        var tagSignature = BuildTagSignature(tagNames);
        var timeBucket = GetTimeBucket(effectiveNow);
        var okCacheKey = BuildSuccessCacheKey(tagSignature, timeBucket);
        var degradedCacheKey = BuildDegradedCacheKey(tagSignature, timeBucket);

        PooledDiscoveryData? pooled = null;
        var cacheHit = false;

        if (cache.TryGetValue(okCacheKey, out PooledDiscoveryData? cachedOk) && cachedOk is not null)
        {
            pooled = cachedOk;
            cacheHit = true;
        }
        else if (cache.TryGetValue(degradedCacheKey, out PooledDiscoveryData? cachedDegraded) && cachedDegraded is not null)
        {
            pooled = cachedDegraded;
            cacheHit = true;
        }

        if (pooled is null)
        {
            pooled = await FetchAndResolvePoolAsync(tagNames, baseUrl, cancellationToken);

            var hasFailures = pooled.TagsFailed > 0;
            if (!hasFailures)
            {
                cache.Set(okCacheKey, pooled, SuccessCacheDuration);
            }
            else if (pooled.Resolved.Count == 0 || pooled.TagsSucceeded == 0)
            {
                // Falha temporária total: nunca armazena no cache longo de 6 horas.
                cache.Set(degradedCacheKey, pooled, DegradedCacheDuration);
            }
            else
            {
                // Falha parcial: armazena apenas no cache curto degradado para permitir recuperação rápida.
                cache.Set(degradedCacheKey, pooled, DegradedCacheDuration);
            }
        }

        var seedArtistKeys = tagSelection.SeedArtists
            .Select(a => RecommendationService.BuildCanonicalArtistKey(a.ArtistName))
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seedArtistMbids = tagSelection.SeedArtists
            .Select(a => a.MusicBrainzArtistMbid)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var (selected, excludedCount) = SelectRoundRobinWithDiversity(
            pooled.Resolved,
            tagNames,
            seedArtistKeys,
            seedArtistMbids,
            effectiveExclusions,
            effectiveLimit,
            maxPerTag,
            maxPerArtist,
            maxPerAlbum);

        var temporarilyUnavailable = pooled.TagsSucceeded == 0 && pooled.TagsFailed > 0;
        var reason = temporarilyUnavailable
            ? "listenbrainz-tags-temporarily-unavailable"
            : selected.Count > 0
                ? "listenbrainz-tag-radio"
                : pooled.TagsFailed > 0
                    ? "listenbrainz-tags-partial-empty"
                    : "no-playable-catalog-matches";

        var diagnostics = new DiscoveryRadarDiagnostics(
            TagsQueried: tagNames.Length,
            TagsSucceeded: pooled.TagsSucceeded,
            TagsFailed: pooled.TagsFailed,
            RawTagCandidates: pooled.RawTagCandidates,
            UniqueRecordings: pooled.UniqueRecordings,
            ResolvedPlayable: pooled.Resolved.Count,
            ExcludedSeedOrCaller: excludedCount,
            SelectedCount: selected.Count);

        logger.LogInformation(
            "DiscoveryRadar tags={Tags} bucket={Bucket} cacheHit={CacheHit} tagsOk={TagsOk} tagsFailed={TagsFailed} raw={Raw} uniqueMbids={UniqueMbids} resolved={Resolved} excluded={Excluded} selected={Selected} reason={Reason}",
            tagSignature, timeBucket, cacheHit, pooled.TagsSucceeded, pooled.TagsFailed,
            pooled.RawTagCandidates, pooled.UniqueRecordings, pooled.Resolved.Count,
            excludedCount, selected.Count, reason);

        return new DiscoveryRadarResult(
            selected,
            tagSelection.SeedArtists,
            tagSelection.Tags,
            temporarilyUnavailable,
            cacheHit,
            reason,
            diagnostics);
    }

    internal static long GetTimeBucket(DateTimeOffset nowUtc) =>
        nowUtc.ToUniversalTime().Ticks / TimeBucketDuration.Ticks;

    internal static string BuildTagSignature(IEnumerable<string> tags) =>
        string.Join('|', tags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal));

    internal static string BuildSuccessCacheKey(string tagSignature, long timeBucket) =>
        $"discovery-radar:{CacheKeyVersion}:ok:{tagSignature}:{timeBucket}";

    internal static string BuildDegradedCacheKey(string tagSignature, long timeBucket) =>
        $"discovery-radar:{CacheKeyVersion}:degraded:{tagSignature}:{timeBucket}";

    private async Task<PooledDiscoveryData> FetchAndResolvePoolAsync(
        IReadOnlyList<string> tagNames,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var tagsSucceeded = 0;
        var tagsFailed = 0;
        var rawTagCandidates = 0;
        var candidatesByMbid = new Dictionary<string, TaggedRecordingCandidate>(StringComparer.OrdinalIgnoreCase);

        // Execução sequencial conservadora para respeitar o rate limit do ListenBrainz.
        foreach (var tag in tagNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<ListenBrainzTagRadioCandidate> tagCandidates;
            try
            {
                var query = new ListenBrainzTagRadioQuery(
                    [tag],
                    Operator: "OR",
                    Count: DefaultCandidatesPerTag,
                    PopularityBegin: DefaultPopularityBegin,
                    PopularityEnd: DefaultPopularityEnd);

                tagCandidates = await listenBrainz.GetTagRadioAsync(query, cancellationToken);
                tagsSucceeded++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ListenBrainzTimeoutException ex)
            {
                tagsFailed++;
                logger.LogWarning(ex, "DiscoveryRadar: ListenBrainz tag radio timed out. tag={Tag}", tag);
                continue;
            }
            catch (ListenBrainzApiException ex)
            {
                tagsFailed++;
                logger.LogWarning(
                    ex,
                    "DiscoveryRadar: ListenBrainz tag radio failed. tag={Tag} statusCode={StatusCode}",
                    tag, ex.StatusCode);
                continue;
            }
            catch (Exception ex)
            {
                tagsFailed++;
                logger.LogWarning(ex, "DiscoveryRadar: unexpected error fetching tag radio. tag={Tag}", tag);
                continue;
            }

            rawTagCandidates += tagCandidates.Count;
            foreach (var candidate in tagCandidates)
            {
                if (!Guid.TryParse(candidate.RecordingMbid, out var parsedMbid))
                    continue;

                var canonicalMbid = parsedMbid.ToString("D");
                if (!candidatesByMbid.TryGetValue(canonicalMbid, out var existing)
                    || candidate.Percent > existing.Percent
                    || (candidate.Percent == existing.Percent && candidate.TagCount > existing.TagCount))
                {
                    candidatesByMbid[canonicalMbid] = new TaggedRecordingCandidate(
                        canonicalMbid,
                        tag,
                        candidate.Percent,
                        candidate.TagCount);
                }
            }
        }

        if (candidatesByMbid.Count == 0)
            return new PooledDiscoveryData([], tagsSucceeded, tagsFailed, rawTagCandidates, 0);

        var orderedMbids = candidatesByMbid.Keys
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in orderedMbids.Chunk(MetadataBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var batchMetadata = await listenBrainz.GetRecordingMetadataAsync(batch, cancellationToken);
                foreach (var (mbid, dto) in batchMetadata)
                    metadata[mbid] = dto;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                tagsFailed++;
                logger.LogWarning(ex, "DiscoveryRadar: failed to fetch recording metadata batch. batchSize={BatchSize}", batch.Length);
            }
        }

        var resolved = new List<DiscoveryRadarCandidate>();
        foreach (var item in candidatesByMbid.Values
                     .OrderByDescending(c => c.Percent)
                     .ThenByDescending(c => c.TagCount)
                     .ThenBy(c => c.RecordingMbid, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!metadata.TryGetValue(item.RecordingMbid, out var details)
                || string.IsNullOrWhiteSpace(details.Recording?.Name)
                || details.Artist?.Artists is not { Count: > 0 } credits)
            {
                continue;
            }

            var primaryCredit = credits.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Name));
            if (primaryCredit is null || string.IsNullOrWhiteSpace(primaryCredit.Name))
                continue;

            var artistMbid = Guid.TryParse(primaryCredit.ArtistMbid, out var parsedArtistMbid)
                ? parsedArtistMbid.ToString("D")
                : null;

            YouTubeCatalogTrack? playable;
            try
            {
                playable = await catalogLookup.FindPlayableMatchAsync(
                    primaryCredit.Name,
                    details.Recording.Name,
                    details.Recording.LengthMilliseconds,
                    baseUrl,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "DiscoveryRadar: catalog lookup failed for recording. recordingMbid={RecordingMbid}",
                    item.RecordingMbid);
                continue;
            }

            if (playable is null || !CatalogPlaybackReference.HasPlayableYouTubeReference(playable))
                continue;

            resolved.Add(new DiscoveryRadarCandidate(
                playable,
                item.SourceTag,
                item.RecordingMbid,
                artistMbid,
                item.Percent,
                item.TagCount));
        }

        return new PooledDiscoveryData(resolved, tagsSucceeded, tagsFailed, rawTagCandidates, candidatesByMbid.Count);
    }

    private static (IReadOnlyList<DiscoveryRadarCandidate> Selected, int ExcludedCount) SelectRoundRobinWithDiversity(
        IReadOnlyList<DiscoveryRadarCandidate> pool,
        IReadOnlyList<string> tagOrder,
        IReadOnlySet<string> seedArtistKeys,
        IReadOnlySet<string> seedArtistMbids,
        DiscoveryRadarExclusions exclusions,
        int limit,
        int maxPerTag,
        int maxPerArtist,
        int maxPerAlbum)
    {
        var queues = tagOrder
            .Select(tag => new
            {
                Tag = tag,
                Queue = new Queue<DiscoveryRadarCandidate>(
                    pool.Where(c => string.Equals(c.SourceTag, tag, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(c => c.Percent)
                        .ThenByDescending(c => c.TagCount)
                        .ThenBy(c => c.RecordingMbid, StringComparer.OrdinalIgnoreCase))
            })
            .ToArray();

        var selected = new List<DiscoveryRadarCandidate>(Math.Min(limit, pool.Count));
        var selectedIdentityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedMusicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedBaseSongKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var albumCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var excludedCount = 0;

        while (selected.Count < limit)
        {
            var progressed = false;
            foreach (var bucket in queues)
            {
                if (selected.Count >= limit)
                    break;

                if (tagCounts.GetValueOrDefault(bucket.Tag) >= maxPerTag)
                    continue;

                while (bucket.Queue.Count > 0)
                {
                    var candidate = bucket.Queue.Dequeue();
                    var track = candidate.Track;

                    var artistKey = RecommendationService.BuildCanonicalArtistKey(track.Artist);
                    if (string.IsNullOrWhiteSpace(artistKey))
                        artistKey = track.Artist.Trim();

                    var isSeedArtist = seedArtistKeys.Contains(artistKey)
                        || (candidate.ArtistMbid is not null && seedArtistMbids.Contains(candidate.ArtistMbid));
                    var isCallerExcludedArtist = (exclusions.ArtistKeys is not null && exclusions.ArtistKeys.Contains(artistKey))
                        || (candidate.ArtistMbid is not null && exclusions.ArtistMbids is not null && exclusions.ArtistMbids.Contains(candidate.ArtistMbid));

                    var identityKey = RecommendationService.BuildTrackIdentityKey(track);
                    var musicalKey = RecommendationService.BuildMusicalIdentityKey(track);
                    var baseSongKey = RecommendationService.BuildBaseSongIdentityKey(track);

                    var isCallerExcludedTrack = (exclusions.IdentityKeys is not null && exclusions.IdentityKeys.Contains(identityKey))
                        || (exclusions.MusicalKeys is not null && exclusions.MusicalKeys.Contains(musicalKey))
                        || (exclusions.BaseSongKeys is not null && exclusions.BaseSongKeys.Contains(baseSongKey));

                    if (isSeedArtist || isCallerExcludedArtist || isCallerExcludedTrack)
                    {
                        excludedCount++;
                        continue;
                    }

                    if (!selectedIdentityKeys.Add(identityKey)
                        || !selectedMusicalKeys.Add(musicalKey)
                        || !selectedBaseSongKeys.Add(baseSongKey))
                    {
                        continue;
                    }

                    if (artistCounts.GetValueOrDefault(artistKey) >= maxPerArtist)
                        continue;

                    string? albumKey = null;
                    if (!string.IsNullOrWhiteSpace(track.Album)
                        && !track.Album.Equals("YouTube", StringComparison.OrdinalIgnoreCase)
                        && !track.Album.Equals(track.Title, StringComparison.OrdinalIgnoreCase))
                    {
                        albumKey = $"{artistKey}::{track.Album.Trim().ToLowerInvariant()}";
                        if (albumCounts.GetValueOrDefault(albumKey) >= maxPerAlbum)
                            continue;
                    }

                    artistCounts[artistKey] = artistCounts.GetValueOrDefault(artistKey) + 1;
                    if (albumKey is not null)
                        albumCounts[albumKey] = albumCounts.GetValueOrDefault(albumKey) + 1;
                    tagCounts[bucket.Tag] = tagCounts.GetValueOrDefault(bucket.Tag) + 1;

                    selected.Add(candidate);
                    progressed = true;
                    break;
                }
            }

            if (!progressed)
                break;
        }

        return (selected, excludedCount);
    }

    private sealed record TaggedRecordingCandidate(
        string RecordingMbid,
        string SourceTag,
        double Percent,
        int TagCount);

    private sealed record PooledDiscoveryData(
        IReadOnlyList<DiscoveryRadarCandidate> Resolved,
        int TagsSucceeded,
        int TagsFailed,
        int RawTagCandidates,
        int UniqueRecordings);
}
