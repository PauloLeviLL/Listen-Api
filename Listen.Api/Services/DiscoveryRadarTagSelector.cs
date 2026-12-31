using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Services;

public sealed record DiscoveryRadarSeedArtist(
    string ArtistName,
    string MusicBrainzArtistMbid,
    double AffinityScore);

public sealed record DiscoveryRadarWeightedTag(
    string Tag,
    double Score,
    int ArtistCount);

public sealed record DiscoveryRadarTagSelectionResult(
    IReadOnlyList<DiscoveryRadarSeedArtist> SeedArtists,
    IReadOnlyList<DiscoveryRadarWeightedTag> Tags)
{
    public IReadOnlyList<string> TagNames => Tags.Select(t => t.Tag).ToArray();

    public static DiscoveryRadarTagSelectionResult Empty { get; } = new([], []);
}

/// <summary>
/// Seleciona até quatro tags musicais reais do MusicBrainz a partir dos artistas
/// com maior afinidade positiva do usuário, consultando MBIDs apenas localmente
/// em <c>CatalogArtists</c>.
/// </summary>
public sealed class DiscoveryRadarTagSelector(
    ListenDbContext db,
    MusicBrainzSeedArtistResolver artistResolver,
    ILogger<DiscoveryRadarTagSelector> logger)
{
    public const int MaxSeedArtists = 4;
    public const int MaxSelectedTags = 4;
    internal const int MaxCandidateArtistsForLocalLookup = 20;
    internal const int MaxTagsPerArtist = 8;
    internal const double SharedTagBonusPerAdditionalArtist = 0.35;
    internal const double BroadTagWeightMultiplier = 0.65;

    private static readonly HashSet<string> BroadGenericTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "rock",
        "pop",
        "metal",
        "electronic",
        "hip hop",
        "indie",
        "rap",
        "jazz"
    };

    private static readonly HashSet<string> IgnoredNonMusicalTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "seen live",
        "favorite",
        "favorites",
        "favourite",
        "favourites",
        "albums i own",
        "owned",
        "under 2000 listeners",
        "fixme",
        "todo",
        "spotify",
        "youtube",
        "apple music",
        "awesome",
        "love",
        "loved",
        "check out"
    };

    public async Task<DiscoveryRadarTagSelectionResult> SelectTagsAsync(
        IReadOnlyDictionary<string, double> artistScores,
        CancellationToken cancellationToken = default)
    {
        if (artistScores is null || artistScores.Count == 0)
            return DiscoveryRadarTagSelectionResult.Empty;

        var groupedCandidates = GroupPositiveArtists(artistScores);
        if (groupedCandidates.Count == 0)
            return DiscoveryRadarTagSelectionResult.Empty;

        var lookupWindow = groupedCandidates
            .Take(MaxCandidateArtistsForLocalLookup)
            .ToArray();

        var searchKeys = lookupWindow
            .Select(c => c.NormalizedKey)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var legacyKeys = lookupWindow
            .Select(c => c.LegacyKey)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var catalogRows = await db.CatalogArtists
            .AsNoTracking()
            .Where(a => a.MusicBrainzArtistMbid != null
                && ((a.SearchNormalizedName != null && searchKeys.Contains(a.SearchNormalizedName))
                    || legacyKeys.Contains(a.NormalizedName)))
            .Select(a => new
            {
                a.Name,
                a.SearchNormalizedName,
                a.NormalizedName,
                a.MusicBrainzArtistMbid
            })
            .ToListAsync(cancellationToken);

        var mbidBySearchKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var mbidByLegacyKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in catalogRows.OrderBy(r => r.MusicBrainzArtistMbid, StringComparer.OrdinalIgnoreCase))
        {
            if (!Guid.TryParse(row.MusicBrainzArtistMbid, out var parsedMbid))
                continue;

            var canonicalMbid = parsedMbid.ToString("D");
            if (!string.IsNullOrWhiteSpace(row.SearchNormalizedName))
                mbidBySearchKey.TryAdd(row.SearchNormalizedName, canonicalMbid);
            if (!string.IsNullOrWhiteSpace(row.NormalizedName))
                mbidByLegacyKey.TryAdd(row.NormalizedName, canonicalMbid);
        }

        var seedArtists = new List<DiscoveryRadarSeedArtist>(MaxSeedArtists);
        var seenMbids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in lookupWindow)
        {
            if (!mbidBySearchKey.TryGetValue(candidate.NormalizedKey, out var mbid)
                && !mbidByLegacyKey.TryGetValue(candidate.LegacyKey, out mbid))
            {
                continue;
            }

            if (!seenMbids.Add(mbid))
                continue;

            seedArtists.Add(new DiscoveryRadarSeedArtist(candidate.DisplayName, mbid, candidate.Score));
            if (seedArtists.Count >= MaxSeedArtists)
                break;
        }

        if (seedArtists.Count == 0)
            return DiscoveryRadarTagSelectionResult.Empty;

        var tagAccumulators = new Dictionary<string, TagAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var seed in seedArtists)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<string> rawTags;
            try
            {
                rawTags = await artistResolver.GetArtistTagsAsync(seed.MusicBrainzArtistMbid, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "DiscoveryRadarTagSelector: failed to fetch artist tags; continuing with remaining seed artists. artistMbid={ArtistMbid}",
                    seed.MusicBrainzArtistMbid);
                continue;
            }

            if (rawTags is null || rawTags.Count == 0)
                continue;

            var seenForArtist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var artistTags = new List<string>(MaxTagsPerArtist);
            foreach (var rawTag in rawTags)
            {
                var normalizedTag = NormalizeTag(rawTag);
                if (normalizedTag is null || !IsValidMusicalTag(normalizedTag))
                    continue;
                if (!seenForArtist.Add(normalizedTag))
                    continue;

                artistTags.Add(normalizedTag);
                if (artistTags.Count >= MaxTagsPerArtist)
                    break;
            }

            if (artistTags.Count == 0)
                continue;

            var hasSpecificTag = artistTags.Any(t => !BroadGenericTags.Contains(t));
            for (var validRank = 0; validRank < artistTags.Count; validRank++)
            {
                var normalizedTag = artistTags[validRank];
                var rankWeight = 1.0 - Math.Min(validRank, MaxTagsPerArtist - 1) * 0.05;
                var specificityWeight = hasSpecificTag && BroadGenericTags.Contains(normalizedTag)
                    ? BroadTagWeightMultiplier
                    : 1.0;
                var contribution = seed.AffinityScore * rankWeight * specificityWeight;
                if (tagAccumulators.TryGetValue(normalizedTag, out var acc))
                {
                    acc.WeightedAffinity += contribution;
                    acc.ArtistCount += 1;
                }
                else
                {
                    tagAccumulators[normalizedTag] = new TagAccumulator(normalizedTag, contribution, 1);
                }
            }
        }

        if (tagAccumulators.Count == 0)
            return new DiscoveryRadarTagSelectionResult(seedArtists, []);

        var selectedTags = tagAccumulators.Values
            .Select(acc => new DiscoveryRadarWeightedTag(
                acc.Tag,
                acc.WeightedAffinity * (1.0 + SharedTagBonusPerAdditionalArtist * (acc.ArtistCount - 1)),
                acc.ArtistCount))
            .OrderByDescending(t => t.Score)
            .ThenByDescending(t => t.ArtistCount)
            .ThenBy(t => t.Tag, StringComparer.Ordinal)
            .Take(MaxSelectedTags)
            .ToArray();

        return new DiscoveryRadarTagSelectionResult(seedArtists, selectedTags);
    }

    internal static bool IsBroadGenericTag(string? tag)
    {
        var normalized = NormalizeTag(tag);
        return normalized is not null && BroadGenericTags.Contains(normalized);
    }

    internal static bool IsValidMusicalTag(string? normalizedTag)
    {
        if (string.IsNullOrWhiteSpace(normalizedTag))
            return false;

        if (normalizedTag.Length is < 2 or > 48)
            return false;

        if (IgnoredNonMusicalTags.Contains(normalizedTag))
            return false;

        return normalizedTag.Any(char.IsLetter);
    }

    private static string? NormalizeTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim().ToLowerInvariant();
        var collapsed = string.Join(' ', trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(collapsed) ? null : collapsed;
    }

    private static List<CandidateArtist> GroupPositiveArtists(IReadOnlyDictionary<string, double> artistScores)
    {
        var grouped = new Dictionary<string, CandidateArtist>(StringComparer.Ordinal);
        foreach (var (rawName, score) in artistScores)
        {
            if (string.IsNullOrWhiteSpace(rawName) || !double.IsFinite(score) || score <= 0.0)
                continue;

            var trimmed = rawName.Trim();
            var normalizedKey = ArtistNameNormalizer.NormalizeKey(trimmed);
            if (string.IsNullOrWhiteSpace(normalizedKey))
                continue;

            var legacyKey = trimmed.ToLowerInvariant();
            if (grouped.TryGetValue(normalizedKey, out var existing))
            {
                var displayName = string.Compare(trimmed, existing.DisplayName, StringComparison.Ordinal) < 0
                    ? trimmed
                    : existing.DisplayName;
                grouped[normalizedKey] = existing with
                {
                    DisplayName = displayName,
                    Score = existing.Score + score
                };
            }
            else
            {
                grouped[normalizedKey] = new CandidateArtist(trimmed, normalizedKey, legacyKey, score);
            }
        }

        return grouped.Values
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.NormalizedKey, StringComparer.Ordinal)
            .ToList();
    }

    private sealed record CandidateArtist(string DisplayName, string NormalizedKey, string LegacyKey, double Score);

    private sealed class TagAccumulator(string tag, double weightedAffinity, int artistCount)
    {
        public string Tag { get; } = tag;
        public double WeightedAffinity { get; set; } = weightedAffinity;
        public int ArtistCount { get; set; } = artistCount;
    }
}
