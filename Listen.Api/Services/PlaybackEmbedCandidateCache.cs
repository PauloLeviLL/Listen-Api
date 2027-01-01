using System.Text.RegularExpressions;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Services;

/// <summary>
/// Shared in-memory cache of validated alternative YouTube embed candidates for the same recording.
/// Uses the existing <see cref="IMemoryCache"/> instance so search ingestion and
/// <c>/api/playback/resolve</c> always read and write the exact same backing store.
/// </summary>
public sealed partial class PlaybackEmbedCandidateCache(IMemoryCache cache)
{
    public const int MaxAlternatives = 4;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(20);

    private const string IdentityKeyPrefix = "yt:embed-alts:id:";
    private const string VideoKeyPrefix = "yt:embed-alts:vid:";
    private readonly object _storeLock = new();

    internal sealed record CachedEmbedCandidate(
        string VideoId,
        string Title,
        string Artist,
        int DurationSeconds,
        int Order
    );

    internal sealed record CachedEmbedCandidateGroup(
        string IdentityKey,
        IReadOnlyList<CachedEmbedCandidate> Candidates
    );

    public void StoreCandidates(
        IEnumerable<YouTubeSearchCandidate> candidates,
        TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var effectiveTtl = ttl is { } customTtl && customTtl > TimeSpan.Zero
            ? customTtl
            : DefaultTtl;

        var indexed = candidates
            .Where(c => c?.Track is not null
                && CatalogPlaybackReference.HasPlayableYouTubeReference(c.Track)
                && !string.IsNullOrWhiteSpace(c.Track.Title)
                && !string.IsNullOrWhiteSpace(c.Track.Artist)
                && !TrackRankingService.ContainsRejectedKeyword(c.Track.Title, c.ChannelTitle))
            .Select((candidate, order) => (Candidate: candidate, Order: order))
            .ToList();

        if (indexed.Count < 2)
            return;

        lock (_storeLock)
        {
            foreach (var group in indexed.GroupBy(
                item => BuildIdentityKey(item.Candidate.Track.Artist, item.Candidate.Track.Title),
                StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(group.Key))
                    continue;

                var distinctOrdered = new List<(YouTubeSearchCandidate Candidate, int Order)>();
                var seenVideoIds = new HashSet<string>(StringComparer.Ordinal);

                foreach (var item in group.OrderBy(i => i.Order).ThenBy(i => i.Candidate.Track.ExternalId, StringComparer.Ordinal))
                {
                    var videoId = CatalogPlaybackReference.NormalizeExternalId(item.Candidate.Track.ExternalId);
                    if (seenVideoIds.Add(videoId))
                        distinctOrdered.Add(item);
                }

                if (distinctOrdered.Count < 2)
                    continue;

                var identityKey = group.Key;
                cache.TryGetValue(IdentityKeyPrefix + identityKey, out CachedEmbedCandidateGroup? existingGroup);

                var primary = distinctOrdered[0].Candidate.Track;
                var validated = new List<CachedEmbedCandidate>();
                var mergedSeenIds = new HashSet<string>(StringComparer.Ordinal);

                // Keep existing compatible candidates first when the existing group is at least as rich,
                // or merge compatible items from both groups without ever losing valid alternatives.
                var anchorTitle = primary.Title;
                var anchorArtist = primary.Artist;
                var anchorDuration = primary.DurationSeconds;

                if (existingGroup is { Candidates.Count: > 0 })
                {
                    var existingPrimary = existingGroup.Candidates[0];
                    if (AreCompatibleRecordings(
                        existingPrimary.Title,
                        existingPrimary.Artist,
                        existingPrimary.DurationSeconds,
                        primary.Title,
                        primary.Artist,
                        primary.DurationSeconds))
                    {
                        if (existingGroup.Candidates.Count >= distinctOrdered.Count)
                        {
                            anchorTitle = existingPrimary.Title;
                            anchorArtist = existingPrimary.Artist;
                            anchorDuration = existingPrimary.DurationSeconds;
                            foreach (var existing in existingGroup.Candidates)
                            {
                                if (mergedSeenIds.Add(existing.VideoId))
                                    validated.Add(existing);
                                if (validated.Count >= MaxAlternatives + 1)
                                    break;
                            }
                        }
                        else
                        {
                            foreach (var item in distinctOrdered)
                            {
                                var vid = CatalogPlaybackReference.NormalizeExternalId(item.Candidate.Track.ExternalId);
                                if (!mergedSeenIds.Add(vid))
                                    continue;
                                if (validated.Count > 0 && !AreCompatibleRecordings(
                                    anchorTitle, anchorArtist, anchorDuration,
                                    item.Candidate.Track.Title, item.Candidate.Track.Artist, item.Candidate.Track.DurationSeconds))
                                {
                                    mergedSeenIds.Remove(vid);
                                    continue;
                                }
                                validated.Add(ToCachedCandidate(item.Candidate.Track, validated.Count));
                                if (validated.Count >= MaxAlternatives + 1)
                                    break;
                            }

                            if (validated.Count < MaxAlternatives + 1)
                            {
                                foreach (var existing in existingGroup.Candidates)
                                {
                                    if (!AreCompatibleRecordings(
                                        anchorTitle, anchorArtist, anchorDuration,
                                        existing.Title, existing.Artist, existing.DurationSeconds))
                                    {
                                        continue;
                                    }
                                    if (mergedSeenIds.Add(existing.VideoId))
                                        validated.Add(existing with { Order = validated.Count });
                                    if (validated.Count >= MaxAlternatives + 1)
                                        break;
                                }
                            }
                        }
                    }
                }

                foreach (var item in distinctOrdered)
                {
                    if (validated.Count >= MaxAlternatives + 1)
                        break;

                    var vid = CatalogPlaybackReference.NormalizeExternalId(item.Candidate.Track.ExternalId);
                    if (mergedSeenIds.Contains(vid))
                        continue;

                    if (validated.Count > 0 && !AreCompatibleRecordings(
                        anchorTitle,
                        anchorArtist,
                        anchorDuration,
                        item.Candidate.Track.Title,
                        item.Candidate.Track.Artist,
                        item.Candidate.Track.DurationSeconds))
                    {
                        continue;
                    }

                    mergedSeenIds.Add(vid);
                    validated.Add(ToCachedCandidate(item.Candidate.Track, validated.Count));
                }

                if (validated.Count < 2)
                    continue;

                var groupEntry = new CachedEmbedCandidateGroup(identityKey, validated);
                cache.Set(IdentityKeyPrefix + identityKey, groupEntry, effectiveTtl);

                foreach (var candidate in validated)
                {
                    cache.Set(VideoKeyPrefix + candidate.VideoId, identityKey, effectiveTtl);
                }
            }
        }
    }

