namespace Listen.Api.Infrastructure.ListenBrainz;

public interface IListenBrainzClient
{
    Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(
        string seedArtistMbid,
        ListenBrainzRadioQuery? query = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(
        IReadOnlyCollection<string> recordingMbids,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ListenBrainzTagRadioCandidate>> GetTagRadioAsync(
        ListenBrainzTagRadioQuery query,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>([]);

    Task<IReadOnlyList<ListenBrainzExploreRadioTrack>> GetExploreRadioAsync(
        ListenBrainzExploreRadioQuery query,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ListenBrainzExploreRadioTrack>>([]);
}
