using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Infrastructure.ListenBrainz;

public sealed record MusicBrainzSeedResolution(
    YouTubeCatalogTrack Seed,
    string? ArtistMbid,
    string Reason,
    string? RecordingMbid = null,
    IReadOnlyList<string>? RecordingTags = null);

/// <summary>Resolves seed artist MBIDs only from an exact MusicBrainz recording and artist-credit match.</summary>
public sealed class MusicBrainzSeedArtistResolver(
    HttpClient http,
    IMemoryCache cache,
    MusicBrainzRequestGate requestGate,
    ILogger<MusicBrainzSeedArtistResolver> logger)
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan TagCacheLifetime = TimeSpan.FromMinutes(1440);

    public async Task<MusicBrainzSeedResolution> ResolveAsync(YouTubeCatalogTrack seed, string? catalogArtistMbid, CancellationToken cancellationToken = default)
    {
        var titleParts = seed.Title.Split(" - ", 2, StringSplitOptions.TrimEntries);
        var hasConflictingEmbeddedArtist = titleParts.Length == 2 && !SameIdentity(titleParts[0], seed.Artist);
        if (Guid.TryParse(catalogArtistMbid, out var trustedCatalogMbid) && !hasConflictingEmbeddedArtist)
            return new MusicBrainzSeedResolution(seed, trustedCatalogMbid.ToString("D"), "catalog-artist-mbid");

        var identities = GetIdentityCandidates(seed);
        if (identities.Count == 0)
            return new MusicBrainzSeedResolution(seed, null, "seed-identity-ambiguous");
        var failureReason = "musicbrainz-no-exact-match";

        foreach (var identity in identities)
        {
            var key = $"musicbrainz:recording-seed:{Normalize(identity.Artist)}::{Normalize(identity.Title)}::{Math.Round(Convert.ToDouble(seed.DurationSeconds), MidpointRounding.AwayFromZero)}";
            if (!cache.TryGetValue(key, out ResolutionCacheEntry? entry))
            {
                try
                {
                    await requestGate.WaitAsync(cancellationToken);
                    entry = await SearchAsync(identity, seed.DurationSeconds, cancellationToken);
                    cache.Set(key, entry, CacheLifetime);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "MusicBrainz seed verification failed; no artist identity was inferred.");
                    entry = new ResolutionCacheEntry(null, null, null, "musicbrainz-unavailable");
                }
            }

            if (entry?.ArtistMbid is null || entry.ArtistName is null || entry.Title is null)
            {
                failureReason = entry?.Reason ?? failureReason;
                continue;
            }
            if (Guid.TryParse(catalogArtistMbid, out var catalogMbid)
                && Guid.TryParse(entry.ArtistMbid, out var verifiedMbid)
                && catalogMbid != verifiedMbid)
                logger.LogWarning("Catalog seed artist MBID disagrees with exact MusicBrainz recording credit; using verified recording credit for this request. catalogArtistMbid={CatalogArtistMbid} recordingArtistMbid={RecordingArtistMbid}", catalogMbid, verifiedMbid);

            return new MusicBrainzSeedResolution(
                seed with { Artist = entry.ArtistName, Title = entry.Title },
                entry.ArtistMbid,
                "musicbrainz-exact-recording-match",
                entry.RecordingMbid,
                entry.RecordingTags);
        }

        // YouTube channel names are sometimes unrelated to the performing artist. Only fall back
        // to title+duration when MusicBrainz yields exactly one leading artist MBID.
        if (seed.DurationSeconds > 0 && !string.IsNullOrWhiteSpace(seed.Title))
        {
            var titleKey = $"musicbrainz:recording-title-seed:{Normalize(seed.Title)}::{Math.Round(Convert.ToDouble(seed.DurationSeconds), MidpointRounding.AwayFromZero)}";
            if (!cache.TryGetValue(titleKey, out ResolutionCacheEntry? titleEntry))
            {
                try
                {
                    await requestGate.WaitAsync(cancellationToken);
                    titleEntry = await SearchByTitleAndDurationAsync(seed.Title, seed.DurationSeconds, cancellationToken);
                    cache.Set(titleKey, titleEntry, CacheLifetime);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "MusicBrainz title and duration seed verification failed.");
                    titleEntry = new ResolutionCacheEntry(null, null, null, "musicbrainz-unavailable");
                }
            }

            if (titleEntry?.ArtistMbid is not null && titleEntry.ArtistName is not null && titleEntry.Title is not null)
                return new MusicBrainzSeedResolution(
                    seed with { Artist = titleEntry.ArtistName, Title = titleEntry.Title },
                    titleEntry.ArtistMbid,
                    "musicbrainz-unique-title-duration-match",
                    titleEntry.RecordingMbid,
                    titleEntry.RecordingTags);
            if (titleEntry?.Reason is not null) failureReason = titleEntry.Reason;
        }

        return new MusicBrainzSeedResolution(seed, null, failureReason);
    }

    /// <summary>
    /// Resolve tags reais para a faixa-semente priorizando:
    /// 1) tags da gravação no MusicBrainz;
    /// 2) tags do artista no MusicBrainz como complemento ou fallback.
    /// Nunca inventa tags e não faz cache de falhas temporárias.
    /// </summary>
    public async Task<IReadOnlyList<string>> ResolveSeedTagsAsync(
        MusicBrainzSeedResolution resolution,
        CancellationToken cancellationToken = default)
    {
        var tags = new List<string>(ListenBrainzExplorePromptBuilder.MaxTags);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (resolution.RecordingTags is { Count: > 0 })
        {
            foreach (var raw in resolution.RecordingTags)
            {
                var normalized = raw?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(normalized) || !seen.Add(normalized))
                    continue;
                tags.Add(normalized);
                if (tags.Count >= ListenBrainzExplorePromptBuilder.MaxTags)
                    return tags;
            }
        }

        if (tags.Count < ListenBrainzExplorePromptBuilder.MaxTags
            && Guid.TryParse(resolution.ArtistMbid, out var artistGuid))
        {
            var artistTags = await GetArtistTagsAsync(artistGuid.ToString("D"), cancellationToken);
            foreach (var raw in artistTags)
            {
                var normalized = raw?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(normalized) || !seen.Add(normalized))
                    continue;
                tags.Add(normalized);
                if (tags.Count >= ListenBrainzExplorePromptBuilder.MaxTags)
                    break;
            }
        }

        return tags;
    }

    public async Task<IReadOnlyList<string>> GetArtistTagsAsync(
        string artistMbid,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(artistMbid, out var parsedMbid))
            return [];

        var canonicalMbid = parsedMbid.ToString("D");
        var cacheKey = BuildArtistTagsCacheKey(canonicalMbid);
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<string>? cached) && cached is not null)
            return cached;

        try
        {
            await requestGate.WaitAsync(cancellationToken);
            if (cache.TryGetValue(cacheKey, out cached) && cached is not null)
                return cached;

            var uri = $"artist/{canonicalMbid}?inc=tags&fmt=json";
            using var response = await http.GetAsync(uri, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var tags = ReadTags(document.RootElement);
            cache.Set(cacheKey, tags, TagCacheLifetime);
            return tags;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MusicBrainz artist tags lookup failed; continuing without artist tags. artistMbid={ArtistMbid}", canonicalMbid);
            return [];
        }
    }

    internal static string BuildArtistTagsCacheKey(string canonicalMbid) =>
        $"musicbrainz:artist-tags:{canonicalMbid}";

    private async Task<ResolutionCacheEntry> SearchByTitleAndDurationAsync(
        string title,
        double durationSeconds,
        CancellationToken cancellationToken)
    {
        var query = $"recording:\"{EscapeQuery(title)}\"";
        var uri = $"recording?query={Uri.EscapeDataString(query)}&fmt=json&limit=25";
        using var response = await http.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("recordings", out var recordings) || recordings.ValueKind != JsonValueKind.Array)
            return new ResolutionCacheEntry(null, null, null, "musicbrainz-no-recordings");

        var matches = new List<ResolutionCacheEntry>();
        foreach (var recording in recordings.EnumerateArray())
        {
            var recordingTitle = ReadString(recording, "title");
            if (!SameIdentity(recordingTitle, title)
                || !recording.TryGetProperty("length", out var lengthElement)
                || !lengthElement.TryGetInt64(out var lengthMs)
                || lengthMs <= 0
                || Math.Abs(durationSeconds - lengthMs / 1000d) > 12
                || !recording.TryGetProperty("artist-credit", out var credits)
                || credits.ValueKind != JsonValueKind.Array)
                continue;

            var recordingMbid = Guid.TryParse(ReadString(recording, "id"), out var parsedRecordingMbid)
                ? parsedRecordingMbid.ToString("D")
                : null;
            var recordingTags = ReadTags(recording);

            var mainArtist = credits.EnumerateArray()
                .Select(credit => credit.TryGetProperty("artist", out var artist)
                    ? new { Name = ReadString(artist, "name"), Mbid = ReadString(artist, "id") }
                    : null)
                .FirstOrDefault(artist => artist is not null && !string.IsNullOrWhiteSpace(artist.Name) && Guid.TryParse(artist.Mbid, out _));
            if (mainArtist is not null)
                matches.Add(new ResolutionCacheEntry(
                    Guid.Parse(mainArtist.Mbid).ToString("D"),
                    mainArtist.Name,
                    recordingTitle,
                    "musicbrainz-unique-title-duration-match",
                    recordingMbid,
                    recordingTags));
        }

        var uniqueArtists = matches
            .GroupBy(match => match.ArtistMbid, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(m => m.RecordingTags?.Count ?? 0)
                .ThenBy(m => m.RecordingMbid, StringComparer.OrdinalIgnoreCase)
                .First())
            .ToArray();
        return uniqueArtists.Length == 1
            ? uniqueArtists[0]
            : new ResolutionCacheEntry(null, null, null, uniqueArtists.Length == 0 ? "musicbrainz-no-exact-match" : "musicbrainz-ambiguous-artist");
    }

    private async Task<ResolutionCacheEntry> SearchAsync(Identity identity, double durationSeconds, CancellationToken cancellationToken)
    {
        var query = $"recording:\"{EscapeQuery(identity.Title)}\" AND artist:\"{EscapeQuery(identity.Artist)}\"";
        var uri = $"recording?query={Uri.EscapeDataString(query)}&fmt=json&limit=15";
        using var response = await http.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("recordings", out var recordings) || recordings.ValueKind != JsonValueKind.Array)
            return new ResolutionCacheEntry(null, null, null, "musicbrainz-no-recordings");

        var matches = new List<ResolutionCacheEntry>();
        foreach (var recording in recordings.EnumerateArray())
        {
            var title = ReadString(recording, "title");
            if (!SameIdentity(title, identity.Title)) continue;
            if (recording.TryGetProperty("length", out var lengthElement)
                && lengthElement.TryGetInt64(out var lengthMs) && lengthMs > 0
                && durationSeconds > 0 && Math.Abs(durationSeconds - lengthMs / 1000d) > 12) continue;
            if (!recording.TryGetProperty("artist-credit", out var credits) || credits.ValueKind != JsonValueKind.Array) continue;

            var recordingMbid = Guid.TryParse(ReadString(recording, "id"), out var parsedRecordingMbid)
                ? parsedRecordingMbid.ToString("D")
                : null;
            var recordingTags = ReadTags(recording);

            foreach (var credit in credits.EnumerateArray())
            {
                if (!credit.TryGetProperty("artist", out var artist)) continue;
                var artistName = ReadString(artist, "name");
                var artistMbid = ReadString(artist, "id");
                if (!SameIdentity(artistName, identity.Artist) || !Guid.TryParse(artistMbid, out var parsed)) continue;
                matches.Add(new ResolutionCacheEntry(
                    parsed.ToString("D"),
                    artistName,
                    title,
                    "musicbrainz-exact-recording-match",
                    recordingMbid,
                    recordingTags));
            }
        }

        var unique = matches
            .GroupBy(match => match.ArtistMbid, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(m => m.RecordingTags?.Count ?? 0)
                .ThenBy(m => m.RecordingMbid, StringComparer.OrdinalIgnoreCase)
                .First())
            .ToArray();
        return unique.Length == 1
            ? unique[0]
            : new ResolutionCacheEntry(null, null, null, unique.Length == 0 ? "musicbrainz-no-exact-match" : "musicbrainz-ambiguous-artist");
    }

    private static List<Identity> GetIdentityCandidates(YouTubeCatalogTrack seed)
    {
        var candidates = new List<Identity>();
        // Providers sometimes include "Artist - Title" in their title while exposing the channel as artist.
        // Treat the prefix only as a lookup hypothesis; it is accepted only after MusicBrainz exact-match verification.
        var split = seed.Title.Split(" - ", 2, StringSplitOptions.TrimEntries);
        if (split.Length == 2 && !SameIdentity(split[0], seed.Artist) && split.All(part => !string.IsNullOrWhiteSpace(part)))
            candidates.Add(new Identity(split[0], split[1]));
        if (!string.IsNullOrWhiteSpace(seed.Artist) && !string.IsNullOrWhiteSpace(seed.Title))
            candidates.Add(new Identity(seed.Artist, seed.Title));
        return candidates
            .DistinctBy(candidate => Normalize(candidate.Artist) + "::" + Normalize(candidate.Title))
            .ToList();
    }

    private static IReadOnlyList<string> ReadTags(JsonElement element)
    {
        if (!element.TryGetProperty("tags", out var tagsEl) || tagsEl.ValueKind != JsonValueKind.Array)
            return [];

        var collected = new List<(string Name, int Count)>();
        foreach (var item in tagsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = ReadString(item, "name").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(name)) continue;

            var count = 1;
            if (item.TryGetProperty("count", out var countEl) && countEl.TryGetInt32(out var parsedCount))
            {
                if (parsedCount <= 0) continue;
                count = parsedCount;
            }
            collected.Add((name, count));
        }

        return collected
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Count: g.Max(x => x.Count)))
            .OrderByDescending(t => t.Count)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.Name)
            .ToArray();
    }

    private static string ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static string EscapeQuery(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    private static bool SameIdentity(string? left, string? right) => Normalize(left) == Normalize(right);

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        return builder.ToString();
    }

    private sealed record Identity(string Artist, string Title);
    private sealed record ResolutionCacheEntry(
        string? ArtistMbid,
        string? ArtistName,
        string? Title,
        string Reason,
        string? RecordingMbid = null,
        IReadOnlyList<string>? RecordingTags = null);
}

public sealed class MusicBrainzRequestGate
{
    private readonly SemaphoreSlim semaphore = new(1, 1);
    private DateTimeOffset nextRequestAt = DateTimeOffset.MinValue;

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var wait = nextRequestAt - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken);
            nextRequestAt = DateTimeOffset.UtcNow.AddSeconds(1);
        }
        finally { semaphore.Release(); }
    }
}