    public IReadOnlyList<PlaybackEmbedCandidateDto> GetAlternatives(
        string primaryVideoId,
        string? title = null,
        string? artist = null,
        double? durationSeconds = null)
    {
        var cleanPrimaryId = CatalogPlaybackReference.NormalizeExternalId(primaryVideoId);
        if (!CatalogPlaybackReference.HasPlayableYouTubeReference(CatalogPlaybackReference.YouTubeProviderName, cleanPrimaryId))
            return [];

        CachedEmbedCandidateGroup? group = null;
        var hasIdentityMetadata = !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(artist);

        if (hasIdentityMetadata)
        {
            var requestedIdentity = BuildIdentityKey(artist!, title!);
            if (!string.IsNullOrWhiteSpace(requestedIdentity))
            {
                cache.TryGetValue(IdentityKeyPrefix + requestedIdentity, out group);
            }
        }

        if (group is null &&
            cache.TryGetValue(VideoKeyPrefix + cleanPrimaryId, out string? reverseIdentityKey) &&
            !string.IsNullOrWhiteSpace(reverseIdentityKey))
        {
            cache.TryGetValue(IdentityKeyPrefix + reverseIdentityKey, out group);
        }

        if (group is null || group.Candidates.Count == 0)
            return [];

        var targetDuration = durationSeconds is { } dur && dur > 0
            ? (int)Math.Round(dur)
            : group.Candidates.FirstOrDefault(c => string.Equals(c.VideoId, cleanPrimaryId, StringComparison.Ordinal))?.DurationSeconds
              ?? group.Candidates[0].DurationSeconds;

        var referenceTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : group.Candidates.FirstOrDefault(c => string.Equals(c.VideoId, cleanPrimaryId, StringComparison.Ordinal))?.Title
              ?? group.Candidates[0].Title;

        var referenceArtist = !string.IsNullOrWhiteSpace(artist)
            ? artist.Trim()
            : group.Candidates.FirstOrDefault(c => string.Equals(c.VideoId, cleanPrimaryId, StringComparison.Ordinal))?.Artist
              ?? group.Candidates[0].Artist;

        var alternatives = new List<PlaybackEmbedCandidateDto>();
        var seenVideoIds = new HashSet<string>(StringComparer.Ordinal) { cleanPrimaryId };

        var ordered = group.Candidates
            .OrderBy(c => c.Order)
            .ThenBy(c => c.VideoId, StringComparer.Ordinal);

        foreach (var candidate in ordered)
        {
            if (!seenVideoIds.Add(candidate.VideoId))
                continue;

            if (!AreCompatibleRecordings(
                referenceTitle,
                referenceArtist,
                targetDuration,
                candidate.Title,
                candidate.Artist,
                candidate.DurationSeconds))
            {
                continue;
            }

            alternatives.Add(new PlaybackEmbedCandidateDto(
                VideoId: candidate.VideoId,
                Rank: alternatives.Count + 1,
                Embeddable: null));

            if (alternatives.Count >= MaxAlternatives)
                break;
        }

        return alternatives;
    }

