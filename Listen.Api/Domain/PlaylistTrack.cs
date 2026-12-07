namespace Listen.Api.Domain;

public class PlaylistTrack
{
    public int Id { get; set; }
    public Guid PlaylistId { get; set; }
    public int Position { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public string? ArtworkUrl { get; set; }
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;

    public Playlist Playlist { get; set; } = null!;
}