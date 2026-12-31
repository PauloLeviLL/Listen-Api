using System.Net;
using System.Text;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

internal static class TestDiscoveryRadarFactory
{
    public static DiscoveryRadarService CreateEmpty(ListenDbContext db, IMemoryCache cache)
    {
        var mbHttp = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tags":[]}""", Encoding.UTF8, "application/json")
            })))
        {
            BaseAddress = new Uri("https://musicbrainz.org/ws/2/")
        };
        var resolver = new MusicBrainzSeedArtistResolver(
            mbHttp,
            cache,
            new MusicBrainzRequestGate(),
            NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var selector = new DiscoveryRadarTagSelector(
            db,
            resolver,
            NullLogger<DiscoveryRadarTagSelector>.Instance);

        return new DiscoveryRadarService(
            selector,
            new EmptyListenBrainzClient(),
            new EmptyCatalogLookup(),
            cache,
            NullLogger<DiscoveryRadarService>.Instance);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class EmptyListenBrainzClient : IListenBrainzClient
    {
        public Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(
            string seedArtistMbid,
            ListenBrainzRadioQuery? query = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ListenBrainzRadioCandidate>>([]);

        public Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(
            IReadOnlyCollection<string> recordingMbids,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>());
    }

    private sealed class EmptyCatalogLookup : ITrackRadioCatalogLookup
    {
        public Task<YouTubeCatalogTrack?> FindPlayableMatchAsync(
            string artist,
            string title,
            long? lengthMs,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);

        public Task<IReadOnlyList<TrackRadioDiscoveryCandidate>> FindFallbackCandidatesAsync(
            Guid userId,
            YouTubeCatalogTrack seed,
            string seedArtistName,
            IReadOnlySet<string> excludedIdentifiers,
            int limit,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TrackRadioDiscoveryCandidate>>([]);

        public Task<YouTubeCatalogTrack?> FindSeedMetadataAsync(
            string provider,
            string externalId,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);
    }
}
