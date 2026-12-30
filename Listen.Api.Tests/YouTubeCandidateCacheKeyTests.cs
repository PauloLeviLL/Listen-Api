using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Tests;

public sealed class YouTubeCandidateCacheKeyTests
{
    [Fact]
    public void BuildCandidatesCacheKey_UsesV38AndExcludesBaseUrl()
    {
        var key = YouTubeProvider.BuildCandidatesCacheKey("Radiohead", 24, officialOnly: true, expectedArtist: "Radiohead");

        Assert.StartsWith("yt:candidates:v38:", key, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", key, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            YouTubeProvider.BuildCandidatesCacheKey("  radiohead  ", 24, officialOnly: true, expectedArtist: "RADIOHEAD"),
            key);
    }

    [Fact]
    public void RebindCandidateStreamUrls_AppliesCallerHostWithoutMutatingCachedEntry()
    {
        var cached = new YouTubeProvider.DetailedCandidateSearchResult(
            [
                new YouTubeSearchCandidate(
                    new YouTubeCatalogTrack("youtube", "abc12345678", "Creep", "Radiohead", "Pablo Honey", 238, "https://img/a.jpg", string.Empty),
                    "ch-1",
                    "Radiohead - Topic",
                    string.Empty,
                    0)
            ],
            RawResults: 1,
            CandidatesAfterFilters: 1,
            DeduplicatedCandidates: 0);

        var responseA = YouTubeProvider.RebindCandidateStreamUrls(cached, "http://host-a");
        var responseB = YouTubeProvider.RebindCandidateStreamUrls(cached, "https://host-b");

        Assert.Equal("http://host-a/api/catalog/stream/abc12345678", responseA.Candidates[0].Track.StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/abc12345678", responseB.Candidates[0].Track.StreamUrl);
        Assert.Equal(string.Empty, cached.Candidates[0].Track.StreamUrl);
    }

    [Fact]
    public void RebindCandidateStreamUrls_HandlesEmptyAndPartialResults()
    {
        var empty = new YouTubeProvider.DetailedCandidateSearchResult(
            [], RawResults: 0, CandidatesAfterFilters: 0, DeduplicatedCandidates: 0, IsPartial: true);

        var rebound = YouTubeProvider.RebindCandidateStreamUrls(empty, "https://host-b");

        Assert.Empty(rebound.Candidates);
        Assert.True(rebound.IsPartial);
    }
}
