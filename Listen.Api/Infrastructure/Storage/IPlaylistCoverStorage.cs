namespace Listen.Api.Infrastructure.Storage;

public interface IPlaylistCoverStorage
{
    bool IsConfigured { get; }

    Task UploadAsync(
        string objectKey,
        byte[] content,
        string contentType,
        CancellationToken ct = default);

    Task DeleteAsync(
        string objectKey,
        CancellationToken ct = default);

    string? GetPublicUrl(string? objectKey);
}