    internal static bool AreCompatibleRecordings(
        string referenceTitle,
        string referenceArtist,
        int referenceDurationSeconds,
        string candidateTitle,
        string candidateArtist,
        int candidateDurationSeconds,
        bool allowStudioOriginalForRemasterReference = false) =>
        ExplainIncompatibility(
            referenceTitle,
            referenceArtist,
            referenceDurationSeconds,
            candidateTitle,
            candidateArtist,
            candidateDurationSeconds,
            allowStudioOriginalForRemasterReference) is null;

    internal static string? ExplainIncompatibility(
        string referenceTitle,
        string referenceArtist,
        int referenceDurationSeconds,
        string candidateTitle,
        string candidateArtist,
        int candidateDurationSeconds,
        bool allowStudioOriginalForRemasterReference = false)
    {
        if (string.IsNullOrWhiteSpace(referenceTitle) || string.IsNullOrWhiteSpace(referenceArtist) ||
            string.IsNullOrWhiteSpace(candidateTitle) || string.IsNullOrWhiteSpace(candidateArtist))
        {
            return "empty_metadata";
        }

        if (TrackRankingService.ContainsRejectedKeyword(candidateTitle, candidateArtist))
            return "rejected_keyword";

        if (!string.Equals(
            BuildIdentityKey(referenceArtist, referenceTitle),
            BuildIdentityKey(candidateArtist, candidateTitle),
            StringComparison.OrdinalIgnoreCase))
        {
            return "incompatible_identity";
        }

        var versionsMatch = YouTubeProvider.VersionsMatchForAlbum(candidateTitle, referenceTitle);
        if (!versionsMatch && allowStudioOriginalForRemasterReference && HasRemasterMarker(referenceTitle) && !HasRemasterMarker(candidateTitle))
        {
            var baseReferenceTitle = StripRemasterAndPresentationLabels(referenceTitle);
            versionsMatch = !string.IsNullOrWhiteSpace(baseReferenceTitle) &&
                            YouTubeProvider.VersionsMatchForAlbum(candidateTitle, baseReferenceTitle);
        }

        if (!versionsMatch)
            return "incompatible_version";

        if (referenceDurationSeconds > 0 && candidateDurationSeconds > 0)
        {
            var tolerance = Math.Max(15, (int)Math.Ceiling(referenceDurationSeconds * 0.08));
            if (Math.Abs(candidateDurationSeconds - referenceDurationSeconds) > tolerance)
                return "incompatible_duration";
        }

        return null;
    }

    internal static string BuildIdentityKey(string artist, string title) =>
        TrackRankingService.BuildSearchIdentity(new YouTubeCatalogTrack(
            Provider: CatalogPlaybackReference.YouTubeProviderName,
            ExternalId: string.Empty,
            Title: StripRemasterAndPresentationLabels(title),
            Artist: artist,
            Album: string.Empty,
            DurationSeconds: 0,
            ArtworkUrl: string.Empty,
            StreamUrl: string.Empty));

    internal static string StripPresentationLabels(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var cleaned = PresentationLabelRegex().Replace(title, " ");
        return MultiWhitespaceRegex().Replace(cleaned, " ").Trim();
    }

    internal static string StripRemasterAndPresentationLabels(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var withoutPresentation = StripPresentationLabels(title);
        var withoutBracketedRemaster = BracketedRemasterRegex().Replace(withoutPresentation, " ");
        var withoutInlineRemaster = InlineRemasterRegex().Replace(withoutBracketedRemaster, " ");
        return MultiWhitespaceRegex().Replace(withoutInlineRemaster, " ").Trim(' ', '-', '–', '—');
    }

    internal static bool HasRemasterMarker(string? title) =>
        !string.IsNullOrWhiteSpace(title) && InlineRemasterRegex().IsMatch(title);

    private static CachedEmbedCandidate ToCachedCandidate(YouTubeCatalogTrack track, int order) =>
        new(
            VideoId: CatalogPlaybackReference.NormalizeExternalId(track.ExternalId),
            Title: track.Title,
            Artist: track.Artist,
            DurationSeconds: track.DurationSeconds,
            Order: order);

    [GeneratedRegex(@"[\(\[]\s*(?:official\s*(?:music\s*video|video|audio|visualizer)|áudio\s*oficial|audio\s*oficial|clipe\s*oficial|v[ií]deo\s*oficial|hd|hq|4k|visualizer|audio|album\s*version)\s*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PresentationLabelRegex();

    [GeneratedRegex(@"[\(\[]\s*(?:(?:19|20)\d{2}\s+)?remaster(?:ed)?(?:\s+(?:19|20)\d{2})?\s*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketedRemasterRegex();

    [GeneratedRegex(@"\b(?:(?:19|20)\d{2}\s+)?remaster(?:ed)?(?:\s+(?:19|20)\d{2})?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineRemasterRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiWhitespaceRegex();
}
