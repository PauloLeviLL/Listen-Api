namespace Listen.Api.Domain;

public class PlaybackHistoryItem
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public string? ArtworkUrl { get; set; }
    public DateTime PlayedAtUtc { get; set; } = DateTime.UtcNow;

    public User User { get; set; } = null!;
}