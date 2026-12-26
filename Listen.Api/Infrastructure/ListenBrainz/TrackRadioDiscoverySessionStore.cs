using System.Collections.Concurrent;

namespace Listen.Api.Infrastructure.ListenBrainz;

public sealed class TrackRadioDiscoverySessionStore(TimeProvider timeProvider)
{
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(2);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RootScope> _roots = new(StringComparer.Ordinal);
    private int _operations;

    public async Task<T> ExecuteAsync<T>(
        Guid userId,
        string sessionId,
        string seedArtistMbid,
        Func<TrackRadioDiscoverySessionState, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var key = $"{userId:D}:{sessionId}:{seedArtistMbid}";
        if (Interlocked.Increment(ref _operations) % 64 == 0)
            RemoveExpiredEntries();
        var entry = _entries.GetOrAdd(key, _ => new Entry());
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            var now = timeProvider.GetUtcNow();
            if (entry.ExpiresAt <= now)
                entry.State = new TrackRadioDiscoverySessionState();
            entry.ExpiresAt = now + SessionLifetime;
            return await action(entry.State);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<TrackRadioSessionSeedScope> GetSeedScopeAsync(
        Guid userId,
        string sessionId,
        string seedArtistMbid,
        Func<Task<IReadOnlyList<ListenBrainzRadioCandidate>>> loadRootCandidates,
        CancellationToken cancellationToken)
    {
        var key = $"{userId:D}:{sessionId}";
        var root = _roots.GetOrAdd(key, _ => new RootScope());
        await root.Gate.WaitAsync(cancellationToken);
        try
        {
            var now = timeProvider.GetUtcNow();
            if (root.ExpiresAt <= now)
                root.Reset();

            if (root.RootSeedArtistMbid is null)
            {
                var candidates = await loadRootCandidates();
                root.RootSeedArtistMbid = seedArtistMbid;
                root.RelatedArtistMbids = candidates
                    .Select(candidate => candidate.SimilarArtistMbid)
                    .OfType<string>()
                    .Where(mbid => Guid.TryParse(mbid, out _) && !string.Equals(mbid, seedArtistMbid, StringComparison.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                root.ExpiresAt = now + SessionLifetime;
                return new TrackRadioSessionSeedScope(true, seedArtistMbid, root.RelatedArtistMbids, candidates);
            }

            root.ExpiresAt = now + SessionLifetime;
            var seedAllowed = string.Equals(seedArtistMbid, root.RootSeedArtistMbid, StringComparison.OrdinalIgnoreCase)
                || root.RelatedArtistMbids.Contains(seedArtistMbid);
            if (!seedAllowed)
            {
                return new TrackRadioSessionSeedScope(false, root.RootSeedArtistMbid,
                    root.RelatedArtistMbids, null, "seed-outside-root-neighborhood");
            }

            IReadOnlyList<ListenBrainzRadioCandidate>? expandedCandidates = null;
            if (!string.Equals(seedArtistMbid, root.RootSeedArtistMbid, StringComparison.OrdinalIgnoreCase))
            {
                expandedCandidates = await loadRootCandidates();
                foreach (var relatedMbid in expandedCandidates
                    .Select(c => c.SimilarArtistMbid)
                    .OfType<string>()
                    .Where(mbid => Guid.TryParse(mbid, out _) && !string.Equals(mbid, seedArtistMbid, StringComparison.OrdinalIgnoreCase)))
                {
                    root.RelatedArtistMbids.Add(relatedMbid);
                }
            }

            return new TrackRadioSessionSeedScope(true, root.RootSeedArtistMbid,
                root.RelatedArtistMbids, expandedCandidates);
        }
        finally
        {
            root.Gate.Release();
        }
    }

    private void RemoveExpiredEntries()
    {
        var now = timeProvider.GetUtcNow();
        foreach (var (key, entry) in _entries)
        {
            if (!entry.Gate.Wait(0)) continue;
            try
            {
                if (entry.ExpiresAt <= now && _entries.TryGetValue(key, out var current)
                    && ReferenceEquals(entry, current))
                    _entries.TryRemove(key, out _);
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        foreach (var (key, root) in _roots)
        {
            if (!root.Gate.Wait(0)) continue;
            try
            {
                if (root.ExpiresAt <= now && _roots.TryGetValue(key, out var current)
                    && ReferenceEquals(root, current))
                    _roots.TryRemove(key, out _);
            }
            finally
            {
                root.Gate.Release();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.MinValue;
        public TrackRadioDiscoverySessionState State { get; set; } = new();
    }

    private sealed class RootScope
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.MinValue;
        public string? RootSeedArtistMbid { get; set; }
        public HashSet<string> RelatedArtistMbids { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public void Reset()
        {
            RootSeedArtistMbid = null;
            RelatedArtistMbids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExpiresAt = DateTimeOffset.MinValue;
        }
    }
}

public sealed record TrackRadioSessionSeedScope(
    bool IsAllowed,
    string RootSeedArtistMbid,
    IReadOnlySet<string> RelatedArtistMbids,
    IReadOnlyList<ListenBrainzRadioCandidate>? InitialCandidates,
    string? Reason = null);

public sealed class TrackRadioDiscoverySessionState
{
    public IReadOnlyList<ListenBrainzRadioCandidate>? SourceCandidates { get; set; }
    public int NextCandidateIndex { get; set; }
    public List<ListenBrainzResolvedTrackCandidate> ResolvedCandidates { get; } = [];
    public HashSet<string> ProcessedRecordingMbids { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SearchedTrackKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
}
